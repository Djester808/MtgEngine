using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Api;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Errors;
using MtgEngine.Api.Health;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Security;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;

var builder = WebApplication.CreateBuilder(args);

// Kestrel's own limits, from Kestrel:Limits (#67): MaxRequestBodySize caps every body at 2 MB
// unless an action raises it with [RequestSizeLimit]. The host binds only Kestrel:Endpoints by
// itself, so without this the 30 MB default applied.
builder.WebHost.ConfigureKestrel(o => builder.Configuration.GetSection("Kestrel:Limits").Bind(o.Limits));
if (ListenAddresses.Defaults(builder.Configuration) is { } addresses)
    builder.WebHost.UseUrls(addresses);

// Where the files go is settled before anything opens one; a bad setting stops startup (#60).
DataLocations.PrepareDirectory(builder.Configuration);
var connectionString = DataLocations.ConnectionString(builder.Configuration);

// ---- Services --------------------------------------------

builder.Services.AddControllers(o =>
        // A browser posts Content-Security-Policy reports as application/csp-report, which is
        // JSON under another name; CspReportsController binds it like any other body.
        o.InputFormatters.OfType<SystemTextJsonInputFormatter>().First()
            .SupportedMediaTypes.Add(CspReportsController.MediaType))
    .AddJsonOptions(o =>
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "Compleat API", Version = "v1" });
    c.ParameterFilter<CardQueryParameterFilter>();
});

// ---- HTTP clients ----------------------------------------

// Individual Scryfall API calls (card lookups, fallback)
builder.Services.AddHttpClient("ScryfallApi", client =>
{
    client.BaseAddress = new Uri("https://api.scryfall.com/");
    client.DefaultRequestHeaders.Add("User-Agent", "Compleat/0.1 (contact@example.com)");
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(15);
});

// Bulk-data downloads — large files, longer timeout, auto-decompress
builder.Services.AddHttpClient("ScryfallBulk", client =>
{
    client.DefaultRequestHeaders.Add("User-Agent", "Compleat/0.1 (contact@example.com)");
    client.Timeout = TimeSpan.FromMinutes(20);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression =
        System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
});

// ---- Scryfall / card data --------------------------------

// ScryfallService: live API + disk cache (used as fallback by BulkDataService)
builder.Services.AddSingleton<ScryfallService>();

// BulkDataService: primary IScryfallService — serves from bulk files, falls back to ScryfallService
builder.Services.AddSingleton<BulkDataService>();
builder.Services.AddSingleton<IScryfallService>(sp => sp.GetRequiredService<BulkDataService>());

// Same instance behind the narrower interface, for the callers that only resolve cards
// and never scan the corpus. They ask for less; they still get the bulk implementation.
builder.Services.AddSingleton<ICardLookup>(sp => sp.GetRequiredService<BulkDataService>());

// Background worker: downloads/refreshes bulk files on startup and daily
builder.Services.AddHostedService<BulkDataRefreshWorker>();

// Background worker: prunes the persistent AI caches daily so they don't grow unbounded
builder.Services.AddHostedService<CacheCleanupWorker>();

// Background worker: records daily price snapshots for printings owned in collections
builder.Services.AddHostedService<PriceSnapshotWorker>();

// Background worker: records each collection's daily value for the owner's value chart (#118)
builder.Services.AddHostedService<CollectionValueSnapshotWorker>();

// Background worker: fills past days of both from MTGJSON's 90-day price history (#765)
builder.Services.AddPriceBackfill(builder.Configuration);

// ---- Database --------------------------------------------
builder.Services.AddDbContext<MtgEngineDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.AddScoped<ICollectionService, CollectionService>();
builder.Services.AddScoped<DeckLibraryService>();
builder.Services.AddScoped<PublishedDeckCopyService>();
builder.Services.AddScoped<DeckCategoryService>();
builder.Services.AddScoped<DeckHistoryService>();
builder.Services.AddScoped<IForumService, ForumService>();
// Report, hide and block, and the moderation queue behind the Moderator policy (MtgEngine#139).
builder.Services.AddScoped<IContentSafetyService, ContentSafetyService>();
builder.Services.AddScoped<IModerationService, ModerationService>();
builder.Services.AddModeration(builder.Configuration);
builder.Services.AddScoped<ICommanderStatsService, CommanderStatsService>();
builder.Services.AddScoped<IPriceHistoryService, PriceHistoryService>();
builder.Services.AddScoped<ICollectionValueHistoryService, CollectionValueHistoryService>();
builder.Services.AddScoped<ICardHistoryService, CardHistoryService>();
builder.Services.AddScoped<IProfileService, ProfileService>();
builder.Services.AddScoped<IPreferencesService, PreferencesService>();
builder.Services.AddScoped<ILifeMatchService, LifeMatchService>();

// ---- Anthropic API ---------------------------------------
// The AI services are scoped, so their key guard would not fire until the first
// AI request. Validate eagerly here so a misconfigured deployment fails at boot.
SecretConfig.AnthropicApiKey(builder.Configuration);
// The key goes wherever Anthropic:BaseUrl points, so the address is checked at boot too.
var anthropicBaseUrl = AnthropicEndpoint.BaseUrl(builder.Configuration);

builder.Services.AddHttpClient("AnthropicApi", client =>
{
    client.BaseAddress = anthropicBaseUrl;
    // The pipeline limits attempts and retries through the headers. AnthropicClient
    // limits idle body reads. A finite HttpClient.Timeout could cancel a retry.
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.AddAnthropicResilience();
// One place that turns service exceptions into status codes, so every AI endpoint
// reports failure identically instead of each action repeating its own try/catch.
builder.Services.AddExceptionHandler<AiExceptionHandler>();
// Every problem passes through here, whichever writer made it: one 404 shape for all three.
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = NotFoundProblem.Apply);
// The streamed AI endpoints: their keep-alive and their typed error event.
builder.Services.AddSingleton<SseStream>();

// Singleton: the doctrine is read from disk once and is immutable thereafter. Every AI
// pass reasons from this one copy, which is the whole point -- when the passes each held
// their own idea of "good", one card came back 85% in one list and 55% in another.
builder.Services.AddSingleton<ICommanderDoctrine, CommanderDoctrine>();

// Singleton for the same reason, and because parsing the Comprehensive Rules is real work
// (~3,200 rules and 740 glossary entries) that has exactly one correct answer per release.
// Doing it in the constructor also means a malformed rules file fails at startup rather
// than serving a knowledge base that is quietly missing half the document: RulesStartup asks
// for it then.
builder.Services.AddSingleton<IComprehensiveRules, ComprehensiveRules>();
builder.Services.AddHostedService<RulesStartup>();

// The one path to the Messages API. Owns the auth header, the API version, the
// error-to-exception mapping and the prompt-cache logging, so the services above it
// hold a prompt and a model id rather than an HttpClient.
builder.Services.AddSingleton<IAnthropicClient, AnthropicClient>();

// Which model each AI role runs on. Validated at boot, like the key above: a missing id
// would otherwise first appear as a 400 from the provider on whichever request needed it.
builder.Services.AddAnthropicModels();
builder.Services.AddScryfallImageOptions();

// Game execution is absent while the foundation models are rebuilt.

builder.Services.AddSingleton<AiCacheFlights>();
builder.Services.AddScoped<IAiCacheService, AiCacheService>();

// Reads each commander's text once and returns its requirements as structured data, so no
// phrasing has to be enumerated in code. Cached per commander.
builder.Services.AddScoped<ICommanderAnalysis, CommanderAnalysis>();
builder.Services.AddScoped<ICandidateRanking, CandidateRanking>();
builder.Services.AddScoped<IEdhrecPoolService, EdhrecPoolService>();
builder.Services.AddScoped<CardVisionService>();
builder.Services.AddSingleton<UnansweredCards>();
builder.Services.AddScoped<ISynergyService, SynergyService>();
builder.Services.AddScoped<IDeckSuggestionsService, DeckSuggestionsService>();
builder.Services.AddScoped<IManaFineTuneService, ManaFineTuneService>();
builder.Services.AddScoped<IAiBuildService, AiBuildService>();
builder.Services.AddScoped<ICommanderSuggestionService, CommanderSuggestionService>();

builder.Services.AddSingleton<MtgEngine.Api.Services.Community.EdhrecRequestGate>();
builder.Services.AddTransient<MtgEngine.Api.Services.Community.EdhrecRequestHandler>();
builder.Services.AddScoped<MtgEngine.Api.Services.Community.ExploreService>();
builder.Services.AddScoped<MtgEngine.Api.Services.Community.ExploreDirectoryService>();
builder.Services.AddScoped<MtgEngine.Api.Services.Community.ExploreDeckCopyService>();
builder.Services.AddHttpClient("CommunityEdhrec", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Community:Edhrec:BaseUrl"] ?? "https://json.edhrec.com/");
    client.DefaultRequestHeaders.Add("User-Agent", "Compleat/0.1");
    client.Timeout = TimeSpan.FromSeconds(20);
    client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
}).AddHttpMessageHandler<MtgEngine.Api.Services.Community.EdhrecRequestHandler>();

// EDHREC JSON — community deck card recommendations
builder.Services.AddHttpClient("EdhrecApi", client =>
{
    client.BaseAddress = new Uri("https://json.edhrec.com/");
    client.DefaultRequestHeaders.Add("User-Agent", "Compleat/0.1 (contact@example.com)");
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(20);
}).AddHttpMessageHandler<MtgEngine.Api.Services.Community.EdhrecRequestHandler>();

// ---- Deck import -----------------------------------------
builder.Services.AddScoped<DeckImportService>();
// The live Scryfall lookups all imports share (#28); an invalid value stops startup.
builder.Services.AddOptions<DeckImportOptions>()
    .Bind(builder.Configuration.GetSection(DeckImportOptions.SectionName))
    .Validate(o => o.IsValid(), "DeckImport:LiveLookupsPerImport cannot be negative and DeckImport:LiveLookupsPerMinute must be above zero.")
    .ValidateOnStart();
builder.Services.AddSingleton<DeckImportLookupBudget>();
builder.Services.AddScoped<ICommanderSeeder, CommanderDeckSeeder>();
// The development seeding endpoints queue here; one job at a time, run off the request.
builder.Services.AddSingleton<CommanderSeedJobs>();
builder.Services.AddHostedService<CommanderSeedWorker>();

// ---- Auth ------------------------------------------------
builder.Services.AddScoped<TokenService>();
// Read once here so a bad LifeCounter:SeatTokenLifetime stops startup, rather than turning
// every login (AuthController builds the seat service) into a 503 later.
_ = SeatTokenService.ReadLifetime(builder.Configuration);
builder.Services.AddScoped<ISeatTokenService, SeatTokenService>();
builder.Services.AddScoped<AccountManagementService>();
builder.Services.AddScoped<CollectionMetadataService>();
builder.Services.AddScoped<StorageLocationService>();
builder.Services.AddScoped<CollectionExportService>();
builder.Services.AddScoped<CollectionImportService>();
builder.Services.AddScoped<DeckExportService>();
builder.Services.AddScoped<CollectionReadService>();
builder.Services.AddScoped<CandidateBrowseService>();
builder.Services.AddScoped<CommanderBrowseService>();
builder.Services.AddScoped<ICollectionReader>(sp => sp.GetRequiredService<ICollectionService>());
builder.Services.AddSingleton<CollectionReadCache>();
builder.Services.AddScoped<CollectionOwnershipService>();
builder.Services.AddScoped<CollectionMutationUndoService>();
builder.Services.AddScoped<UndoableCollectionChanges>();
builder.Services.AddScoped<CollectionCardChanges>();
builder.Services.AddScoped<PublicCollectionService>();
builder.Services.AddScoped<WishlistService>();
builder.Services.AddScoped<DeckOwnershipService>();
builder.Services.AddHostedService<CollectionUndoCleanupWorker>();
// Deleted collections and decks stay hidden for the retention window so Undo can restore them (#27).
builder.Services.AddOptions<DeletedCollectionOptions>()
    .Bind(builder.Configuration.GetSection(DeletedCollectionOptions.SectionName))
    .Validate(o => o.IsValid(), "DeletedCollections:RetentionDays must be at least 1.")
    .ValidateOnStart();
builder.Services.AddScoped<DeletedCollectionPurge>();
builder.Services.AddHostedService<DeletedCollectionPurgeWorker>();
builder.Services.AddScoped<IAccountEmailSender, AccountEmailSender>();
builder.Services.AddSingleton(TimeProvider.System);

var jwtKey = Encoding.UTF8.GetBytes(SecretConfig.JwtSecret(builder.Configuration));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opts =>
    {
        opts.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountManagementService>();
                if (context.Principal is null || !await accounts.ValidateAsync(context.Principal, context.HttpContext.RequestAborted))
                    context.Fail("That account session is no longer valid.");
            },
        };
        opts.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(jwtKey),
            ValidateIssuer = false,
            // Access tokens only. A life-counter seat token (TokenService.SeatAudience) is a
            // proof for filing one game and must be refused by every endpoint, so the
            // audience is what separates the two; see TokenService.
            ValidateAudience = true,
            ValidAudience = TokenService.AccessAudience,
            ClockSkew = TimeSpan.Zero,
            // Pin the algorithm: without this, any signature scheme the key can satisfy
            // is accepted, which is more surface than a symmetric-key setup needs.
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        };
    });

// Deny by default: any endpoint without explicit auth metadata requires a signed-in
// user. Public browsing (forum, commander stats, profiles, rules) opts out with
// [AllowAnonymous] — a forgotten attribute now fails closed instead of open.
builder.Services.AddAuthorization(o =>
{
    o.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

// ---- Rate limiting ---------------------------------------
// A per-IP global limiter plus named policies (RateLimiting/RateLimitPolicies.cs); the
// limits come from the RateLimiting configuration section.
builder.Services.AddApiRateLimiting(builder.Configuration);

// ---- CORS ------------------------------------------------
// Both settings are read before the host is built, so a bad one stops startup (#61).
var corsOrigins = CorsOrigins.Read(builder.Configuration, builder.Environment.IsDevelopment());
var trustedProxies = TrustedProxies.Read(builder.Configuration);
builder.Services.AddCors(opts =>
{
    opts.AddPolicy(CorsOrigins.Policy, policy =>
        policy
            .WithOrigins(corsOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
});

// ---- Health ----------------------------------------------
// What /health/ready asks (#62). Without cards the app works with less, so that check is never worse
// than degraded, not even when it fails itself.
var healthTimeout = TimeSpan.FromSeconds(5);
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", timeout: healthTimeout)
    .AddCheck<CardsHealthCheck>("cards", failureStatus: HealthStatus.Degraded, timeout: healthTimeout)
    .AddCheck<RulesHealthCheck>("rules", timeout: healthTimeout);
builder.Services.RememberReadiness();

// ---- Build -----------------------------------------------

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
    var databaseFile = DataLocations.DatabaseFile(connectionString);
    var isNew = !File.Exists(databaseFile);
    await db.Database.MigrateAsync();
    // Right on a first start. On any other the setting names the wrong place, and nothing else shows it.
    if (isNew && File.Exists(databaseFile))
        app.Logger.LogWarning("No database at {Database}, a new empty one was created", databaseFile);
}
app.Logger.LogInformation(
    "Data: database {Database}, bulk files {BulkData}, card cache {CardCache}, price files {PriceHistory}",
    DataLocations.DatabaseFile(connectionString),
    Path.GetFullPath(DataLocations.BulkData(app.Configuration)),
    Path.GetFullPath(DataLocations.CardCache(app.Configuration)),
    Path.GetFullPath(DataLocations.PriceHistory(app.Configuration)));

// First of all, so everything after it sees the client's address and scheme. Never without a
// configured proxy: the middleware would then believe every sender.
if (trustedProxies is not null)
    app.UseForwardedHeaders(trustedProxies);

// Ahead of the rest, so every response carries the headers, the exception handler's included.
app.UseSecurityHeaders(swaggerExempt: app.Environment.IsDevelopment());

// Must precede the endpoints it protects.
app.UseExceptionHandler();
// A path no route matches leaves with a bare 404; this gives it the problem body.
app.UseStatusCodePages(NotFoundProblem.WriteAsync);

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment())
    app.UseHsts();
app.UseHttpsRedirection();
app.UseCors(CorsOrigins.Policy);
app.UseAuthentication();
app.UseAuthorization();
// After authentication so the per-user partitions see the caller's claims.
app.UseRateLimiter();

app.MapControllers();

// For whatever watches the server: no sign-in and no limit, which would read as an outage.
// RememberedHealth keeps repeated calls cheap instead.
app.MapHealthChecks("/health/live", new() { Predicate = _ => false, ResponseWriter = HealthAnswer.WriteAsync })
    .AllowAnonymous().DisableRateLimiting();
app.MapHealthChecks("/health/ready", new() { ResponseWriter = HealthAnswer.WriteAsync })
    .AllowAnonymous().DisableRateLimiting();

app.Run();

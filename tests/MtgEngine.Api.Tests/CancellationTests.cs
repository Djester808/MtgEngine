using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A caller that leaves stops the work it started (#68): the paid model call, the card
/// lookups and the live Scryfall request each see the token, and nothing is written after.
/// Each fake holds its call open until its own token fires, so a token that is not passed
/// down leaves the call running and the test times out on the assertion instead of passing.
/// </summary>
public sealed class CancellationTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
            _owned[i].Dispose();
    }

    /// <summary>
    /// One held call: says when it arrives and whether its token fired. <see cref="Release"/>
    /// lets a call that is never cancelled finish, so a red run fails rather than hangs.
    /// </summary>
    internal sealed class Hold
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<T> OpenAsync<T>(T answer, CancellationToken ct)
        {
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }
            return answer;
        }

        /// <summary>Waits for the call, cancels it, and waits for the call to see that.</summary>
        public async Task CancelWhileHeldAsync(CancellationTokenSource leave)
        {
            try
            {
                await Entered.Task.WaitAsync(Patience);
                await leave.CancelAsync();
                await Cancelled.Task.WaitAsync(Patience);
            }
            finally
            {
                Release.TrySetResult();
            }
        }
    }

    /// <summary>A model that holds every call; or, given text, answers with it at once.</summary>
    private sealed class HeldModel(string? answer = null) : IAnthropicClient
    {
        public Hold Hold { get; } = new();

        public Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            var body = JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = answer ?? "{}" } } });
            return answer is null ? Hold.OpenAsync(body, ct) : Task.FromResult(body);
        }

        public Task<string> StreamTextAsync(
            AnthropicRequest request, Func<string, Task> onText,
            Func<int, Task>? onThinking = null, CancellationToken ct = default) =>
            SendAsync(request, ct);
    }

    /// <summary>Holds a name lookup; records every lookup it is asked for.</summary>
    private sealed class HeldLookup : ICardLookup
    {
        public Hold Hold { get; } = new();
        public List<string> Calls { get; } = [];

        public Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default)
        {
            Calls.Add(nameof(GetByNameAsync));
            return Hold.OpenAsync<CardDefinition?>(new CardDefinition { OracleId = "o", Name = name }, ct);
        }

        public Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default)
        {
            Calls.Add(nameof(GetPrintingsAsync));
            return Task.FromResult<PrintingDto[]>([]);
        }

        public Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Holds the two corpus searches the browse endpoints run.</summary>
    private sealed class HeldSearch : StubScryfallService, IScryfallService
    {
        public Hold Hold { get; } = new();
        public string? Searched { get; private set; }

        // by-name tries the name first and falls back to the search.
        public override Task<CardDefinition?> GetByNameAsync(string name) => Task.FromResult<CardDefinition?>(null);

        public Task<CardDefinition[]> SearchCommandersAsync(string? nameQuery, int limit, string? setCode, CancellationToken ct)
        {
            Searched = nameof(SearchCommandersAsync);
            return Hold.OpenAsync<CardDefinition[]>([], ct);
        }

        public Task<CardDefinition[]> SearchAsync(string query, int limit, int offset, string sortBy, string sortDir,
            bool matchCase, bool matchWord, bool useRegex, string? colorMode, bool literalName, CancellationToken ct)
        {
            Searched = nameof(SearchAsync);
            return Hold.OpenAsync<CardDefinition[]>([], ct);
        }
    }

    /// <summary>Holds every HTTP request until its token fires.</summary>
    private sealed class HeldNetwork : HttpMessageHandler, IHttpClientFactory
    {
        public Hold Hold { get; } = new();

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://catalog.invalid/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Hold.OpenAsync(new HttpResponseMessage(HttpStatusCode.NotFound), ct);
    }

    private MtgEngineDbContext Db()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        _owned.Add(connection);
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        _owned.Add(db);
        db.Database.EnsureCreated();
        return db;
    }

    // ---- The paid model calls ----

    [Fact]
    public async Task A_client_that_leaves_a_card_scan_cancels_the_model_call_and_looks_nothing_up()
    {
        var model = new HeldModel();
        var lookup = new HeldLookup();
        var api = new ApiFactory();
        _owned.Add(api);
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton<IAnthropicClient>(model);
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(lookup);
        }));
        _owned.Add(host);
        var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var token = await SignInAsync(api, http);
        using var leave = new CancellationTokenSource();

        var scan = http.SendAsync(ApiFactory.Post("/api/vision/identify-card",
            new { imageBase64 = TestImages.ScanFrame }, token), leave.Token);
        await model.Hold.CancelWhileHeldAsync(leave);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Empty(lookup.Calls);
    }

    [Fact]
    public async Task A_card_scan_whose_caller_leaves_during_the_name_lookup_stops_there()
    {
        var lookup = new HeldLookup();
        var vision = new CardVisionService(new HeldModel("""{"cardName":"Sol Ring","collectorNumber":null,"setName":null}"""),
            TestModels.Options, lookup, NullLogger<CardVisionService>.Instance);
        using var leave = new CancellationTokenSource();

        var scan = vision.IdentifyCardAsync(TestImages.ScanFrame, leave.Token);
        await lookup.Hold.CancelWhileHeldAsync(leave);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Equal([nameof(HeldLookup.GetByNameAsync)], lookup.Calls);
    }

    [Fact]
    public async Task A_caller_that_leaves_commander_analysis_cancels_the_model_call_and_caches_nothing()
    {
        var db = Db();
        var model = new HeldModel();
        var analysis = new CommanderAnalysis(
            new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights()),
            model,
            TestModels.Options,
            NullLogger<CommanderAnalysis>.Instance);
        using var leave = new CancellationTokenSource();

        var analyse = analysis.AnalyseAsync(Card("cmd", "Whenever you attack, draw a card."), leave.Token);
        await model.Hold.CancelWhileHeldAsync(leave);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analyse);
        Assert.Empty(await db.AiResponseCache.ToArrayAsync());
    }

    // ---- The AI cache ----

    [Fact]
    public async Task A_caller_that_leaves_while_the_model_answers_gets_no_cache_entry()
    {
        var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        using var leave = new CancellationTokenSource();

        // The answer arrives just as the caller goes: the write is the work left to stop.
        var call = cache.GetOrCreateAsync("kind", "v1", ["key"], async () =>
        {
            await leave.CancelAsync();
            return "answer";
        }, ct: leave.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Empty(await db.AiResponseCache.ToArrayAsync());
    }

    [Fact]
    public async Task A_cache_lookup_for_a_caller_that_has_left_never_calls_the_model()
    {
        var cache = new AiCacheService(Db(), NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetOrCreateAsync("kind", "v1", ["key"], () =>
        {
            calls++;
            return Task.FromResult("answer");
        }, ct: gone.Token));

        Assert.Equal(0, calls);
    }

    // ---- Scryfall search and lookups ----

    private BulkDataService Catalog(IHttpClientFactory network, out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "mtg-cancellation", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = dir,
            ["ScryfallCache:Directory"] = Path.Combine(dir, "cache"),
        }).Build();
        var catalog = new BulkDataService(
            new ScryfallService(network, NullLogger<ScryfallService>.Instance, config), network,
            NullLogger<BulkDataService>.Instance, config);
        _owned.Add(catalog);
        return catalog;
    }

    private async Task<BulkDataService> ReadyCatalogAsync(IHttpClientFactory network)
    {
        var catalog = Catalog(network, out var dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "oracle_cards.json"),
            """{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","name":"Sol Ring","type_line":"Artifact","cmc":1,"mana_cost":"{1}","oracle_text":"{T}: Add {C}{C}."}""");
        await catalog.RebuildIndexesAsync();
        return catalog;
    }

    [Fact]
    public async Task A_search_scan_stops_for_a_caller_that_has_left()
    {
        var catalog = await ReadyCatalogAsync(new HeldNetwork());
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();

        // o: takes the full scan rather than the name index.
        Assert.Single(await catalog.SearchAsync("o:add"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.SearchAsync("o:add", ct: gone.Token));
    }

    [Fact]
    public async Task A_catalogue_only_lookup_for_a_caller_that_has_left_is_not_answered()
    {
        ICardLookup catalog = await ReadyCatalogAsync(new HeldNetwork());
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();

        Assert.NotNull(await catalog.GetLocalByOracleIdAsync("00037840-6089-42ec-8c5c-281f9f474504"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.GetLocalByOracleIdAsync("00037840-6089-42ec-8c5c-281f9f474504", gone.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.GetLocalByScryfallIdAsync("a471b306-4941-4e46-a0cb-d92895c16f8a", gone.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.GetLocalByNameAsync("Sol Ring", gone.Token));
    }

    [Fact]
    public async Task A_lookup_that_misses_the_catalog_cancels_its_live_Scryfall_request()
    {
        var network = new HeldNetwork();
        ICardLookup catalog = await ReadyCatalogAsync(network);
        using var leave = new CancellationTokenSource();

        var lookup = catalog.GetByNameAsync("Not In The Catalog", leave.Token);
        await network.Hold.CancelWhileHeldAsync(leave);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
    }

    // ---- The browse endpoints ----

    [Theory]
    [InlineData("/api/commanders/search?q=sol", false, nameof(IScryfallService.SearchCommandersAsync))]
    [InlineData("/api/explore/search?q=sol&kind=commander", false, nameof(IScryfallService.SearchCommandersAsync))]
    [InlineData("/api/explore/search?q=sol&kind=card", false, nameof(IScryfallService.SearchAsync))]
    [InlineData("/api/cards/search?q=sol", true, nameof(IScryfallService.SearchAsync))]
    [InlineData("/api/cards/by-name?name=Sol%20Ring", true, nameof(IScryfallService.SearchAsync))]
    public async Task A_client_that_leaves_a_corpus_search_cancels_the_search(string path, bool signedIn, string search)
    {
        var cards = new HeldSearch();
        var api = new ApiFactory();
        _owned.Add(api);
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IScryfallService>();
            services.AddSingleton<IScryfallService>(cards);
        }));
        _owned.Add(host);
        var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (signedIn)
            request.Headers.Authorization = new("Bearer", await SignInAsync(api, http));
        using var leave = new CancellationTokenSource();

        var call = http.SendAsync(request, leave.Token);
        await cards.Hold.CancelWhileHeldAsync(leave);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(search, cards.Searched);
    }

    private static async Task<string> SignInAsync(ApiFactory api, HttpClient http)
    {
        await api.AddUserAsync("Jace");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    // Each lookup on a catalogue whose first index build has not finished.
    public static TheoryData<string> CatalogueReads =>
    [
        "SearchAsync", "GetByOracleIdAsync", "GetByNameAsync", "GetByScryfallIdAsync", "GetPrintingsAsync", "GetRulingsAsync",
        "GetLocalByNameAsync", "GetSetsAsync", "GetRecentSetsAsync", "SearchCommandersAsync",
        "GetLegalCardsByRoleAsync", "GetCandidatePoolAsync", "GetRecentCardNamesAsync",
    ];

    private static Task Read(BulkDataService catalog, string read, CancellationToken ct) => read switch
    {
        "SearchAsync" => catalog.SearchAsync("sol ring", ct: ct),
        "GetByOracleIdAsync" => catalog.GetByOracleIdAsync("00037840-6089-42ec-8c5c-281f9f474504", ct),
        "GetByNameAsync" => catalog.GetByNameAsync("Sol Ring", ct),
        "GetByScryfallIdAsync" => catalog.GetByScryfallIdAsync("a471b306-4941-4e46-a0cb-d92895c16f8a", ct),
        "GetPrintingsAsync" => catalog.GetPrintingsAsync("00037840-6089-42ec-8c5c-281f9f474504", ct),
        "GetRulingsAsync" => catalog.GetRulingsAsync("00037840-6089-42ec-8c5c-281f9f474504", ct),
        "GetLocalByNameAsync" => catalog.GetLocalByNameAsync("Sol Ring", ct),
        "GetSetsAsync" => catalog.GetSetsAsync(ct: ct),
        "GetRecentSetsAsync" => catalog.GetRecentSetsAsync(ct: ct),
        "SearchCommandersAsync" => catalog.SearchCommandersAsync(null, ct: ct),
        "GetLegalCardsByRoleAsync" => catalog.GetLegalCardsByRoleAsync(new HashSet<Domain.Enums.ManaColor>(), 2, ct: ct),
        "GetCandidatePoolAsync" => catalog.GetCandidatePoolAsync(new HashSet<Domain.Enums.ManaColor>(), ct: ct),
        "GetRecentCardNamesAsync" => catalog.GetRecentCardNamesAsync(
            new HashSet<string>(), new HashSet<Domain.Enums.ManaColor>(), ct: ct),
        _ => throw new ArgumentOutOfRangeException(nameof(read)),
    };

    [Theory]
    [MemberData(nameof(CatalogueReads))]
    public async Task A_read_waiting_for_the_catalogue_stops_there_when_its_caller_leaves(string read)
    {
        // The wait is up to thirty seconds; the caller leaves long before, and nothing goes online.
        var network = new HeldNetwork();
        var catalog = Catalog(network, out _);
        using var leave = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(catalog, read, leave.Token).WaitAsync(Patience));
        Assert.False(network.Hold.Entered.Task.IsCompleted);
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Oversized AI request bodies are a 400 that names the field, from model validation,
/// before any service runs; a body at exactly each limit gets past validation.
/// </summary>
/// <remarks>
/// Every AI service behind these endpoints is replaced by <see cref="ReachedService"/>, which
/// answers any call with a 404 carrying a fixed detail. So a 400 naming the field proves model
/// validation stopped the request, and that 404 proves validation let it through. The
/// requests go through MVC because <c>SynergyBatchRequest</c>'s limits sit on constructor
/// parameters, which <c>Validator.TryValidateObject</c> does not read.
/// </remarks>
public sealed class AiRequestLimitsEndpointTests : IDisposable
{
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";
    private static readonly Guid Any = Guid.Parse("5f0c1d3e-0000-4000-8000-000000000001");

    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private string? _token;

    public AiRequestLimitsEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddScoped(_ => ReachedService.Create<IDeckSuggestionsService>());
            services.AddScoped(_ => ReachedService.Create<ISynergyService>());
            services.AddScoped(_ => ReachedService.Create<IManaFineTuneService>());
            services.AddScoped(_ => ReachedService.Create<IAiBuildService>());
            services.AddScoped(_ => ReachedService.Create<ICommanderSuggestionService>());
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    /// <summary>Stands in for an AI service: any call means validation let the request through.</summary>
    public class ReachedService : DispatchProxy
    {
        public const string Detail = "Validation passed; the service was reached.";

        public static T Create<T>() where T : class => Create<T, ReachedService>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new ResourceNotFoundException(Detail);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await _http.SendAsync(request);
    }

    private sealed record TokenBody(string Token);

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        await _api.AddUserAsync("Limits");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Limits", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private static string Long(int length) => new('x', length);

    private static string[] Many(int count, int length = 4) =>
        [.. Enumerable.Range(0, count).Select(i => i.ToString("D" + length, System.Globalization.CultureInfo.InvariantCulture))];

    public static TheoryData<string, string, string> OversizedRequests()
    {
        var data = new TheoryData<string, string, string>();
        void Add(string path, object body, string field) => data.Add(path, JsonSerializer.Serialize(body), field);

        // One limit per row, everything else valid: each row proves one field is wired to
        // its cap. The per-entry rule itself is pinned in EachStringLengthTests.
        const string suggestions = "/api/decks/suggestions";
        Add(suggestions, new { commanderOracleId = RealId, commanderName = Long(201) }, "CommanderName");
        Add(suggestions, new { commanderOracleId = RealId, commanderText = Long(4001) }, "CommanderText");
        Add(suggestions, new { commanderOracleId = RealId, deckCardNames = Many(501) }, "DeckCardNames");
        Add(suggestions, new { commanderOracleId = RealId, deckCardNames = new[] { "Sol Ring", Long(201) } }, "DeckCardNames");
        Add(suggestions, new { commanderOracleId = RealId, deckTags = Many(51) }, "DeckTags");
        Add(suggestions, new { commanderOracleId = RealId, deckTags = new[] { Long(61) } }, "DeckTags");
        Add(suggestions, new { commanderOracleId = RealId, suggestionTags = Many(21) }, "SuggestionTags");
        Add(suggestions, new { commanderOracleId = RealId, suggestionTags = new[] { Long(61) } }, "SuggestionTags");
        Add("/api/decks/suggestions/stream", new { commanderOracleId = RealId, suggestionTags = new[] { Long(61) } }, "SuggestionTags");

        const string synergy = "/api/decks/synergy";
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, commanderName = Long(201) }, "CommanderName");
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, commanderText = Long(4001) }, "CommanderText");
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, cardName = Long(201) }, "CardName");
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, cardText = Long(4001) }, "CardText");
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, deckCardNames = Many(501) }, "DeckCardNames");
        Add(synergy, new { commanderOracleId = RealId, cardOracleId = RealId, deckCardNames = new[] { Long(201) } }, "DeckCardNames");

        const string batch = "/api/decks/synergy/batch";
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = Enumerable.Repeat(RealId, 41) }, "CardOracleIds");
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, focus = Many(71) }, "Focus");
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, focus = new[] { Long(61) } }, "Focus");
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, mode = "everything" }, "Mode");

        const string commanders = "/api/decks/commander-suggestions";
        Add(commanders, new { colors = new[] { "W", "U", "B", "R", "G", "C", "W" } }, "Colors");
        Add(commanders, new { colors = new[] { "WU" } }, "Colors");

        Add("/api/decks/mana-tune", new { format = "commander", deckCardNames = new[] { Long(201) }, activeColors = new[] { "G" } }, "DeckCardNames");

        Add($"/api/decks/{Any}/ai-refine/apply", new { swaps = new[] { new { @out = Long(201), @in = "Sol Ring", why = "" } } }, "Swaps[0].Out");
        Add($"/api/decks/{Any}/ai-refine/apply", new { swaps = new[] { new { @out = "Sol Ring", @in = Long(201), why = "" } } }, "Swaps[0].In");
        Add($"/api/decks/{Any}/ai-refine/apply", new { swaps = new[] { new { @out = "Sol Ring", @in = "Arcane Signet", why = Long(1001) } } }, "Swaps[0].Why");
        Add($"/api/decks/{Any}/ai-build/apply", new { commanderOracleId = RealId, cards = new[] { new { oracleId = RealId, name = Long(201) } } }, "Cards[0].Name");
        return data;
    }

    [Theory]
    [MemberData(nameof(OversizedRequests))]
    public async Task An_oversized_field_is_a_400_naming_it_before_any_service_runs(string path, string json, string field)
    {
        var response = await PostAsync(path, json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            problem.RootElement.TryGetProperty("errors", out var errors) && errors.TryGetProperty(field, out _),
            $"Expected a model-validation error for {field}; got {problem.RootElement}");
    }

    public static TheoryData<string, string> RequestsAtTheLimit()
    {
        var data = new TheoryData<string, string>();
        void Add(string path, object body) => data.Add(path, JsonSerializer.Serialize(body));

        // Each cap in AiRequestLimits at exactly its value, so a cap tightened below what the
        // client sends fails here, not in production. Lists at their count cap carry entries
        // at the length cap. The numbers are literals on purpose: built from the constants,
        // a tightened constant would shrink these requests with it and the rows would still pass.
        string[] names = [.. Many(500 - 1), Long(200)];
        string[] Tags(int count) => [.. Enumerable.Range(0, count).Select(i => i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + Long(60 - 2))];

        Add("/api/decks/suggestions", new
        {
            commanderOracleId = RealId,
            commanderName = Long(200),
            commanderText = Long(4000),
            deckCardNames = names,
            deckTags = Tags(50),
            suggestionTags = Tags(20),
        });
        Add("/api/decks/synergy", new
        {
            commanderOracleId = RealId,
            cardOracleId = RealId,
            commanderName = Long(200),
            commanderText = Long(4000),
            cardName = Long(200),
            cardText = Long(4000),
            deckCardNames = names,
        });

        const string batch = "/api/decks/synergy/batch";
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = Enumerable.Repeat(RealId, 40), focus = Tags(70) });
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, mode = "deck-aware" });
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, mode = "ideal" });
        Add(batch, new { commanderOracleId = RealId, cardOracleIds = new[] { RealId }, mode = "IDEAL" });

        Add("/api/decks/commander-suggestions", new { colors = new[] { "W", "U", "B", "R", "G", "C" } });
        Add("/api/decks/mana-tune", new { format = "commander", deckCardNames = names, activeColors = new[] { "G" } });
        Add($"/api/decks/{Any}/ai-refine/apply", new { swaps = new[] { new { @out = Long(200), @in = Long(200), why = Long(1000) } } });
        Add($"/api/decks/{Any}/ai-build/apply", new { commanderOracleId = RealId, cards = new[] { new { oracleId = RealId, name = Long(200) } } });

        // Shaped like the suggestions panel: a 30-card browse page, scored against the deck's
        // own tags plus the focus tags the player typed, with no mode.
        Add(batch, new
        {
            commanderOracleId = RealId,
            cardOracleIds = Enumerable.Repeat(RealId, 30),
            focus = new[] { "tribal", "wolves", "lifegain", "tokens", "sacrifice", "aristocrats", "werewolves" },
        });
        return data;
    }

    [Theory]
    [MemberData(nameof(RequestsAtTheLimit))]
    public async Task A_body_at_every_limit_passes_validation_and_reaches_the_service(string path, string json)
    {
        var response = await PostAsync(path, json);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"Expected the service to be reached; got {(int)response.StatusCode} {body}");
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(ReachedService.Detail, problem.RootElement.GetProperty("detail").GetString());
    }
}

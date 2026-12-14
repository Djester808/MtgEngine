using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Oversized AI request bodies are a 400 that names the field, from model validation,
/// before any service runs.
/// </summary>
/// <remarks>
/// The factory removes the bulk-data worker, so a request that did reach a service would
/// wait for a catalog that never loads; the client timeout turns that into a failure
/// rather than a hang. Asserting the field in <c>errors</c> proves the 400 came from model
/// validation and not from a check inside the service.
/// </remarks>
public sealed class AiRequestLimitsEndpointTests : IDisposable
{
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";
    private static readonly Guid Any = Guid.Parse("5f0c1d3e-0000-4000-8000-000000000001");

    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;
    private string? _token;

    public AiRequestLimitsEndpointTests()
    {
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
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
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());

        var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            problem.RootElement.TryGetProperty("errors", out var errors) && errors.TryGetProperty(field, out _),
            $"Expected a model-validation error for {field}; got {problem.RootElement}");
    }
}

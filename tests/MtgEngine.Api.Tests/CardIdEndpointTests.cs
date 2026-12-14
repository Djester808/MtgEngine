using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The #30 traversal ids through the real pipeline: routing and model validation must turn
/// them away before any card lookup runs. The factory removes the bulk-data worker, so a
/// request that did reach the card service would wait for a catalog that never loads; the
/// client timeout turns that into a failure instead of a hang.
/// </summary>
public sealed class CardIdEndpointTests : IDisposable
{
    private const string Traversal = @"..\..\..\cards\0000419b-0bba-4488-8f7a-6194544ce91e";
    private const string UpperCase = "00037840-6089-42EC-8C5C-281F9F474504";
    private const string Braced = "{00037840-6089-42ec-8c5c-281f9f474504}";
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";

    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CardIdEndpointTests()
    {
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    private sealed record TokenBody(string Token);

    private string? _token;

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        await _api.AddUserAsync("Prober");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Prober", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await _http.SendAsync(request);
    }

    [Theory]
    [InlineData("/api/cards/..%5C..%5C..%5Cplanted")]
    [InlineData("/api/cards/..%5C..%5C..%5Cplanted/rulings")]
    [InlineData("/api/cards/printings/..%5C..%5Cx/price-history")]
    [InlineData("/api/commanders/..%5C..%5C..%5Cplanted")]
    public async Task TraversalRouteIdsAreNotFound(string path)
    {
        var response = await SendAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static readonly Guid Any = Guid.Parse("5f0c1d3e-0000-4000-8000-000000000001");

    public static TheoryData<string, string, string, string> BadCardIdRequests()
    {
        var data = new TheoryData<string, string, string, string>();
        // One bad id per field: which ids CardId refuses is pinned in CardIdValidationTests;
        // this proves each request field is wired to it.
        data.Add("POST", $"/api/collections/{Any}/cards", JsonSerializer.Serialize(new { oracleId = Traversal }), "OracleId");
        data.Add("POST", $"/api/collections/{Any}/cards", JsonSerializer.Serialize(new { oracleId = RealId, scryfallId = Traversal }), "ScryfallId");
        data.Add("PUT", $"/api/collections/{Any}/cards/{Any}", JsonSerializer.Serialize(new { quantity = 1, quantityFoil = 0, scryfallId = Traversal }), "ScryfallId");
        data.Add("POST", "/api/decks", JsonSerializer.Serialize(new { name = "Deck", commanderOracleId = Traversal }), "CommanderOracleId");
        data.Add("PUT", $"/api/decks/{Any}", JsonSerializer.Serialize(new { name = "Deck", secondaryCommanderOracleId = Traversal }), "SecondaryCommanderOracleId");
        data.Add("POST", $"/api/decks/{Any}/ai-build/apply", JsonSerializer.Serialize(new { commanderOracleId = Traversal }), "CommanderOracleId");
        data.Add("GET", "/api/cards/candidates?commanderOracleId=" + Uri.EscapeDataString(Traversal), "", "commanderOracleId");
        data.Add("POST", "/api/decks/synergy/batch", JsonSerializer.Serialize(new { commanderOracleId = Traversal, cardOracleIds = new[] { RealId } }), "CommanderOracleId");
        data.Add("POST", "/api/decks/synergy/batch", JsonSerializer.Serialize(new { commanderOracleId = RealId, cardOracleIds = new[] { RealId, Traversal } }), "CardOracleIds");
        data.Add("POST", "/api/decks/synergy", JsonSerializer.Serialize(new { commanderOracleId = Traversal, cardOracleId = RealId }), "CommanderOracleId");
        data.Add("POST", "/api/decks/synergy", JsonSerializer.Serialize(new { commanderOracleId = RealId, cardOracleId = Traversal }), "CardOracleId");
        data.Add("POST", "/api/decks/suggestions", JsonSerializer.Serialize(new { commanderOracleId = Traversal }), "CommanderOracleId");
        data.Add("POST", $"/api/decks/{Any}/ai-build", JsonSerializer.Serialize(new { commanderOracleId = Traversal }), "CommanderOracleId");
        return data;
    }

    [Theory]
    [MemberData(nameof(BadCardIdRequests))]
    public async Task BadCardIdsInRequestsAreRejectedByName(string method, string path, string json, string field)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = json.Length == 0 ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());

        var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var messages = problem.RootElement.GetProperty("errors").GetProperty(field).EnumerateArray().Select(e => e.GetString());
        Assert.Contains($"{field} must be a card id.", messages);
    }

    [Fact]
    public async Task CanonicalIdPassesValidation()
    {
        // Gets past model validation to the service, which finds no such collection.
        var response = await SendAsync(HttpMethod.Put, $"/api/collections/{Any}/cards/{Any}", new { quantity = 1, quantityFoil = 0, scryfallId = RealId });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed record DeckBody(Guid Id, string? CommanderOracleId, string? SecondaryCommanderOracleId);

    [Fact]
    public async Task DeckCommanderInAnyGuidSpellingIsStoredCanonically()
    {
        var created = await SendAsync(HttpMethod.Post, "/api/decks", new { name = "Deck", format = "commander", commanderOracleId = UpperCase, secondaryCommanderOracleId = Braced });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var deck = (await created.Content.ReadFromJsonAsync<DeckBody>())!;
        Assert.Equal((RealId, RealId), (deck.CommanderOracleId, deck.SecondaryCommanderOracleId));

        // A client echoing a differently spelled id back on a metadata edit is not refused.
        var updated = await SendAsync(HttpMethod.Put, $"/api/decks/{deck.Id}", new { name = "Deck", commanderOracleId = Braced, secondaryCommanderOracleId = UpperCase });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var after = (await updated.Content.ReadFromJsonAsync<DeckBody>())!;
        Assert.Equal((RealId, RealId), (after.CommanderOracleId, after.SecondaryCommanderOracleId));
    }

    [Fact]
    public async Task AbsentCommanderIsAllowed()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/decks", new { name = "No commander" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }
}

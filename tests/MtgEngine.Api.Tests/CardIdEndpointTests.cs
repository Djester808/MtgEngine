using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Services;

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

    private const string Printing = "a471b306-4941-4e46-a0cb-d92895c16f8a";
    private const string Commander = "021b91ea-18d8-4b50-97da-dd003380cd68";
    private const string CommanderPrinting = "5be300b8-af07-4f90-91ce-888b14dd9be0";
    private const string Unknown = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-id-inputs", Guid.NewGuid().ToString("N"));
    private readonly ApiFactory _api;
    private readonly HttpClient _http;

    public CardIdEndpointTests()
    {
        _api = new ApiFactory(
            ("BulkData:Directory", _dir),
            ("ScryfallCache:Directory", Path.Combine(_dir, "cache")));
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

    private async Task LoadCatalogAsync(string usd = "3.00")
    {
        Directory.CreateDirectory(_dir);
        string Card(string id, string oracle, string name) => JsonSerializer.Serialize(new
        {
            id,
            oracle_id = oracle,
            name,
            type_line = "Artifact",
            image_uris = new { normal = $"https://cards.scryfall.io/normal/front/0/0/{id}.jpg" },
            prices = new { usd },
            lang = "en",
            set = "lea",
            legalities = new { commander = "legal" },
            finishes = new[] { "nonfoil" },
        });
        string[] cards = [Card(Printing, RealId, "Sol Ring"), Card(CommanderPrinting, Commander, "Omo")];
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), cards);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"), cards);
        await _api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();

        // A fallback lookup would find this card. It is absent from the local catalogue.
        var cache = Directory.CreateDirectory(Path.Combine(_dir, "cache", "by-oracle"));
        await File.WriteAllTextAsync(Path.Combine(cache.FullName, Unknown + ".json"), Card(Unknown, Unknown, "Fallback"));
    }

    private Task<HttpResponseMessage> PinAsync(string id) =>
        SendAsync(HttpMethod.Put, "/api/profile/me", new { favoriteCommanderOracleId = id });

    private Task<string?> StoredPinAsync() =>
        _api.WithDbAsync(db => db.Users.Select(u => u.FavoriteCommanderOracleId).SingleAsync());

    [Fact]
    public async Task ProfileStoresCanonicalCommanderAndBlankClearsTheStoredPin()
    {
        await LoadCatalogAsync();
        Assert.Equal(HttpStatusCode.OK, (await PinAsync(UpperCase)).StatusCode);
        Assert.Equal(RealId, await StoredPinAsync());
        Assert.Equal(HttpStatusCode.OK, (await PinAsync("  ")).StatusCode);
        Assert.Null(await StoredPinAsync());
    }

    [Theory]
    [InlineData(Traversal)]
    [InlineData(Unknown)]
    public async Task InvalidCommanderLeavesThePreviousPinIntact(string id)
    {
        await LoadCatalogAsync();
        Assert.Equal(HttpStatusCode.OK, (await PinAsync(RealId)).StatusCode);
        var response = await PinAsync(id);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("That commander could not be found.", problem.GetProperty("detail").GetString());
        Assert.Equal(RealId, await StoredPinAsync());
    }

    private async Task<Guid> CreateDeckAsync()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/decks", new { name = "Plan", format = "commander", commanderOracleId = Commander });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeckBody>())!.Id;
    }

    [Theory]
    [InlineData(Traversal, null, "OracleId")]
    [InlineData(RealId, Traversal, "ScryfallId")]
    [InlineData(Unknown, null, null)]
    [InlineData(RealId, Unknown, null)]
    [InlineData(RealId, CommanderPrinting, null)]
    public async Task InvalidSecondPlanIdRefusesTheWholeWrite(string oracleId, string? scryfallId, string? field)
    {
        await LoadCatalogAsync();
        var deck = await CreateDeckAsync();
        var response = await SendAsync(HttpMethod.Post, $"/api/decks/{deck}/ai-build/apply", new
        {
            commanderOracleId = Commander,
            cards = new object[]
            {
                new { name = "Sol Ring", oracleId = RealId },
                new { name = "Sol Ring", oracleId, scryfallId },
            },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        // A malformed id is refused by validation, which names the field; a well-formed one the
        // catalogue does not hold is refused by the service, which names the card.
        if (field is null)
            Assert.Equal("Card 2 of the plan is not in the catalogue.", problem.GetProperty("detail").GetString());
        else
            Assert.Equal($"{field} must be a card id.", problem.GetProperty("errors").GetProperty($"Cards[1].{field}")[0].GetString());
        Assert.False(await _api.WithDbAsync(db => db.CollectionCards.AnyAsync()));
    }

    [Theory]
    [InlineData(Unknown)]
    public async Task UnknownPlanCommanderReturnsAFixedDetail(string commanderOracleId)
    {
        await LoadCatalogAsync();
        var deck = await CreateDeckAsync();
        var response = await SendAsync(HttpMethod.Post, $"/api/decks/{deck}/ai-build/apply", new
        {
            commanderOracleId,
            cards = new[] { new { oracleId = RealId, name = "Sol Ring" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("That commander could not be found.", problem.GetProperty("detail").GetString());
        Assert.False(await _api.WithDbAsync(db => db.CollectionCards.AnyAsync()));
    }

    [Theory]
    [InlineData("any", "3.01", 1)]
    [InlineData("budget", "3.00", 1)]
    [InlineData("budget", "3.01", 0)]
    [InlineData("budget", "0.00", 0)]
    public async Task ApplyUsesTheCatalogIdentityAndPrintingPriceDespiteAWrongName(string priceRange, string usd, int added)
    {
        await LoadCatalogAsync(usd);
        var deck = await CreateDeckAsync();
        var response = await SendAsync(HttpMethod.Post, $"/api/decks/{deck}/ai-build/apply", new
        {
            priceRange,
            commanderOracleId = Commander.ToUpperInvariant(),
            cards = new[] { new { name = "Omo", oracleId = Braced, scryfallId = Printing.ToUpperInvariant() } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(added, result.GetProperty("cardsAdded").GetInt32());
        var rows = await _api.WithDbAsync(db => db.CollectionCards.Where(c => c.CollectionId == deck && c.OracleId != Commander).ToListAsync());
        if (added == 0)
        {
            Assert.Equal(1, result.GetProperty("skippedByReason").GetProperty("above-price-ceiling").GetInt32());
            Assert.Empty(rows);
            return;
        }
        var row = Assert.Single(rows);
        Assert.Equal(RealId, row.OracleId);
        Assert.Equal(Printing, row.ScryfallId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cards.scryfall.io.")]
    [InlineData("cards.scryfall.io:443")]
    [InlineData("https://cards.scryfall.io")]
    [InlineData("%63ards.scryfall.io")]
    public void AnUnusableImageHostStopsTheStart(string host)
    {
        using var api = new ApiFactory(("Scryfall:ImageHost", host));
        var failure = Assert.Throws<OptionsValidationException>(() => api.Client());
        Assert.Equal("Scryfall:ImageHost must be a host name, such as cards.scryfall.io.", failure.Message);
    }

    [Fact]
    public async Task TheConfiguredImageHostRulesCreatesAndUpdates()
    {
        using var api = new ApiFactory(("Scryfall:ImageHost", "images.example.test"));
        using var http = api.Client();
        await api.AddUserAsync("Hoster");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Hoster", password = ApiFactory.Password }));
        var token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, string cover)
        {
            var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(new { name = "Deck", coverUri = cover }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(request);
        }

        const string configured = "https://images.example.test/a.jpg";
        const string standard = "https://cards.scryfall.io/a.jpg";
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/decks", standard)).StatusCode);
        var created = await Send(HttpMethod.Post, "/api/decks", configured);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<DeckBody>())!.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"/api/decks/{id}", standard)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"/api/decks/{id}", "https://images.example.test/b.jpg")).StatusCode);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }
}

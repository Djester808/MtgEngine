using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Status and ProblemDetails body of every controller failure path #66 moved out of the
/// controllers, through the real pipeline. Card lookups answer "unknown card" from
/// <see cref="NoCards"/>, so nothing reaches Scryfall.
/// </summary>
public sealed class ControllerErrorEndpointTests : IDisposable
{
    private const string Card = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Secret = "db01.internal.example";

    private readonly ApiFactory _api = new();
    private WebApplicationFactory<Program> _host;
    private HttpClient _http;
    private string? _token;

    public ControllerErrorEndpointTests()
    {
        (_host, _http) = Start(_ => { });
    }

    private (WebApplicationFactory<Program>, HttpClient) Start(Action<IServiceCollection> extra)
    {
        var host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup, NoCards>();
            extra(services);
        }));
        var http = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        return (host, http);
    }

    /// <summary>Restarts the host with one more service override (same database, same users).</summary>
    private void Restart(Action<IServiceCollection> extra)
    {
        _http.Dispose();
        _host.Dispose();
        (_host, _http) = Start(extra);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        await _api.AddUserAsync("Errors");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Errors", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<HttpResponseMessage> SendAsync(string method, string path, object? body = null, string? bearer = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? await TokenAsync());
        return await _http.SendAsync(request);
    }

    private async Task<Guid> CreateAsync(string path)
    {
        var response = await SendAsync("POST", path, new { name = "Pile" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>The problem document, after checking the status on the wire and in the body agree.</summary>
    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"Expected {(int)status}, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(text).RootElement.Clone();
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        // The fields the framework's own problems carry, whichever of the two wrote this one.
        Assert.StartsWith("https://tools.ietf.org/html/rfc9110#section-15.", problem.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));
        return problem;
    }

    private static string? Detail(JsonElement problem) =>
        problem.TryGetProperty("detail", out var detail) ? detail.GetString() : null;

    // ---- Not found: the same 404, now from the service ----

    [Fact]
    public async Task Updating_an_unknown_deck_is_a_404_naming_the_deck()
    {
        var problem = await ProblemAsync(await SendAsync("PUT", $"/api/decks/{Guid.NewGuid()}", new { name = "x" }), HttpStatusCode.NotFound);

        Assert.Equal("Deck not found", Detail(problem));
    }

    [Fact]
    public async Task Updating_an_unknown_collection_is_a_404_naming_the_collection()
    {
        var problem = await ProblemAsync(await SendAsync("PUT", $"/api/collections/{Guid.NewGuid()}", new { name = "x" }), HttpStatusCode.NotFound);

        Assert.Equal("Collection not found", Detail(problem));
    }

    [Fact]
    public async Task Updating_an_unknown_card_in_a_deck_is_a_404_naming_the_card()
    {
        var deck = await CreateAsync("/api/decks");

        var problem = await ProblemAsync(await SendAsync("PUT", $"/api/decks/{deck}/cards/{Guid.NewGuid()}", new { quantity = 1 }), HttpStatusCode.NotFound);

        Assert.Equal("Collection card not found", Detail(problem));
    }

    [Fact]
    public async Task Adding_a_card_to_an_unknown_deck_is_a_404_naming_the_collection()
    {
        var problem = await ProblemAsync(await SendAsync("POST", $"/api/decks/{Guid.NewGuid()}/cards", new { oracleId = Card, quantity = 1 }), HttpStatusCode.NotFound);

        Assert.Equal("Collection not found.", Detail(problem));
    }

    [Fact]
    public async Task Adding_a_card_to_an_unknown_collection_is_a_404_naming_the_collection()
    {
        var problem = await ProblemAsync(await SendAsync("POST", $"/api/collections/{Guid.NewGuid()}/cards", new { oracleId = Card, quantity = 1 }), HttpStatusCode.NotFound);

        Assert.Equal("Collection not found.", Detail(problem));
    }

    [Fact]
    public async Task Deleting_a_collection_through_the_deck_route_is_a_404_naming_the_deck()
    {
        var collection = await CreateAsync("/api/collections");

        var problem = await ProblemAsync(await SendAsync("DELETE", $"/api/decks/{collection}"), HttpStatusCode.NotFound);

        Assert.Equal("Deck not found.", Detail(problem));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync("GET", $"/api/collections/{collection}")).StatusCode);
    }

    [Fact]
    public async Task Looking_up_rows_in_a_collection_you_do_not_own_is_a_404_not_a_500()
    {
        var problem = await ProblemAsync(await SendAsync("POST", $"/api/collections/{Guid.NewGuid()}/rows", new[] { Card }), HttpStatusCode.NotFound);

        Assert.Equal("Collection not found", Detail(problem));
    }

    // ---- Undo offers survive the move into a service ----

    [Fact]
    public async Task Card_changes_still_offer_undo_of_the_right_kind()
    {
        var collection = await CreateAsync("/api/collections");

        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Card, quantity = 1 });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        AssertUndo(add, "add", OfferedForAnHour, collection);
        var row = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var again = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Card, quantity = 1 });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(2, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quantity").GetInt32());

        var edit = await SendAsync("PUT", $"/api/collections/{collection}/cards/{row}", new { quantity = 3 });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        AssertUndo(edit, "edit", OfferedBriefly, collection);

        var remove = await SendAsync("DELETE", $"/api/collections/{collection}/cards/{row}");
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        AssertUndo(remove, "remove", OfferedBriefly, collection);
        var removed = await remove.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal([row], removed.GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Equal(0, removed.GetProperty("summary").GetProperty("totalRows").GetInt32());
    }

    [Fact]
    public async Task Adding_a_card_to_a_deck_offers_undo()
    {
        var deck = await CreateAsync("/api/decks");

        var add = await SendAsync("POST", $"/api/decks/{deck}/cards", new { oracleId = Card, quantity = 1 });

        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        AssertUndo(add, "add", OfferedForAnHour, deck);
    }

    [Fact]
    public async Task Moving_a_card_offers_undo_naming_both_ends()
    {
        var from = await CreateAsync("/api/collections");
        var to = await CreateAsync("/api/collections");
        var add = await SendAsync("POST", $"/api/collections/{from}/cards", new { oracleId = Card, quantity = 2 });
        var row = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var one = await SendAsync("POST", $"/api/collections/{from}/cards/{row}/move", new { targetCollectionId = to, quantity = 1 });
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        AssertUndo(one, "move", OfferedBriefly, from, to);

        var many = await SendAsync("POST", $"/api/collections/{from}/cards/move", new { targetCollectionId = to, cardIds = new[] { row } });
        Assert.Equal(HttpStatusCode.OK, many.StatusCode);
        AssertUndo(many, "move", OfferedBriefly, from, to);
    }

    // ---- A card row needs one copy, counted on the row the update leaves (#234) ----

    /// <summary>A collection holding one etched copy of <see cref="Card"/>, and that row's id.</summary>
    private async Task<(Guid Collection, Guid Row)> EtchedOnlyRowAsync()
    {
        var collection = await CreateAsync("/api/collections");
        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Card, quantity = 0, quantityFoil = 0, quantityEtched = 1 });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        return (collection, (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    private async Task<JsonElement> StoredRowAsync(Guid collection, Guid row)
    {
        var detail = await (await SendAsync("GET", $"/api/collections/{collection}")).Content.ReadFromJsonAsync<JsonElement>();
        return detail.GetProperty("cards").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == row);
    }

    [Fact]
    public async Task Saving_notes_on_an_etched_only_row_without_its_etched_count_keeps_the_copy_and_stores_the_notes()
    {
        var (collection, row) = await EtchedOnlyRowAsync();

        // What the collection screen's notes save sends: no quantityEtched.
        var save = await SendAsync("PUT", $"/api/collections/{collection}/cards/{row}", new { quantity = 0, quantityFoil = 0, notes = "Signed", updateNotes = true });

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var stored = await StoredRowAsync(collection, row);
        Assert.Equal("Signed", stored.GetProperty("notes").GetString());
        Assert.Equal(1, stored.GetProperty("quantityEtched").GetInt32());
    }

    [Fact]
    public async Task Setting_all_three_counts_to_zero_is_a_400_and_leaves_the_row()
    {
        var (collection, row) = await EtchedOnlyRowAsync();

        var problem = await ProblemAsync(
            await SendAsync("PUT", $"/api/collections/{collection}/cards/{row}", new { quantity = 0, quantityFoil = 0, quantityEtched = 0, notes = "Gone", updateNotes = true }),
            HttpStatusCode.BadRequest);

        Assert.Equal("Total quantity must be at least 1.", problem.GetProperty("errors").GetProperty("Quantity")[0].GetString());
        var stored = await StoredRowAsync(collection, row);
        Assert.Equal(1, stored.GetProperty("quantityEtched").GetInt32());
        Assert.Null(stored.TryGetProperty("notes", out var notes) ? notes.GetString() : null);
    }

    [Fact]
    public async Task Zeroing_a_row_with_no_etched_copies_without_naming_etched_is_a_400_from_the_service()
    {
        var collection = await CreateAsync("/api/collections");
        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Card, quantity = 2 });
        var row = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var problem = await ProblemAsync(
            await SendAsync("PUT", $"/api/collections/{collection}/cards/{row}", new { quantity = 0, quantityFoil = 0 }),
            HttpStatusCode.BadRequest);

        Assert.Equal("Total quantity must be at least one and no finish may be negative.", Detail(problem));
        Assert.Equal(2, (await StoredRowAsync(collection, row)).GetProperty("quantity").GetInt32());
    }

    private static readonly TimeSpan OfferedForAnHour = TimeSpan.FromHours(1);
    private static readonly TimeSpan OfferedBriefly = TimeSpan.FromSeconds(5);

    private void AssertUndo(HttpResponseMessage response, string kind, TimeSpan offeredFor, params Guid[] collections)
    {
        Assert.True(Guid.TryParse(response.Headers.GetValues("X-Compleat-Undo").Single(), out _));
        // Round-trip format, and the window the kind is offered for: an add for an hour, the rest for seconds.
        var expires = DateTime.ParseExact(response.Headers.GetValues("X-Compleat-Undo-Expires").Single(), "O",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(_api.UndoClock.GetUtcNow().UtcDateTime + offeredFor, expires.ToUniversalTime());
        Assert.Equal(string.Join(",", collections), response.Headers.GetValues("X-Compleat-Undo-Collections").Single());
        Assert.Equal(kind, response.Headers.GetValues("X-Compleat-Undo-Kind").Single());
    }

    // ---- Deck import: what reaches the client from a failure ----

    private Task<HttpResponseMessage> ImportAsync(string? url = null, string? text = null) =>
        SendAsync("POST", "/api/decks/import", new { name = "Imported", url, text });

    // Restoring the URL branch or requesting even an unused client fails these checks.
    [Theory]
    [InlineData(null, "Paste the list or choose a file.")]
    [InlineData("https://example.com/decks/1", "Paste the list or choose a file. Importing from a web address was removed.")]
    public async Task Missing_text_is_a_fixed_400_without_a_network_client(string? url, string detail)
    {
        var factory = new NoClients();
        Restart(services => services.AddSingleton<IHttpClientFactory>(factory));
        var problem = await ProblemAsync(await ImportAsync(url), HttpStatusCode.BadRequest);
        Assert.Equal(detail, Detail(problem));
        Assert.Empty(factory.Requested);
    }

    // Giving the URL priority over text would refuse the paste or ask for a client.
    [Fact]
    public async Task A_paste_ignores_a_legacy_url_without_requesting_a_client()
    {
        var factory = new NoClients();
        Restart(services => services.AddSingleton<IHttpClientFactory>(factory));
        var response = await ImportAsync("https://example.com/decks/1", "1 Unknown");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("1x Unknown", Assert.Single(body.RootElement.GetProperty("unresolvedCards").EnumerateArray()).GetString());
        Assert.Empty(factory.Requested);
    }

    // A required name rejects the first request. Treating the literal as a placeholder renames the second.
    [Fact]
    public async Task Missing_name_uses_About_but_the_literal_Imported_Deck_wins()
    {
        const string list = "About\nName Actual\n\nDeck\n100 Sol Ring";
        var missing = await SendAsync("POST", "/api/decks/import", new { text = list });
        var named = await SendAsync("POST", "/api/decks/import", new { name = "Imported Deck", text = list });
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
        var body = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Actual", body.GetProperty("deck").GetProperty("name").GetString());
        var issue = Assert.Single(body.GetProperty("issues").EnumerateArray());
        Assert.Equal(5, issue.GetProperty("line").GetInt32());
        Assert.Equal("100 Sol Ring", issue.GetProperty("text").GetString());
        Assert.Equal("quantity", issue.GetProperty("reason").GetString());
        Assert.Equal("Imported Deck", (await named.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deck").GetProperty("name").GetString());
    }

    // Dropping the owner predicate leaks this exact deck. Ignoring file binding loses its foil sideboard.
    [Fact]
    public async Task Uploaded_deck_belongs_only_to_the_caller_and_needs_no_http_client()
    {
        var factory = new NoClients();
        Restart(services =>
        {
            services.AddSingleton<IHttpClientFactory>(factory);
            services.AddSingleton<ICardLookup>(ImportCatalog.Samples());
        });
        var token = await TokenAsync();
        using var form = new MultipartFormDataContent { { new StringContent("Sideboard\n2 Sol Ring (CMR) 472 *F*"), "file", "cards.txt" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/decks/import/file?name=Mine&format=modern") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(factory.Requested);
        var deck = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deck");
        Assert.Equal("Mine", deck.GetProperty("name").GetString());
        Assert.Equal("modern", deck.GetProperty("format").GetString());
        var card = Assert.Single(deck.GetProperty("cards").EnumerateArray());
        Assert.Equal("side", card.GetProperty("board").GetString());
        Assert.Equal(2, card.GetProperty("quantityFoil").GetInt32());
        var path = $"/api/decks/{deck.GetProperty("id").GetGuid()}";
        await _api.AddUserAsync("Other");
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Other", password = ApiFactory.Password }));
        var other = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync("GET", path, bearer: other)).StatusCode);
    }

    [Fact]
    public async Task A_framework_exception_during_import_does_not_reach_the_client()
    {
        Restart(services => services.AddScoped<ICollectionService, ThrowsOnCreate>());

        var response = await ImportAsync(text: "1 Sol Ring");
        var problem = await ProblemAsync(response, HttpStatusCode.InternalServerError);

        Assert.DoesNotContain(Secret, problem.GetRawText());
        Assert.Null(Detail(problem));
    }

    // ---- A token that is missing a claim the action needs ----

    [Fact]
    public async Task Publishing_with_a_token_that_has_no_username_is_a_401_not_a_500()
    {
        var nameless = await NamelessTokenAsync();

        var problem = await ProblemAsync(await SendAsync("POST", "/api/forum", new { deckId = Guid.NewGuid() }, nameless), HttpStatusCode.Unauthorized);

        Assert.Equal("Sign in again to continue.", Detail(problem));
    }

    /// <summary>
    /// A token signed with the host's key for a live session, carrying every claim the bearer
    /// check needs and no username — the shape a token minted before the name claim existed
    /// would have.
    /// </summary>
    private async Task<string> NamelessTokenAsync()
    {
        var issued = new JwtSecurityTokenHandler().ReadJwtToken(await TokenAsync());
        string Claim(string type) => issued.Claims.Single(c => c.Type == type).Value;
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, Claim("nameid")),
                new Claim("ver", Claim("ver")),
                new Claim("session", Claim("session")),
            ]),
            Audience = TokenService.AccessAudience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64))), SecurityAlgorithms.HmacSha256),
        }));
    }

    // ---- Timeouts: only a call to the model is named as the AI's (#989) ----

    [Fact]
    public async Task A_non_model_timeout_is_a_504_that_does_not_name_the_AI()
    {
        Restart(services => services.AddScoped<ICollectionService>(_ => new ThrowsOnCreate { Timeout = true }));
        var problem = await ProblemAsync(await ImportAsync(text: "1 Unknown"), HttpStatusCode.GatewayTimeout);

        Assert.Equal("Request timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The server took too long. Try again in a moment.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
    }

    [Fact]
    public async Task A_model_call_that_times_out_is_a_504_naming_the_AI_provider()
    {
        Restart(services =>
        {
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton<IAnthropicClient, AnthropicClient>();
            services.AddHttpClient("AnthropicApi").ConfigurePrimaryHttpMessageHandler(() => new TimedOutProvider());
        });

        var response = await SendAsync("POST", "/api/vision/identify-card", new { imageBase64 = TestImages.ScanFrame });
        var problem = await ProblemAsync(response, HttpStatusCode.GatewayTimeout);

        Assert.Equal("AI provider timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The AI provider did not respond in time. Please retry.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
    }

    // ---- Fakes for the boundaries this class does not own ----

    private sealed class NoClients : IHttpClientFactory
    {
        public List<string> Requested { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Requested.Add(name);
            throw new InvalidOperationException();
        }
    }

    private sealed class TimedOutProvider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException($"The request to {Secret} timed out.");
    }

    /// <summary>A catalogue with no cards in it.</summary>
    private sealed class NoCards : ICardLookup
    {
        public Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
        public Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
        public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
        public Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<PrintingDto[]>([]);
        public Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<RulingDto[]>([]);
    }

    /// <summary>An EF-style failure whose message names a host — what the old catch sent to the client.</summary>
    private sealed class ThrowsOnCreate : StubCollectionService
    {
        public bool Timeout { get; init; }

        public override Task<Guid> CreateDeckWithCardsAsync(string userId, CreateDeckRequest request, IReadOnlyList<PreparedCardAdd> adds, DeckCopySeed? copy, CancellationToken ct = default)
        {
            if (Timeout)
                throw new TaskCanceledException(Secret);
            throw new InvalidOperationException($"A second operation was started on this context instance before a previous operation completed ({Secret}).");
        }
    }
}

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
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Status and ProblemDetails body of every controller failure path #66 moved out of the
/// controllers, through the real pipeline: the ones that had to stay the same, and the three
/// the issue changes (a framework exception's message, upstream deck-site failures, a missing
/// claim).
/// </summary>
/// <remarks>
/// The deck site is the one boundary faked: the named <c>DeckImport</c> client answers from
/// <see cref="DeckSite"/>, so no test reaches Moxfield or Archidekt. Card lookups answer
/// "unknown card" from <see cref="NoCards"/>, so nothing reaches Scryfall either.
/// </remarks>
public sealed class ControllerErrorEndpointTests : IDisposable
{
    private const string Card = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Secret = "db01.internal.example";

    private readonly ApiFactory _api = new();
    private readonly DeckSite _site = new();
    private readonly LogCapture _logs = new();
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
            services.AddHttpClient("DeckImport").ConfigurePrimaryHttpMessageHandler(() => _site);
            services.AddSingleton<ILoggerProvider>(_logs);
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
        _site.Dispose();
        _logs.Dispose();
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

    [Fact]
    public async Task An_unsupported_deck_url_is_a_400_saying_which_sites_work()
    {
        var problem = await ProblemAsync(await ImportAsync(url: "https://example.com/decks/1"), HttpStatusCode.BadRequest);

        Assert.Equal(
            "Unsupported deck URL. Paste a Moxfield or Archidekt link, or use the Text tab to paste a deck list directly.",
            Detail(problem));
    }

    [Fact]
    public async Task A_deck_the_site_does_not_have_is_a_400_without_the_sites_own_words()
    {
        _site.Answer = () => new HttpResponseMessage(HttpStatusCode.NotFound) { ReasonPhrase = $"Missing on {Secret}", Content = new StringContent(new string('b', 2001)) };

        var problem = await ProblemAsync(await ImportAsync(url: "https://moxfield.com/decks/abc"), HttpStatusCode.BadRequest);

        Assert.Equal("Failed to fetch deck: Moxfield returned 404 for that deck URL.", Detail(problem));
        // The site's words go to the log, its body cut at 2,000 characters.
        Assert.Contains(Warnings(), m => m == $"Moxfield returned 404 Missing on {Secret} for deck abc: {new string('b', 2000)}...");
    }

    [Fact]
    public async Task An_archidekt_deck_the_site_does_not_have_is_a_400_in_the_same_words()
    {
        _site.Answer = () => new HttpResponseMessage(HttpStatusCode.NotFound) { ReasonPhrase = $"Missing on {Secret}", Content = new StringContent(new string('b', 2000)) };

        var problem = await ProblemAsync(await ImportAsync(url: "https://archidekt.com/decks/123"), HttpStatusCode.BadRequest);

        Assert.Equal("Failed to fetch deck: Archidekt returned 404 for that deck URL.", Detail(problem));
        Assert.Contains(Warnings(), m => m == $"Archidekt returned 404 Missing on {Secret} for deck 123: {new string('b', 2000)}");
    }

    [Theory]
    [InlineData("<html>maintenance on " + Secret + "</html>")]
    [InlineData("""{"name": 5}""")]
    [InlineData("""{"name": "x", "boards": {"mainboard": {"cards": {"a": {"quantity": 1, "card": {"name": 7}}}}}}""")]
    public async Task A_deck_site_body_that_cannot_be_read_is_a_fixed_502(string body)
    {
        _site.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        var problem = await ProblemAsync(await ImportAsync(url: "https://moxfield.com/decks/abc"), HttpStatusCode.BadGateway);

        Assert.Equal("The deck site could not be read. Please retry, or paste the list as text.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
        Assert.DoesNotContain("String", problem.GetRawText());
        AssertSiteFailureLogged("Moxfield");
    }

    [Fact]
    public async Task An_unreadable_archidekt_body_is_the_same_fixed_502()
    {
        _site.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deckFormat": "three"}""") };

        var problem = await ProblemAsync(await ImportAsync(url: "https://archidekt.com/decks/123"), HttpStatusCode.BadGateway);

        Assert.Equal("The deck site could not be read. Please retry, or paste the list as text.", Detail(problem));
        AssertSiteFailureLogged("Archidekt");
    }

    [Fact]
    public async Task A_deck_site_that_cannot_be_reached_is_a_fixed_502()
    {
        _site.Answer = () => throw new HttpRequestException($"No such host is known. ({Secret}:443)");

        var problem = await ProblemAsync(await ImportAsync(url: "https://moxfield.com/decks/abc"), HttpStatusCode.BadGateway);

        Assert.Equal("The deck site could not be read. Please retry, or paste the list as text.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
        Assert.Contains(_logs.Entries, e => e.Exception is HttpRequestException { Message: var m } && m.Contains(Secret));
    }

    private string[] Warnings() => [.. _logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)];

    /// <summary>The cause logged by the importer, and the site named on the exception the handler logs.</summary>
    private void AssertSiteFailureLogged(string site)
    {
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message == $"{site} could not be read for a deck import" && e.Exception is not null);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Exception is DeckSourceException { Message: var m } && m == $"{site} could not be read.");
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
    public async Task A_deck_site_that_times_out_is_a_504_that_does_not_name_the_AI()
    {
        _site.Answer = () => throw new TaskCanceledException($"The request to {Secret} timed out.");

        var problem = await ProblemAsync(await ImportAsync(url: "https://moxfield.com/decks/abc"), HttpStatusCode.GatewayTimeout);

        Assert.Equal("Request timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The server took too long. Try again in a moment.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
    }

    [Fact]
    public async Task A_model_call_that_times_out_is_a_504_naming_the_AI_provider()
    {
        _site.Answer = () => throw new TaskCanceledException($"The request to {Secret} timed out.");
        // The real Anthropic client, with its provider answering the way the deck site does above.
        Restart(services =>
        {
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton<IAnthropicClient, AnthropicClient>();
            services.AddHttpClient("AnthropicApi").ConfigurePrimaryHttpMessageHandler(() => _site);
        });

        var response = await SendAsync("POST", "/api/vision/identify-card", new { imageBase64 = TestImages.ScanFrame });
        var problem = await ProblemAsync(response, HttpStatusCode.GatewayTimeout);

        Assert.Equal("AI provider timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The AI provider did not respond in time. Please retry.", Detail(problem));
        Assert.DoesNotContain(Secret, problem.GetRawText());
    }

    // ---- Fakes for the boundaries this class does not own ----

    /// <summary>The deck sites, answering whatever the test set.</summary>
    private sealed class DeckSite : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer { get; set; } = () => throw new InvalidOperationException("The test did not set a deck-site answer.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Answer());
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
        public override Task<DeckDetailDto> CreateDeckAsync(string userId, CreateDeckRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException($"A second operation was started on this context instance before a previous operation completed ({Secret}).");
    }
}

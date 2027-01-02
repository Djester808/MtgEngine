using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.AiRequestLimitsEndpointTests;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The request caps added in #67, through the real pipeline: one past each cap is a 400
/// ValidationProblemDetails naming the field, and a request at exactly each cap gets past
/// validation to the service.
/// </summary>
/// <remarks>
/// "Got past validation" is told apart by a status only the service gives: a collection or
/// deck id that does not exist is a 404 from the service, and the AI and vision services are
/// replaced by <see cref="ReachedService"/>, whose 404 carries a fixed detail. The numbers in
/// the rows are literals on purpose: built from the constants, a tightened constant would
/// shrink the requests with it and the at-limit rows would still pass.
/// </remarks>
public sealed class RequestBoundsEndpointTests : IDisposable
{
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Any = "5f0c1d3e-0000-4000-8000-000000000001";
    private const string Cover = "https://cards.scryfall.io/art_crop/front/0/0/00037840-6089-42ec-8c5c-281f9f474504.jpg?1562";

    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private string? _token;

    public RequestBoundsEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddScoped(_ => ReachedService.Create<IAiBuildService>());
            services.AddScoped(_ => ReachedService.Create<IManaFineTuneService>());
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private static string Long(int length) => new('x', length);

    private sealed record TokenBody(string Token);

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        await _api.AddUserAsync("Bounds");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Bounds", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<HttpResponseMessage> SendAsync(string method, string path, string json)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await _http.SendAsync(request);
    }

    public static TheoryData<string, string, string, string> RequestsPastACap()
    {
        var data = new TheoryData<string, string, string, string>();
        void Add(string method, string path, object body, string field) => data.Add(method, path, JsonSerializer.Serialize(body), field);

        // Names: a blank name used to be refused by a check in each controller.
        Add("POST", "/api/collections", new { name = "   " }, "Name");
        Add("POST", "/api/decks", new { name = "   " }, "Name");

        // Cover URIs: absolute http(s), nothing that can close a CSS url(...).
        Add("PUT", $"/api/collections/{Any}", new { name = "c", coverUri = "javascript:alert(1)" }, "CoverUri");
        Add("PUT", $"/api/collections/{Any}", new { name = "c", coverUri = "https://e.test/a.jpg);background:red" }, "CoverUri");
        Add("PUT", $"/api/collections/{Any}", new { name = "c", coverUri = "/relative/a.jpg" }, "CoverUri");
        Add("POST", "/api/decks", new { name = "d", coverUri = "ftp://e.test/a.jpg" }, "CoverUri");
        Add("PUT", $"/api/decks/{Any}", new { coverUri = "https://e.test/a b.jpg" }, "CoverUri");
        Add("PUT", $"/api/decks/{Any}", new { coverUri = "https://e.test/a'.jpg" }, "CoverUri");
        Add("PUT", $"/api/decks/{Any}", new { tags = new[] { Long(201) } }, "Tags");

        // Card rows, on both the collection and the deck endpoints.
        foreach (var owner in new[] { "collections", "decks" })
        {
            var add = $"/api/{owner}/{Any}/cards";
            Add("POST", add, new { oracleId = RealId, notes = Long(4001) }, "Notes");
            Add("POST", add, new { oracleId = RealId, board = "commander" }, "Board");
            Add("POST", add, new { oracleId = RealId, board = "Side" }, "Board");
            Add("POST", add, new { oracleId = RealId, quantity = 0, quantityFoil = 0, quantityEtched = 0 }, "Quantity");
            Add("POST", add, new { oracleId = "   " }, "OracleId");
            var update = $"/api/{owner}/{Any}/cards/{Any}";
            Add("PUT", update, new { quantity = 1, quantityFoil = 0, notes = Long(4001) }, "Notes");
            // With quantityEtched left out the row's own etched count decides, in the service (#234).
            Add("PUT", update, new { quantity = 0, quantityFoil = 0, quantityEtched = 0 }, "Quantity");
        }

        Add("PUT", $"/api/collections/{Any}/cards/{Any}/metadata", new { language = "en", tags = new[] { Long(65) } }, "Tags");
        Add("POST", $"/api/collections/{Any}/query", new { colors = new[] { "" } }, "Colors");

        // The card scanner.
        Add("POST", "/api/vision/identify-card", new { imageBase64 = "   " }, "ImageBase64");
        Add("POST", "/api/vision/identify-card", new { imageBase64 = Long(1_414_489) }, "ImageBase64");

        // A build plan comes back from the client.
        var apply = $"/api/decks/{Any}/ai-build/apply";
        object Plan(object card) => new { commanderOracleId = RealId, cards = new[] { card } };
        Add("POST", apply, Plan(new { name = "Sol Ring", board = "sideboard" }), "Cards[0].Board");
        Add("POST", apply, Plan(new { name = "Sol Ring", oracleId = Long(65) }), "Cards[0].OracleId");
        Add("POST", apply, Plan(new { name = "Sol Ring", scryfallId = Long(65) }), "Cards[0].ScryfallId");
        Add("POST", apply, Plan(new { name = "Sol Ring", manaCost = Long(201) }), "Cards[0].ManaCost");
        Add("POST", apply, Plan(new { name = "Sol Ring", typeLine = Long(201) }), "Cards[0].TypeLine");
        Add("POST", apply, Plan(new { name = "Sol Ring", imageUriArtCrop = Long(2049) }), "Cards[0].ImageUriArtCrop");

        Add("POST", "/api/decks/mana-tune", new { format = "commander", deckCardNames = new[] { "Forest" }, activeColors = new[] { "GG" } }, "ActiveColors");
        Add("POST", $"/api/forum/{Any}/comments", new { content = "   " }, "Content");
        return data;
    }

    [Theory]
    [MemberData(nameof(RequestsPastACap))]
    public async Task One_past_a_cap_is_a_400_naming_the_field(string method, string path, string json, string field)
    {
        var response = await SendAsync(method, path, json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(
            problem.RootElement.TryGetProperty("errors", out var errors) && errors.TryGetProperty(field, out _),
            $"Expected a model-validation error for {field}; got {problem.RootElement}");
    }

    [Theory]
    [InlineData("collections")]
    [InlineData("decks")]
    public async Task Only_Scryfall_covers_can_be_created_and_updated(string resource)
    {
        const string normal = "https://cards.scryfall.io/normal/back/0/0/00037840-6089-42ec-8c5c-281f9f474504.jpg?1562";
        var path = $"/api/{resource}";
        static string Body(string coverUri) => JsonSerializer.Serialize(new { name = "Covered", coverUri });

        var created = await SendAsync("POST", path, Body(Cover));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var first = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "https://cards.scryfall.io/art/front/0/0/00037840-6089-42ec-8c5c-281f9f474504.webp?1562",
            first.GetProperty("coverUri").GetString());
        var item = $"{path}/{first.GetProperty("id").GetGuid()}";

        foreach (var invalid in new[] { "https://example.test/a.jpg", "http://cards.scryfall.io/a.jpg" })
        {
            foreach (var (method, target) in new[] { ("POST", path), ("PUT", item) })
            {
                var refused = await SendAsync(method, target, Body(invalid));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
                // A create is refused by validation; an update by the service, which knows the stored cover.
                Assert.Equal(
                    "CoverUri must be an HTTPS URL on the Scryfall image host.",
                    method == "POST"
                        ? problem.GetProperty("errors").GetProperty("CoverUri")[0].GetString()
                        : problem.GetProperty("detail").GetString());
            }
        }

        var updated = await SendAsync("PUT", item, Body(normal));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(
            "https://cards.scryfall.io/grid/back/0/0/00037840-6089-42ec-8c5c-281f9f474504.webp?1562",
            (await updated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("coverUri").GetString());
    }

    [Theory]
    [InlineData("collections")]
    [InlineData("decks")]
    public async Task A_stored_cover_from_before_the_host_rule_survives_a_rename_but_no_new_one_is_taken(string resource)
    {
        const string old = "https://old.example.test/a.jpg";
        var created = await SendAsync("POST", $"/api/{resource}", JsonSerializer.Serialize(new { name = "Covered" }));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await _api.WithDbAsync(db => db.Collections.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.CoverUri, old)));
        Task<HttpResponseMessage> Rename(string cover) =>
            SendAsync("PUT", $"/api/{resource}/{id}", JsonSerializer.Serialize(new { name = "Renamed", coverUri = cover }));
        Task<string?> Stored() => _api.WithDbAsync(db => db.Collections.Where(c => c.Id == id).Select(c => c.CoverUri).SingleAsync());

        var kept = await Rename(old);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal("Renamed", (await kept.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());

        var changed = await Rename("https://other.example.test/a.jpg");
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        Assert.Equal(
            "CoverUri must be an HTTPS URL on the Scryfall image host.",
            (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Equal(old, await Stored());
    }

    public static TheoryData<string, string, string> RequestsAtTheCap()
    {
        var data = new TheoryData<string, string, string>();
        void Add(string method, string path, object body) => data.Add(method, path, JsonSerializer.Serialize(body));

        Add("PUT", $"/api/collections/{Any}", new { name = "c", coverUri = Cover });
        Add("PUT", $"/api/collections/{Any}", new { name = "c", coverUri = (string?)null });
        Add("PUT", $"/api/decks/{Any}", new { coverUri = Cover, tags = new[] { Long(200) } });

        foreach (var owner in new[] { "collections", "decks" })
        {
            var add = $"/api/{owner}/{Any}/cards";
            Add("POST", add, new { oracleId = RealId, notes = Long(4000), board = "main", quantity = 1 });
            Add("POST", add, new { oracleId = RealId, board = "side", quantity = 0, quantityFoil = 1 });
            Add("POST", add, new { oracleId = RealId, board = "maybe", quantity = 0, quantityFoil = 0, quantityEtched = 1 });
            Add("PUT", $"/api/{owner}/{Any}/cards/{Any}", new { quantity = 0, quantityFoil = 1, notes = Long(4000), updateNotes = true });
        }

        Add("PUT", $"/api/collections/{Any}/cards/{Any}/metadata",
            new { language = "en", tags = Enumerable.Range(0, 20).Select(i => i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + Long(62)).ToArray() });
        Add("POST", $"/api/collections/{Any}/query", new { colors = new[] { "W", Long(32) } });
        return data;
    }

    [Theory]
    [MemberData(nameof(RequestsAtTheCap))]
    public async Task A_request_at_each_cap_reaches_the_service(string method, string path, string json)
    {
        var response = await SendAsync(method, path, json);

        // Validation let it through; the service then found no collection or deck with that id.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    public static TheoryData<string, string> AiRequestsAtTheCap()
    {
        var data = new TheoryData<string, string>();
        void Add(string path, object body) => data.Add(path, JsonSerializer.Serialize(body));

        // The scanner's own caps are on the decoded frame (CardScanImage), so a frame at them.
        Add("/api/vision/identify-card", new { imageBase64 = Convert.ToBase64String(TestImages.Png(1568, 1568)) });
        Add($"/api/decks/{Any}/ai-build/apply", new
        {
            commanderOracleId = RealId,
            cards = new[]
            {
                new { name = "Sol Ring", oracleId = RealId.PadRight(64), scryfallId = RealId.PadLeft(64), manaCost = Long(200), typeLine = Long(200), imageUriArtCrop = Long(2048), board = "main" },
                new { name = "Arcane Signet", oracleId = RealId, scryfallId = RealId, manaCost = "{2}", typeLine = "Artifact", imageUriArtCrop = Cover, board = "maybe" },
            },
        });
        Add("/api/decks/mana-tune", new { format = "commander", deckCardNames = new[] { "Forest" }, activeColors = new[] { "W", "U", "B", "R", "G", "C" } });
        return data;
    }

    [Theory]
    [MemberData(nameof(AiRequestsAtTheCap))]
    public async Task An_ai_request_at_each_cap_reaches_the_service(string path, string json)
    {
        var response = await SendAsync("POST", path, json);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(ReachedService.Detail, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "cards", """{"oracleId":"00037840-6089-42ec-8c5c-281f9f474504","quantity":0}""")]
    [InlineData("PUT", "cards/" + Any, """{"quantity":0,"quantityFoil":0,"quantityEtched":0}""")]
    public async Task A_card_row_with_no_copies_says_so(string method, string path, string json)
    {
        var response = await SendAsync(method, $"/api/collections/{Any}/{path}", json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Total quantity must be at least 1.", problem.RootElement.GetProperty("errors").GetProperty("Quantity")[0].GetString());
    }

    [Fact]
    public async Task A_row_lookup_takes_100_card_ids_and_refuses_101_or_a_non_id()
    {
        var created = await SendAsync("POST", "/api/collections", JsonSerializer.Serialize(new { name = "Rows" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();

        var atCap = await SendAsync("POST", $"/api/collections/{id}/rows", JsonSerializer.Serialize(Enumerable.Repeat(RealId, 100)));
        var pastCap = await SendAsync("POST", $"/api/collections/{id}/rows", JsonSerializer.Serialize(Enumerable.Repeat(RealId, 101)));
        var notAnId = await SendAsync("POST", $"/api/collections/{id}/rows", JsonSerializer.Serialize(new[] { "../x" }));

        Assert.Equal(HttpStatusCode.OK, atCap.StatusCode);
        Assert.Equal("[]", await atCap.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, pastCap.StatusCode);
        Assert.Contains("\"errors\"", await pastCap.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, notAnId.StatusCode);
        Assert.Contains("must be a card id", await notAnId.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scanner_frame_with_legacy_mediaType_reaches_the_model()
    {
        var json = JsonSerializer.Serialize(new { imageBase64 = TestImages.ScanFrame, mediaType = "image/jpeg" });
        var response = await SendAsync("POST", "/api/vision/identify-card", json);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ReachedService.Detail, problem.GetProperty("detail").GetString());
    }

    public static TheoryData<string, int, string> ScannerFramesRefused() => new()
    {
        // One pixel past the 1,568 px edge, either way round.
        { Convert.ToBase64String(TestImages.Jpeg(1569, 900)), 413, "The image must be 1568 pixels or smaller on its longest edge." },
        { Convert.ToBase64String(TestImages.Png(900, 1569)), 413, "The image must be 1568 pixels or smaller on its longest edge." },
        // Two bytes past 1 MB: still a body the endpoint reads, so the frame check finds it.
        { Convert.ToBase64String([.. TestImages.Png(800, 600), .. new byte[1_048_554]]), 413, "The image must be 1 MB or smaller." },
        { "not base64!", 400, "The image is not valid base64." },
        { Convert.ToBase64String("GIF89a"u8.ToArray()), 400, "The image is not a readable JPEG, PNG or WebP image." },
    };

    [Theory]
    [MemberData(nameof(ScannerFramesRefused))]
    public async Task A_scanner_frame_past_a_cap_or_unreadable_is_refused_with_a_safe_detail(string frame, int status, string detail)
    {
        var response = await SendAsync("POST", "/api/vision/identify-card", JsonSerializer.Serialize(new { imageBase64 = frame }));

        Assert.Equal(status, (int)response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(status == 413 ? "Request too large" : "Invalid request", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(detail, problem.RootElement.GetProperty("detail").GetString());
    }
}

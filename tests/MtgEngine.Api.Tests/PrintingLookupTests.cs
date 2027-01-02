using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.ImportCatalog;

namespace MtgEngine.Api.Tests;

// Both names are local. Only Sol Ring needs the live printing search.
public sealed class PrintingLookupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("printing-lookup-").FullName;
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly Site _site = new();
    private readonly LogCapture _log = new();
    private static readonly string Search = $"/cards/search?q=oracleid%3A{Oracle(1)}&unique=prints&order=released&dir=desc";
    private static readonly string Printings = $"/api/cards/{Oracle(1)}/printings";
    private static readonly string Rulings = $"/api/cards/{Oracle(2)}/rulings";
    private static readonly string RulingsPath = $"/cards/{Id(2)}/rulings";
    private string RulingsFile => Path.Combine(_dir, "cache", "rulings", $"{Id(2)}.json");
    private const string GoodRulings = """{"data":[{"source":"wotc","published_at":"2024-01-01","comment":"new"}]}""";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private const string Detail = "Printings didn't load. Try again.";

    public PrintingLookupTests()
    {
        _api = new ApiFactory(("BulkData:Directory", _dir), ("ScryfallCache:Directory", Path.Combine(_dir, "cache")));
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddHttpClient("ScryfallApi").ConfigurePrimaryHttpMessageHandler(() => _site);
            services.AddSingleton<ILoggerProvider>(_log);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    private static object Card(int n) => new
    {
        id = Id(n),
        oracle_id = Oracle(n),
        name = n == 1 ? "Sol Ring" : n == 2 ? "Mind Stone" : $"Bare Rock {n}",
        type_line = "Artifact",
        set = "tst",
        collector_number = "1",
        lang = "en",
        prices = new { usd = n == 1 ? "1.25" : "2.50" },
        finishes = new[] { "nonfoil", "foil" },
        image_uris = new { normal = "https://img.invalid/card.jpg" },
    };

    private sealed class Site : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public Func<CancellationToken, HttpResponseMessage> Answer { get; set; } = _ => new(HttpStatusCode.ServiceUnavailable);
        public string? RulingsBody { get; set; }
        public HttpStatusCode RulingsFailure { get; set; } = HttpStatusCode.ServiceUnavailable;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);
            return Task.FromResult(path == Search ? Answer(cancellationToken)
                : path == RulingsPath && RulingsBody is { } body ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : path == RulingsPath ? new HttpResponseMessage(RulingsFailure)
                : path == $"/cards/{Id(1)}" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Card(1)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private async Task LoadAsync(params int[] withoutPrintings)
    {
        var local = JsonSerializer.Serialize(Card(2));
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"),
            [JsonSerializer.Serialize(Card(1)), local, .. withoutPrintings.Select(n => JsonSerializer.Serialize(Card(n)))]);
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), local);
        await _host.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
    }

    private async Task SignInAsync()
    {
        await LoadAsync();
        await SignInWithoutCardsAsync();
    }

    private async Task SignInWithoutCardsAsync()
    {
        await _api.AddUserAsync("jace");
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = "jace", password = ApiFactory.Password });
        var body = await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    [Fact]
    public async Task A_confirmed_miss_is_an_empty_success()
    {
        await SignInAsync();
        _site.Answer = _ => new(HttpStatusCode.NotFound);
        using var response = await _http.GetAsync(Printings);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await response.Content.ReadFromJsonAsync<PrintingDto[]>())!);
        Assert.Equal([Search], _site.Requests);
    }

    [Theory]
    [InlineData("500")]
    [InlineData("429")]
    [InlineData("timeout")]
    [InlineData("offline")]
    [InlineData("bad JSON")]
    [InlineData("array")]
    [InlineData("null data")]
    [InlineData("no data")]
    public async Task Failed_search_returns_a_safe_problem_and_the_same_request_can_recover(string failure)
    {
        await SignInAsync();
        const string secret = "private failure at https://api.scryfall.com/";
        _site.Answer = _ => failure switch
        {
            "500" => new(HttpStatusCode.InternalServerError) { Content = new StringContent(secret) },
            "429" => new(HttpStatusCode.TooManyRequests) { Content = new StringContent(secret) },
            "timeout" => throw new TaskCanceledException(secret),
            "offline" => throw new HttpRequestException(secret),
            "bad JSON" => new(HttpStatusCode.OK) { Content = new StringContent("{") },
            "array" => new(HttpStatusCode.OK) { Content = new StringContent("[]") },
            "null data" => new(HttpStatusCode.OK) { Content = new StringContent("""{"data":null}""") },
            "no data" => new(HttpStatusCode.OK) { Content = new StringContent("""{"object":"list"}""") },
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };

        using var failed = await _http.GetAsync(Printings);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal("application/problem+json", failed.Content.Headers.ContentType?.MediaType);
        var problem = await failed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(502, problem.GetProperty("status").GetInt32());
        Assert.Equal("Printings unavailable", problem.GetProperty("title").GetString());
        Assert.Equal(Detail, problem.GetProperty("detail").GetString());
        Assert.DoesNotContain("scryfall", problem.GetRawText(), StringComparison.OrdinalIgnoreCase);

        _site.Answer = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { Card(1) } }) };
        var recovered = await _http.GetFromJsonAsync<PrintingDto[]>(Printings);
        Assert.Equal(Id(1), Assert.Single(recovered!).ScryfallId);
        Assert.Equal([Search, Search], _site.Requests);
    }

    [Fact]
    public async Task Caller_cancellation_during_HTTP_remains_cancellation()
    {
        await LoadAsync();
        using var cancel = new CancellationTokenSource();
        var reachedHttp = false;
        _site.Answer = token =>
        {
            cancel.Cancel();
            reachedHttp = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return new(HttpStatusCode.OK);
        };
        var cards = _host.Services.GetRequiredService<ICardLookup>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cards.TryGetPrintingsAsync(Oracle(1), cancel.Token));
        Assert.True(reachedHttp);
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task Rulings_of_an_indexed_card_cannot_claim_an_empty_list_when_they_did_not_load()
    {
        await SignInAsync();
        using var response = await _http.GetAsync(Rulings);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Rulings didn't load. Try again.", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("""{"object":"list"}""")]
    [InlineData("[]")]
    [InlineData("""{"data":null}""")]
    public async Task An_answer_without_a_rulings_list_gives_502_and_the_next_call_recovers(string body) =>
        await AssertRefusedThenRecovers(body);

    // One odd entry beside a good one refuses the whole answer: a shortened list must not be kept.
    [Theory]
    [InlineData("""{"data":[{"comment":"good"},null]}""")]
    [InlineData("""{"data":[{"comment":"good"},{"source":1}]}""")]
    [InlineData("""{"data":[{"comment":"good"},{"published_at":false}]}""")]
    [InlineData("""{"data":[{"comment":"good"},{"comment":{}}]}""")]
    public async Task One_odd_entry_refuses_the_whole_rulings_answer(string body) =>
        await AssertRefusedThenRecovers(body);

    private async Task AssertRefusedThenRecovers(string body)
    {
        await SignInAsync();
        _site.RulingsBody = body;
        using var failed = await _http.GetAsync(Rulings);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var problem = await failed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rulings didn't load. Try again.", problem.GetProperty("detail").GetString());
        Assert.False(File.Exists(RulingsFile));
        Assert.Equal([RulingsPath], _site.Requests);
        AssertOneShapeWarning();

        _site.RulingsBody = GoodRulings;
        var recovered = await _http.GetFromJsonAsync<RulingDto[]>(Rulings);
        Assert.Equal(new RulingDto("wotc", "2024-01-01", "new"), Assert.Single(recovered!));
        Assert.Equal([RulingsPath, RulingsPath], _site.Requests);
        Assert.Equal(GoodRulings, await File.ReadAllTextAsync(RulingsFile));
    }

    // Names the path and which side was refused; the body's text stays out of the log.
    private void AssertOneShapeWarning()
    {
        var warning = Assert.Single(_log.Entries, e => e.Message.Contains("wrong shape", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal($"Scryfall {RulingsPath[1..]}: wrong shape (answer refused: True, stored copy refused: False)", warning.Message);
    }

    [Fact]
    public async Task Null_ruling_fields_are_read_as_empty_and_a_ruling_without_a_comment_is_left_out()
    {
        await SignInAsync();
        _site.RulingsBody = """{"data":[{"source":null,"published_at":null,"comment":"x"},{"comment":null}]}""";

        Assert.Equal(new RulingDto("", "", "x"), Assert.Single((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!));
    }

    [Fact]
    public async Task A_malformed_disk_copy_and_a_missing_answer_give_an_empty_list()
    {
        await SignInAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(RulingsFile)!);
        await File.WriteAllTextAsync(RulingsFile, """{"object":"list"}""");
        _site.RulingsFailure = HttpStatusCode.NotFound;

        Assert.Empty((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!);
        Assert.Equal([RulingsPath], _site.Requests);
        var warning = Assert.Single(_log.Entries, e => e.Message.Contains("wrong shape", StringComparison.Ordinal));
        Assert.EndsWith("(answer refused: False, stored copy refused: True)", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Malformed_refresh_serves_the_old_rulings_without_rewriting_or_renewing_them()
    {
        await SignInAsync();
        const string old = """{"data":[{"comment":"old"}]}""";
        Directory.CreateDirectory(Path.GetDirectoryName(RulingsFile)!);
        await File.WriteAllTextAsync(RulingsFile, old);
        File.SetLastWriteTimeUtc(RulingsFile, DateTime.UtcNow.AddDays(-2));
        var written = File.GetLastWriteTimeUtc(RulingsFile);

        _site.RulingsBody = """{"object":"list"}""";
        Assert.Equal("old", Assert.Single((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!).Comment);
        Assert.Equal([RulingsPath], _site.Requests);
        Assert.Equal(old, await File.ReadAllTextAsync(RulingsFile));
        Assert.Equal(written, File.GetLastWriteTimeUtc(RulingsFile));

        _site.RulingsBody = GoodRulings;
        Assert.Equal("new", Assert.Single((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!).Comment);
        Assert.Equal([RulingsPath, RulingsPath], _site.Requests);
    }

    [Fact]
    public async Task A_malformed_disk_copy_is_replaced_even_while_fresh()
    {
        await SignInAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(RulingsFile)!);
        await File.WriteAllTextAsync(RulingsFile, """{"object":"list"}""");
        _site.RulingsBody = GoodRulings;

        Assert.Equal("new", Assert.Single((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!).Comment);
        Assert.Equal([RulingsPath], _site.Requests);
        Assert.Equal(GoodRulings, await File.ReadAllTextAsync(RulingsFile));
    }

    [Fact]
    public async Task A_fresh_empty_rulings_list_needs_no_refresh()
    {
        await SignInAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(RulingsFile)!);
        await File.WriteAllTextAsync(RulingsFile, """{"data":[]}""");

        Assert.Empty((await _http.GetFromJsonAsync<RulingDto[]>(Rulings))!);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task Malformed_expired_rulings_cannot_mask_an_outage()
    {
        await SignInAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(RulingsFile)!);
        await File.WriteAllTextAsync(RulingsFile, """{"object":"list"}""");
        File.SetLastWriteTimeUtc(RulingsFile, DateTime.UtcNow.AddDays(-2));

        using var failed = await _http.GetAsync(Rulings);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal("Rulings didn't load. Try again.", (await failed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Equal([RulingsPath], _site.Requests);
    }

    [Fact]
    public async Task Rulings_cannot_claim_an_empty_list_when_the_printing_search_failed()
    {
        await SignInAsync();
        using var response = await _http.GetAsync($"/api/cards/{Oracle(1)}/rulings");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rulings unavailable", problem.GetProperty("title").GetString());
        Assert.Equal("Rulings didn't load. Try again.", problem.GetProperty("detail").GetString());
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task A_printing_without_an_id_is_skipped_and_the_others_are_listed()
    {
        await SignInAsync();
        _site.Answer = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new object[] { new { }, Card(1) } }) };
        var printings = await _http.GetFromJsonAsync<PrintingDto[]>(Printings);
        Assert.Equal(Id(1), Assert.Single(printings!).ScryfallId);
    }

    [Fact]
    public async Task Deck_adds_lines_without_a_printing_and_skips_a_finish_it_cannot_check()
    {
        await SignInAsync();
        const string named = "1 Sol Ring (TST) 1";
        const string etched = "1 Sol Ring *E*";
        const string namedEtched = "1 Sol Ring (TST) 1 *E*";
        using var response = await _http.PostAsJsonAsync("/api/decks/import", new { text = $"{named}\n2 Mind Stone\n3 Sol Ring\n{etched}\n{namedEtched}" });
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        // Etched is not on the catalogue's printing, but another may have it: not the plain finish refusal.
        Assert.Equal(
            [new DeckImportIssue(1, named, "printingUnavailable"), new DeckImportIssue(4, etched, "finishUnchecked"),
                new DeckImportIssue(5, namedEtched, "finishUnchecked")],
            result.Issues);
        Assert.Equal([etched, namedEtched], result.UnresolvedCards);
        Assert.Equal((3, 5), (result.CardsResolved, result.CardsTotal));
        Assert.Equal(
            [(Oracle(1), (string?)null, 4), (Oracle(2), Id(2), 2)],
            result.Deck.Cards.Select(c => (c.OracleId, c.ScryfallId, c.Quantity)).Order());
        Assert.Equal([Search], _site.Requests);

        _site.Answer = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { Card(1) } }) };
        using var retry = await _http.PostAsJsonAsync("/api/decks/import", new { text = named });
        var recovered = (await retry.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Empty(recovered.Issues);
        Assert.Equal(Id(1), Assert.Single(recovered.Deck.Cards).ScryfallId);
        Assert.Equal([Search, Search], _site.Requests);
    }

    // A Scryfall id the catalogue lacks and an MTGO id both name one printing.
    [Theory]
    [InlineData("cards.csv", "quantity,name,board,scryfallId\n1,Sol Ring,main,99999999-9999-4999-8999-999999999999")]
    [InlineData("cards.dek", "<Deck><Cards CatID=\"7\" Quantity=\"1\" Name=\"Sol Ring\"/></Deck>")]
    public async Task Deck_keeps_a_line_that_names_a_printing_by_id(string file, string text)
    {
        await SignInAsync();
        using var form = new MultipartFormDataContent { { new StringContent(text), "file", file } };
        using var response = await _http.PostAsync("/api/decks/import/file", form);
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Equal("printingUnavailable", Assert.Single(result.Issues).Reason);
        var card = Assert.Single(result.Deck.Cards);
        Assert.Equal((Oracle(1), null), (card.OracleId, card.ScryfallId));
    }

    [Fact]
    public async Task Deck_keeps_the_commander_and_both_lines_while_the_search_is_down()
    {
        await SignInAsync();
        using var response = await _http.PostAsJsonAsync("/api/decks/import", new { text = "Commander\n1 Sol Ring (TST) 1\nDeck\n1 Mind Stone" });
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Equal(Oracle(1), result.Deck.CommanderOracleId);
        Assert.Equal((2, 2), (result.CardsResolved, result.CardsTotal));
        Assert.Equal([Oracle(1), Oracle(2)], result.Deck.Cards.Select(c => c.OracleId).Order());
        Assert.Empty(result.UnresolvedCards);
    }

    [Fact]
    public async Task Deck_keeps_the_unpinned_partner_as_second_commander_during_an_outage()
    {
        await SignInAsync();
        const string partner = "1 Sol Ring (TST) 1";
        using var response = await _http.PostAsJsonAsync("/api/decks/import", new { text = $"Commander\n1 Mind Stone\n{partner}" });
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Equal((Oracle(2), Oracle(1)), (result.Deck.CommanderOracleId, result.Deck.SecondaryCommanderOracleId));
        Assert.Equal((2, 2), (result.CardsResolved, result.CardsTotal));
        Assert.Empty(result.UnresolvedCards);
        Assert.Equal(new DeckImportIssue(3, partner, "printingUnavailable"), Assert.Single(result.Issues));
        var card = Assert.Single(result.Deck.Cards, c => c.OracleId == Oracle(1));
        Assert.Equal(("main", null, 1), (card.Board, card.ScryfallId, card.Quantity));
        Assert.Equal([Search], _site.Requests);
    }

    [Theory]
    [InlineData("SB: 2 Sol Ring (TST) 1", "side", 2, 0)]
    [InlineData("3 Sol Ring (TST) 1 *F*", "main", 0, 3)]
    public async Task Deck_keeps_the_board_and_finish_of_an_unpinned_line_during_an_outage(
        string line, string board, int regular, int foil)
    {
        await SignInAsync();
        using var response = await _http.PostAsJsonAsync("/api/decks/import", new { text = line });
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Equal((1, 1), (result.CardsResolved, result.CardsTotal));
        Assert.Empty(result.UnresolvedCards);
        Assert.Equal(new DeckImportIssue(1, line, "printingUnavailable"), Assert.Single(result.Issues));
        var card = Assert.Single(result.Deck.Cards);
        Assert.Equal((Oracle(1), null, board), (card.OracleId, card.ScryfallId, card.Board));
        Assert.Equal((regular, foil, 0), (card.Quantity, card.QuantityFoil, card.QuantityEtched));
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task Deck_refuses_a_finish_a_known_printing_lacks_without_a_search()
    {
        await SignInAsync();
        using var form = new MultipartFormDataContent { { new StringContent($"quantity,name,board,finish,scryfallId\n1,Mind Stone,main,etched,{Id(2)}"), "file", "cards.csv" } };
        using var response = await _http.PostAsync("/api/decks/import/file", form);
        var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ImportDeckResult>(Web))!;
        Assert.Equal("finish", Assert.Single(result.Issues).Reason);
        Assert.Empty(_site.Requests);
    }

    private async Task<string> PreviewPathAsync(string kind = "collection")
    {
        await SignInAsync();
        using var created = await _http.PostAsJsonAsync("/api/collections", new { name = "Binder", kind });
        var binder = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return $"/api/collections/{binder.GetProperty("id").GetGuid()}/import/preview";
    }

    private async Task<CollectionImportPreviewDto> PreviewAsync(string path, string text)
    {
        using var form = new MultipartFormDataContent { { new StringContent(text), "file", "cards.txt" } };
        using var response = await _http.PostAsync(path, form);
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.GetProperty("rows").EnumerateArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.True(row.TryGetProperty("reasonCode", out _)));
        return body.Deserialize<CollectionImportPreviewDto>(Web)!;
    }

    [Fact]
    public async Task Collection_preview_explains_the_outage_and_matches_the_next_line()
    {
        var preview = await PreviewAsync(await PreviewPathAsync(), "1 Sol Ring (TST) 1 *F*\n2 Mind Stone");
        Assert.Equal(["unmatched", "matched"], preview.Rows.Select(r => r.Status));
        var failed = preview.Rows[0];
        Assert.Equal("printingUnavailable", failed.ReasonCode);
        Assert.Null(preview.Rows[1].ReasonCode);
        Assert.Equal((Detail, Oracle(1), "foil"), (failed.Reason, failed.OracleId, failed.Finish));
        Assert.Null(failed.Match);
        Assert.Empty(failed.Candidates);
        Assert.Equal(Id(2), preview.Rows[1].Match!.ScryfallId);
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task Repeated_rows_share_one_failed_search_and_a_new_preview_can_recover()
    {
        var path = await PreviewPathAsync();
        const string text = "1 Sol Ring\n2 Mind Stone\n3 Sol Ring (TST) 1 *F*";
        var failed = await PreviewAsync(path, text);
        Assert.Equal(["unmatched", "matched", "unmatched"], failed.Rows.Select(r => r.Status));
        Assert.Equal("printingUnavailable", failed.Rows[0].ReasonCode);
        Assert.Equal(Detail + " Finish not given; counted as regular.", failed.Rows[0].Reason);
        Assert.Equal("printingUnavailable", failed.Rows[2].ReasonCode);
        Assert.Equal([Search], _site.Requests);

        _site.Answer = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { Card(1) } }) };
        var retried = (await PreviewAsync(path, text)).Rows[2];
        Assert.Equal((3, "matched", Id(1), "foil", 3), (retried.Line, retried.Status, retried.Match!.ScryfallId, retried.Finish, retried.Quantity));
        Assert.Null(retried.ReasonCode);
        Assert.Equal([Search, Search], _site.Requests);
    }

    [Fact]
    public async Task Collection_preview_makes_one_call_for_three_cards_without_printings_in_an_outage()
    {
        var path = await PreviewPathAsync();
        await LoadAsync(3, 4);
        var preview = await PreviewAsync(path, "1 Sol Ring\n1 Bare Rock 3\n1 Bare Rock 4");
        Assert.All(preview.Rows, row => Assert.Equal(("unmatched", "printingUnavailable"), (row.Status, row.ReasonCode)));
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task Both_imports_wait_for_the_catalogue_but_refuse_a_bad_list_first()
    {
        await _host.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync(); // no files, so no cards
        await SignInWithoutCardsAsync();
        using var created = await _http.PostAsJsonAsync("/api/collections", new { name = "Binder", kind = "collection" });
        var binder = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        async Task<(HttpStatusCode, string?)> SendAsync(string path, HttpContent content)
        {
            using var response = await _http.PostAsync(path, content);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (response.StatusCode, body.TryGetProperty("detail", out var detail) ? detail.GetString() : null);
        }
        Task<(HttpStatusCode, string?)> DeckAsync(string text) => SendAsync("/api/decks/import", JsonContent.Create(new { text }));
        Task<(HttpStatusCode, string?)> BinderAsync(Guid id, string text) => SendAsync(
            $"/api/collections/{id}/import/preview", new MultipartFormDataContent { { new StringContent(text), "file", "cards.txt" } });

        var loading = (HttpStatusCode.ServiceUnavailable, "Card data is still loading. Try again in a minute.");
        Assert.Equal(loading, await DeckAsync("1 Sol Ring"));
        Assert.Equal(loading, await BinderAsync(binder, "1 Sol Ring"));
        Assert.Equal((HttpStatusCode.BadRequest, "A deck import is limited to 1,000 cards."),
            await DeckAsync(string.Join('\n', Enumerable.Repeat("99 Sol Ring", 11))));
        Assert.Equal((HttpStatusCode.BadRequest, "A file can have at most 5,000 card rows. Split it and import each part."),
            await BinderAsync(binder, string.Join('\n', Enumerable.Repeat("1 Sol Ring", 5_001))));
        Assert.Equal(HttpStatusCode.NotFound, (await BinderAsync(Guid.NewGuid(), "1 Sol Ring")).Item1);
        Assert.Equal(0, await _api.WithDbAsync(db => db.Collections.CountAsync(c => c.IsDeck)));
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task A_confirmed_empty_printing_list_is_not_a_lookup_failure()
    {
        _site.Answer = _ => new(HttpStatusCode.NotFound);
        var preview = await PreviewAsync(await PreviewPathAsync(), "1 Sol Ring *F*\n2 Sol Ring *F*");
        Assert.Equal(2, preview.Ambiguous);
        Assert.All(preview.Rows, row =>
        {
            Assert.Equal(("ambiguous", "Choose which printing."), (row.Status, row.Reason));
            Assert.Null(row.ReasonCode);
            Assert.Empty(row.Candidates);
        });
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task A_wishlist_location_error_replaces_the_lookup_reason_and_code_together()
    {
        var preview = await PreviewAsync(await PreviewPathAsync("wishlist"), "1 Sol Ring | location=Box");
        var row = Assert.Single(preview.Rows);
        Assert.Equal(("invalid", "A wishlist holds cards you want, so they have no storage location."), (row.Status, row.Reason));
        Assert.Null(row.ReasonCode);
        Assert.Equal([Search], _site.Requests);
    }

    [Fact]
    public async Task Price_pass_records_the_other_card_and_fills_the_gap_after_recovery()
    {
        await LoadAsync();
        await _api.WithDbAsync(async db =>
        {
            var binder = new Collection("owner", "Binder");
            db.Collections.Add(binder);
            db.CollectionCards.Add(new CollectionCard(binder.Id, Oracle(1), null));
            db.CollectionCards.Add(new CollectionCard(binder.Id, Oracle(2), null));
            return await db.SaveChangesAsync();
        });
        using var worker = ActivatorUtilities.CreateInstance<PriceSnapshotWorker>(_host.Services);
        Assert.Equal(1, await worker.SnapshotAsync(CancellationToken.None));
        var row = await _api.WithDbAsync(db => db.CardPriceSnapshots.SingleAsync());
        Assert.Equal(Id(2), row.ScryfallId);
        Assert.Equal(2.50m, row.Usd);
        Assert.Equal([Search], _site.Requests);

        _site.Answer = _ => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { Card(1) } }) };
        Assert.Equal(1, await worker.SnapshotAsync(CancellationToken.None));
        var recovered = await _api.WithDbAsync(db => db.CardPriceSnapshots.SingleAsync(s => s.ScryfallId == Id(1)));
        Assert.Equal(1.25m, recovered.Usd);
        Assert.Equal([Search, Search, $"/cards/{Id(1)}"], _site.Requests);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        _site.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}

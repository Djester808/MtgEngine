using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Deck import is bounded (#28): a cap on lines and copies, a budget of live Scryfall
/// lookups per import and across all imports, and cancellation that reaches the loop.
/// </summary>
/// <remarks>
/// The importer runs for real over a one-card bulk catalogue (Sol Ring), the real live-API
/// fallback and a real collection service on in-memory SQLite. Only the network is fake: a
/// handler that counts the calls and answers 404, so no test reaches Scryfall.
/// </remarks>
public sealed class DeckImportBoundsTests : IDisposable
{
    private const string UserId = "user-1";
    private const string OracleId = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string PrintingId = "a471b306-4941-4e46-a0cb-d92895c16f8a";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-import-bounds", Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly MtgEngineDbContext _db;

    public DeckImportBoundsTests()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    private sealed class Network : HttpMessageHandler
    {
        public int Calls;

        /// <summary>
        /// Runs while the client reads a 404 body, after every check the call itself makes, so
        /// a cancellation raised here is first seen by whatever the importer does next.
        /// </summary>
        public Action? WhileReadingBody { get; init; }

        /// <summary>An answer in place of the 404, or a thrown failure.</summary>
        public Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>? Answer { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Answer is { } answer)
                return Task.FromResult(answer(request, ct));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new BodyCallback(WhileReadingBody) });
        }
    }

    private sealed class BodyCallback(Action? callback) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            callback?.Invoke();
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://scryfall.invalid/") };
    }

    private async Task<DeckImportService> ImporterAsync(Network network, int perImport = 10, int perMinute = 60, int bare = 0)
    {
        Directory.CreateDirectory(_dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var factory = new Factory(network);
        var catalog = new BulkDataService(
            new ScryfallService(factory, NullLogger<ScryfallService>.Instance, config), factory,
            NullLogger<BulkDataService>.Instance, config);
        // A bare rock is a card the catalogue holds without printings.
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"),
            Enumerable.Range(1, bare)
                .Select(i => $$"""{"oracle_id":"{{ImportCatalog.Oracle(i)}}","name":"Bare Rock {{i}}","type_line":"Artifact"}""")
                .Prepend($$"""{"oracle_id":"{{OracleId}}","name":"Sol Ring","type_line":"Artifact","cmc":1,"mana_cost":"{1}"}"""));
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"),
            $$$"""{"id":"{{{PrintingId}}}","oracle_id":"{{{OracleId}}}","name":"Sol Ring","type_line":"Artifact","set":"lea","collector_number":"270","finishes":["nonfoil","foil"],"lang":"en","image_uris":{"normal":"https://img.invalid/n.jpg"}}""");
        await catalog.RebuildIndexesAsync();

        var budget = new DeckImportLookupBudget(Options.Create(new DeckImportOptions
        {
            LiveLookupsPerImport = perImport,
            LiveLookupsPerMinute = perMinute,
        }));
        return new DeckImportService(catalog, new CollectionService(_db, catalog, new CardHistoryService(_db)), _db, budget);
    }

    [Fact]
    public async Task Import_records_one_deck_action_across_repeated_adds()
    {
        var importer = await ImporterAsync(new Network(), perImport: 0);
        var result = await importer.ImportAsync(UserId, Paste(["1 Sol Ring", "2 Sol Ring"]), default);
        Assert.Equal(3, result.Deck.Cards.Sum(c => c.Quantity));
        Assert.Equal("Import", await _db.Database.SqlQueryRaw<string>("SELECT Kind AS Value FROM DeckHistory").SingleAsync());
    }

    private static ImportDeckRequest Paste(IEnumerable<string> lines) => new("Imported", string.Join('\n', lines));

    private static IEnumerable<string> Junk(int count, string prefix = "Not A Card") =>
        Enumerable.Range(1, count).Select(i => $"1 {prefix} {i}");

    [Theory]
    [InlineData("1 Sol Ring", 1, "*CMDR*")]
    [InlineData("2x Sol Ring (LEA) 270 *F*", 2, "[Commander]")]
    [InlineData("3 Sol Ring [LEA] 270", 3, "*cmdr* [Commander]")]
    public async Task A_line_without_a_card_is_reported_alongside_the_imported_card(string line, int quantity, string unreadable)
    {
        var importer = await ImporterAsync(new Network(), perImport: 0);

        var result = await importer.ImportAsync(UserId, Paste(["Deck", unreadable, line]), CancellationToken.None);

        Assert.Equal((1, 2), (result.CardsResolved, result.CardsTotal));
        Assert.Equal(unreadable, Assert.Single(result.UnresolvedCards));
        var card = Assert.Single(result.Deck.Cards);
        Assert.Equal((OracleId, quantity), (card.OracleId, card.Quantity + card.QuantityFoil));
    }

    [Fact]
    public async Task An_unnamed_Arena_import_takes_its_name_from_About_and_reads_a_foil_printing_line()
    {
        var importer = await ImporterAsync(new Network(), perImport: 0);

        var result = await importer.ImportAsync(UserId,
            new ImportDeckRequest("", "About\nName Mono Artifacts\n\nDeck\n1 Sol Ring (LEA) 270 *F*\n"), CancellationToken.None);

        Assert.Equal("Mono Artifacts", result.Deck.Name);
        var card = Assert.Single(result.Deck.Cards);
        Assert.Equal((PrintingId, 0, 1), (card.ScryfallId, card.Quantity, card.QuantityFoil));
        Assert.Empty(result.Issues);
        Assert.Equal((1, 1), (result.CardsResolved, result.CardsTotal));
        Assert.Empty(result.UnresolvedCards);
    }

    [Fact]
    public async Task A_named_request_keeps_its_own_name_over_the_About_name()
    {
        var importer = await ImporterAsync(new Network(), perImport: 0);

        var result = await importer.ImportAsync(UserId,
            new ImportDeckRequest("Mine", "About\nName Theirs\n\nDeck\n1 Sol Ring\n"), CancellationToken.None);

        Assert.Equal("Mine", result.Deck.Name);
    }

    [Fact]
    public async Task An_unnamed_list_with_no_About_section_is_called_Imported_Deck()
    {
        var importer = await ImporterAsync(new Network(), perImport: 0);

        var result = await importer.ImportAsync(UserId, new ImportDeckRequest(" ", "1 Sol Ring\n"), CancellationToken.None);

        Assert.Equal("Imported Deck", result.Deck.Name);
    }

    [Fact]
    public async Task Three_hundred_unknown_names_make_only_the_configured_live_calls()
    {
        var network = new Network();
        var importer = await ImporterAsync(network, perImport: 3);

        var result = await importer.ImportAsync(UserId, Paste([.. Junk(300), "1 Sol Ring"]), CancellationToken.None);

        Assert.Equal(3, network.Calls);
        Assert.Equal((1, 301, 300), (result.CardsResolved, result.CardsTotal, result.UnresolvedCards.Count));
        Assert.Equal(OracleId, Assert.Single(result.Deck.Cards).OracleId);
    }

    [Fact]
    public async Task Imports_share_one_allowance_of_live_calls()
    {
        var network = new Network();
        var importer = await ImporterAsync(network, perImport: 3, perMinute: 4);

        await importer.ImportAsync(UserId, Paste(Junk(5, "First")), CancellationToken.None);
        Assert.Equal(3, network.Calls);

        var second = await importer.ImportAsync(UserId, Paste(Junk(5, "Second")), CancellationToken.None);
        Assert.Equal(4, network.Calls);
        Assert.Equal(5, second.UnresolvedCards.Count);
    }

    [Fact]
    public async Task A_zero_budget_resolves_against_the_catalogue_only()
    {
        var network = new Network();
        var importer = await ImporterAsync(network, perImport: 0);

        var result = await importer.ImportAsync(UserId, Paste(["1 Not A Card", "1 Sol Ring"]), CancellationToken.None);

        Assert.Equal(0, network.Calls);
        Assert.Equal(["1x Not A Card"], result.UnresolvedCards);
        Assert.Equal(1, result.CardsResolved);
    }

    // ---- A live search outage (#1233) ---------------------------------------------

    private static HttpResponseMessage Down(HttpRequestMessage request, CancellationToken ct) => new(HttpStatusCode.ServiceUnavailable);

    private static HttpResponseMessage Found(HttpRequestMessage request, CancellationToken ct) =>
        request.RequestUri!.AbsolutePath == "/cards/named"
            ? new(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"{{ImportCatalog.Id(9)}}","oracle_id":"{{ImportCatalog.Oracle(9)}}","name":"Brand New","type_line":"Artifact"}"""),
            }
            : new(HttpStatusCode.NotFound);

    private static IEnumerable<string> Reasons(ImportDeckResult result) => result.Issues.Select(i => i.Reason);

    [Theory]
    [InlineData("503")]
    [InlineData("time-out")]
    [InlineData("offline")]
    [InlineData("429")]
    [InlineData("unreadable 200")]
    public async Task A_name_that_could_not_be_checked_is_not_called_unknown(string failure)
    {
        var network = new Network
        {
            Answer = (_, _) => failure switch
            {
                "time-out" => throw new TaskCanceledException(),
                "offline" => throw new HttpRequestException(),
                "429" => new(HttpStatusCode.TooManyRequests),
                "unreadable 200" => new(HttpStatusCode.OK) { Content = new StringContent("{") },
                _ => new(HttpStatusCode.ServiceUnavailable),
            },
        };
        var importer = await ImporterAsync(network);

        var result = await importer.ImportAsync(UserId, Paste(["1 Brand New"]), CancellationToken.None);

        Assert.Equal([new DeckImportIssue(1, "1 Brand New", "nameUnchecked")], result.Issues);
        Assert.Equal(["1x Brand New"], result.UnresolvedCards);
        Assert.Empty(result.Deck.Cards);
    }

    [Fact]
    public async Task A_confirmed_miss_stays_unmatched_and_the_next_name_is_still_looked_up()
    {
        var network = new Network();
        var importer = await ImporterAsync(network);

        var result = await importer.ImportAsync(UserId, Paste(Junk(2)), CancellationToken.None);

        Assert.Equal(["unmatched", "unmatched"], Reasons(result));
        Assert.Equal(2, network.Calls);

        // The remembered miss is a miss too, not a failure.
        var again = await importer.ImportAsync(UserId, Paste(Junk(2)), CancellationToken.None);
        Assert.Equal(["unmatched", "unmatched"], Reasons(again));
        Assert.Equal(2, network.Calls);
    }

    [Fact]
    public async Task One_failed_name_ends_the_live_calls_and_every_later_name_counts_as_unchecked()
    {
        var network = new Network { Answer = Down };
        var importer = await ImporterAsync(network);

        // No lookup could find a name without a letter or digit, so that one is a miss.
        var result = await importer.ImportAsync(UserId, Paste([.. Junk(1), "1 !!!", .. Junk(10, "Other")]), CancellationToken.None);

        Assert.Equal(1, network.Calls);
        Assert.Equal(
            ["nameUnchecked", "unmatched", .. Enumerable.Repeat("nameUnchecked", 10)],
            Reasons(result));
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(10, 1)]
    public async Task A_name_past_either_allowance_is_unchecked_and_does_not_end_the_printing_searches(int perImport, int perMinute)
    {
        var network = new Network();
        var importer = await ImporterAsync(network, perImport, perMinute, bare: 1);

        var result = await importer.ImportAsync(UserId, Paste([.. Junk(2), "1 Bare Rock 1"]), CancellationToken.None);

        Assert.Equal(["unmatched", "nameUnchecked"], Reasons(result));
        Assert.Equal(2, network.Calls); // the first name and the rock's printings
    }

    /// <summary>A new process over the files of an import that looked these names up two days ago, now in an outage.</summary>
    private async Task<(DeckImportService Importer, Network Network)> WithOldCopiesAsync(params string[] names)
    {
        await (await ImporterAsync(new Network { Answer = Found }))
            .ImportAsync(UserId, Paste(names.Select(n => $"1 {n}")), CancellationToken.None);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_dir, "cache"), "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var network = new Network { Answer = Down };
        return (await ImporterAsync(network), network);
    }

    [Theory]
    [InlineData("1 Not A Card", "1 Brand New")]
    [InlineData("1 Brand New", "1 Not A Card")]
    public async Task A_stored_card_is_added_during_an_outage_wherever_its_line_stands(string first, string second)
    {
        var (importer, network) = await WithOldCopiesAsync("Brand New");

        var result = await importer.ImportAsync(UserId, Paste([first, second]), CancellationToken.None);

        Assert.Equal(ImportCatalog.Oracle(9), Assert.Single(result.Deck.Cards).OracleId);
        Assert.Equal(["1x Not A Card"], result.UnresolvedCards);
        Assert.Equal(["nameUnchecked"], Reasons(result));
        Assert.Equal(1, network.Calls);
    }

    [Fact]
    public async Task A_stored_card_past_the_allowance_is_added_without_a_call()
    {
        var network = new Network { Answer = Found };
        var importer = await ImporterAsync(network, perMinute: 1);
        await importer.ImportAsync(UserId, Paste(["1 Brand New"]), CancellationToken.None);
        network.Calls = 0;

        var result = await importer.ImportAsync(UserId, Paste(["1 Brand New"]), CancellationToken.None);

        Assert.Equal(ImportCatalog.Oracle(9), Assert.Single(result.Deck.Cards).OracleId);
        Assert.Empty(result.Issues);
        Assert.Equal(1, network.Calls); // its printings, not its name
    }

    [Fact]
    public async Task Old_stored_answers_for_two_typing_errors_keep_their_suggestions_after_one_call()
    {
        var (importer, network) = await WithOldCopiesAsync("Brand Nwe", "Brnad New");

        var result = await importer.ImportAsync(UserId, Paste(["1 Brand Nwe", "1 Brnad New"]), CancellationToken.None);

        Assert.Equal(
            [new DeckImportIssue(1, "1 Brand Nwe", "unmatched", "Brand New"), new DeckImportIssue(2, "1 Brnad New", "unmatched", "Brand New")],
            result.Issues);
        Assert.Equal(1, network.Calls);
    }

    [Fact]
    public async Task A_miss_remembered_from_an_earlier_import_stays_a_miss_after_a_failure()
    {
        var network = new Network();
        var importer = await ImporterAsync(network);
        await importer.ImportAsync(UserId, Paste(["1 Not A Card"]), CancellationToken.None);

        network.Answer = Down;
        var result = await importer.ImportAsync(UserId, Paste(["1 Other", "1 Not A Card"]), CancellationToken.None);

        Assert.Equal(["nameUnchecked", "unmatched"], Reasons(result));
        Assert.Equal(2, network.Calls);
    }

    [Fact]
    public async Task After_a_failed_name_printings_come_from_the_catalogue_only()
    {
        var network = new Network { Answer = Down };
        var importer = await ImporterAsync(network, bare: 1);

        var result = await importer.ImportAsync(UserId,
            Paste(["1 Not A Card", "1 Sol Ring (LEA) 270", "1 Bare Rock 1"]), CancellationToken.None);

        Assert.Equal(1, network.Calls);
        Assert.Equal(["nameUnchecked"], Reasons(result));
        Assert.Equal([(OracleId, PrintingId), (ImportCatalog.Oracle(1), null)],
            result.Deck.Cards.Select(c => (c.OracleId, c.ScryfallId)).Order());
    }

    [Fact]
    public async Task One_failed_printing_search_ends_the_live_calls_for_printings_and_names()
    {
        var network = new Network { Answer = Down };
        var importer = await ImporterAsync(network, bare: 3);

        var result = await importer.ImportAsync(UserId,
            Paste(["1 Bare Rock 1", "1 Bare Rock 2 (TST) 2", "1 Bare Rock 3", "1 Not A Card"]), CancellationToken.None);

        Assert.Equal(1, network.Calls);
        Assert.Equal(["printingUnavailable", "nameUnchecked"], Reasons(result));
        Assert.Equal(3, result.CardsResolved);
    }

    [Fact]
    public async Task An_outage_spends_one_shared_lookup_and_the_next_import_asks_again()
    {
        var network = new Network { Answer = Down };
        var importer = await ImporterAsync(network, perMinute: 2);
        await importer.ImportAsync(UserId, Paste(Junk(5)), CancellationToken.None);

        network.Answer = Found;
        var next = await importer.ImportAsync(UserId, Paste(["1 Brand New"]), CancellationToken.None);

        Assert.Equal(ImportCatalog.Oracle(9), Assert.Single(next.Deck.Cards).OracleId);
        Assert.Empty(next.Issues);
    }

    [Fact]
    public async Task A_caller_that_leaves_during_the_live_call_cancels_the_import()
    {
        using var abort = new CancellationTokenSource();
        var network = new Network
        {
            Answer = (_, ct) =>
            {
                abort.Cancel();
                ct.ThrowIfCancellationRequested();
                return new(HttpStatusCode.ServiceUnavailable);
            },
        };
        var importer = await ImporterAsync(network);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => importer.ImportAsync(UserId, Paste(["1 Not A Card"]), abort.Token));

        Assert.Equal(1, network.Calls);
        Assert.False(await _db.Collections.AnyAsync());
    }

    [Fact]
    public async Task A_cancelled_import_creates_no_deck()
    {
        var importer = await ImporterAsync(new Network());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => importer.ImportAsync(UserId, Paste(["1 Sol Ring"]), new CancellationToken(canceled: true)));

        Assert.Equal(0, await _db.Collections.CountAsync());
    }

    [Fact]
    public async Task A_cancelled_import_takes_no_more_of_the_shared_allowance()
    {
        // The client goes away as the first live lookup finishes; that lookup completes as a
        // miss. The loop must stop at the next line, before it takes another lookup from the
        // allowance every import shares. The catalogue read that comes first does not observe
        // the token, so only the loop's own check stops it there.
        using var abort = new CancellationTokenSource();
        var network = new Network { WhileReadingBody = abort.Cancel };
        var importer = await ImporterAsync(network, perImport: 2, perMinute: 2);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => importer.ImportAsync(UserId, Paste(["1 Not A Card", "1 Also Not A Card"]), abort.Token));
        Assert.Equal(1, network.Calls);
        Assert.False(await _db.Collections.AnyAsync());

        // One lookup of the two is still there for the next import.
        var next = await importer.ImportAsync(UserId, Paste(["1 Third Not A Card"]), CancellationToken.None);
        Assert.Equal(2, network.Calls);
        Assert.Equal(["1x Third Not A Card"], next.UnresolvedCards);
    }

    [Fact]
    public async Task More_than_a_thousand_copies_is_refused_before_a_deck_exists()
    {
        var importer = await ImporterAsync(new Network());

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(
            () => importer.ImportAsync(UserId, Paste([.. Enumerable.Repeat("99 Sol Ring", 10), "11 Sol Ring"]), CancellationToken.None));

        Assert.Equal("A deck import is limited to 1,000 cards.", refused.Message);
        Assert.Equal(0, await _db.Collections.CountAsync());
    }

    [Fact]
    public async Task Exactly_a_thousand_copies_is_imported()
    {
        var importer = await ImporterAsync(new Network());

        var result = await importer.ImportAsync(UserId, Paste([.. Enumerable.Repeat("99 Sol Ring", 10), "10 Sol Ring"]), CancellationToken.None);

        Assert.Equal(1_000, result.Deck.Cards.Sum(c => c.Quantity));
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(401, false)]
    public void The_line_cap_is_four_hundred_card_lines(int lines, bool valid)
    {
        var request = Paste(Enumerable.Repeat("1 Sol Ring", lines));

        Assert.Equal(valid, Validates(request));
    }

    [Fact]
    public void Blank_lines_do_not_count_towards_the_line_cap()
    {
        var request = Paste(Enumerable.Repeat("1 Sol Ring\n\n  \r", 400));

        Assert.True(Validates(request));
    }

    [Fact]
    public void A_url_import_with_no_text_passes_the_line_cap()
    {
        Assert.True(Validates(new ImportDeckRequest("Imported", null, "https://example.invalid/deck")));
    }

    /// <summary>The line cap as declared on the request, which is what model binding enforces.</summary>
    private static bool Validates(ImportDeckRequest request) =>
        typeof(ImportDeckRequest).GetConstructors().Single()
            .GetParameters().Single(p => p.Name == nameof(ImportDeckRequest.Text))
            .GetCustomAttributes(typeof(MaxLinesAttribute), inherit: false).Cast<MaxLinesAttribute>().Single()
            .IsValid(request.Text);

    // ---- Through the real pipeline ------------------------------------------------

    private static async Task<(HttpClient Http, string Token)> SignedInAsync(ApiFactory api)
    {
        var http = api.Client();
        await api.AddUserAsync("jace");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return (http, body.RootElement.GetProperty("token").GetString()!);
    }

    private static HttpRequestMessage Import(string token, string text)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/decks/import")
        {
            Content = JsonContent.Create(new { name = "Imported", text }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [Fact]
    public async Task A_ten_thousand_line_paste_is_a_400()
    {
        using var api = new ApiFactory();
        var (http, token) = await SignedInAsync(api);
        using var _ = http;

        // Short lines, so the paste is inside the character cap and only the line cap refuses it.
        var response = await http.SendAsync(Import(token, string.Join('\n', Enumerable.Repeat("Opt", 10_000))));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var errors = body.RootElement.GetProperty("errors").GetProperty("Text");
        Assert.Equal("Text is limited to 400 lines.", Assert.Single(errors.EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Too_many_copies_is_a_400_problem_with_a_fixed_detail()
    {
        using var api = new ApiFactory();
        var (http, token) = await SignedInAsync(api);
        using var _ = http;

        var response = await http.SendAsync(Import(token, string.Join('\n', Enumerable.Repeat("99 Sol Ring", 11))));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("A deck import is limited to 1,000 cards.", body.RootElement.GetProperty("detail").GetString());
        Assert.Equal(0, await api.WithDbAsync(db => db.Collections.CountAsync()));
    }

    [Theory]
    [InlineData("DeckImport:LiveLookupsPerImport", "-1")]
    [InlineData("DeckImport:LiveLookupsPerMinute", "0")]
    public void A_bad_live_lookup_budget_stops_startup(string key, string value)
    {
        using var api = new ApiFactory((key, value));

        var error = Assert.ThrowsAny<Exception>(() => api.Client());
        Assert.Contains("DeckImport:LiveLookupsPerImport cannot be negative and DeckImport:LiveLookupsPerMinute must be above zero.",
            error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_zero_per_import_budget_is_a_valid_setting()
    {
        using var api = new ApiFactory(("DeckImport:LiveLookupsPerImport", "0"));
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

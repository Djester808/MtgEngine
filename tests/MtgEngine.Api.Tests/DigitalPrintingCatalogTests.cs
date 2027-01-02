using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Digital printings in the bulk catalogue (#529). The catalogue dropped every bulk entry Scryfall
/// marks <c>digital</c>, so a printing a collection already held (added by id through the live API)
/// could not be found by the import, and a paper card whose oracle-file entry is a digital printing
/// (Palinchron's is Vintage Masters) was missing from the catalogue altogether. The fixture is real
/// cards and sets from Scryfall's bulk files (the m11 Bolt's id is made up), trimmed to the fields
/// the loader reads.
/// </summary>
public sealed class DigitalPrintingCatalogTests : IAsyncLifetime, IDisposable
{
    private const string MineSecurityOracle = "000492bf-7eaa-4939-a51c-4eef74e4c1d1";
    private const string MineSecurity = "6b7baaa7-67f2-4902-a4c1-761d58cce1d4";
    private const string PalinchronOracle = "0023888e-7bec-43e0-8dee-d1a4eb94b372";
    private const string PalinchronUlg = "5621db3f-a9e7-4350-9c6a-0ba04a628947";
    private const string PalinchronVma = "ef772879-44aa-428d-8c12-50d38f8bac80";
    private const string BoltOracle = "4457ed35-7c10-48c8-9776-456485fdf070";
    private const string BoltM11 = "1a5f5f8a-3d7b-4a1f-9a55-0b4e0c4bd7c1";
    private const string BoltPrm = "07883c5d-1732-4322-8c67-b6dcc74bb629";
    private const string TundraOracle = "02418479-9455-417f-a6a1-004356faff37";
    private const string WindseekerOracle = "b3d40cf7-a529-4bd0-8df7-231630a49bb8";
    private const string ForestOracle = "22222222-0000-4000-8000-0000000000f0";
    private const string MoxOracle = "22222222-0000-4000-8000-0000000000f1";
    private const string Owner = "owner";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-digital-printings", Guid.NewGuid().ToString("N"));
    private readonly CountingNetwork _network = new();
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private BulkDataService _catalog = null!;
    private MtgEngineDbContext _db = null!;

    private sealed class CountingNetwork : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://catalog.invalid/") };
    }

    private static string Oracle(string oracleId, string name, string set, bool digital) =>
        $$"""{"oracle_id":"{{oracleId}}","name":"{{name}}","lang":"en","set":"{{set}}","digital":{{(digital ? "true" : "false")}},"type_line":"Creature","cmc":3,"mana_cost":"{1}{U}{U}","rarity":"rare"}""";

    private static string Printing(string id, string oracleId, string name, string set, string setName, string number, bool digital, string released, string usd, string mtgoId = "null") =>
        $$$"""{"id":"{{{id}}}","oracle_id":"{{{oracleId}}}","name":"{{{name}}}","lang":"en","set":"{{{set}}}","set_name":"{{{setName}}}","set_type":"expansion","collector_number":"{{{number}}}","released_at":"{{{released}}}","digital":{{{(digital ? "true" : "false")}}},"mtgo_id":{{{mtgoId}}},"prices":{"usd":{{{usd}}}},"image_uris":{"small":"https://img.invalid/{{{id}}}/s.jpg","normal":"https://img.invalid/{{{id}}}/n.jpg"}}""";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"),
        [
            // Scryfall's oracle file names Mine Security by its only printing, an Alchemy one, and
            // Palinchron by its Vintage Masters printing although it has paper printings.
            Oracle(MineSecurityOracle, "Mine Security", "yeoe", digital: true),
            Oracle(PalinchronOracle, "Palinchron", "vma", digital: true),
            Oracle(BoltOracle, "Lightning Bolt", "m11", digital: false),
            // Tundra's newest paper printings share one release date; Windseeker Centaur's only paper
            // printing is a promo.
            Oracle(TundraOracle, "Tundra", "vma", digital: true),
            Oracle(WindseekerOracle, "Windseeker Centaur", "prm", digital: true),
            Oracle(ForestOracle, "Test Forest", "fa1", digital: false),
            Oracle(MoxOracle, "Test Mox", "ma1", digital: false),
        ]);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"),
        [
            Printing(MineSecurity, MineSecurityOracle, "Mine Security", "yeoe", "Alchemy: Edge of Eternities", "16", digital: true, "2025-08-19", "null"),
            Printing(PalinchronVma, PalinchronOracle, "Palinchron", "vma", "Vintage Masters", "86", digital: true, "2014-06-16", "null"),
            Printing(PalinchronUlg, PalinchronOracle, "Palinchron", "ulg", "Urza's Legacy", "38", digital: false, "1999-02-15", "\"38.49\""),
            Printing(BoltPrm, BoltOracle, "Lightning Bolt", "prm", "Magic Online Promos", "72886", digital: true, "2019-01-01", "null"),
            Printing(BoltM11, BoltOracle, "Lightning Bolt", "m11", "Magic 2011", "149", digital: false, "2010-07-16", "\"1.25\""),
            // Listed out of order on purpose: the file's order must not pick the default printing.
            // Tundra's 30a numbers 280 and 577 are real; 99, 100 and the p30a printing are made up.
            Printing("11111111-0000-4000-8000-000000000001", TundraOracle, "Tundra", "p30a", "30th Anniversary Promos", "1", digital: false, "2022-11-28", "null"),
            Printing("11111111-0000-4000-8000-000000000002", TundraOracle, "Tundra", "30a", "30th Anniversary Edition", "577", digital: false, "2022-11-28", "null"),
            Printing("11111111-0000-4000-8000-000000000003", TundraOracle, "Tundra", "30a", "30th Anniversary Edition", "100", digital: false, "2022-11-28", "null"),
            Printing("11111111-0000-4000-8000-000000000004", TundraOracle, "Tundra", "lea", "Limited Edition Alpha", "285", digital: false, "1993-08-05", "null"),
            Printing("11111111-0000-4000-8000-000000000005", TundraOracle, "Tundra", "30a", "30th Anniversary Edition", "280", digital: false, "2022-11-28", "null"),
            Printing("11111111-0000-4000-8000-000000000006", TundraOracle, "Tundra", "30a", "30th Anniversary Edition", "99", digital: false, "2022-11-28", "null"),
            Printing("11111111-0000-4000-8000-000000000007", WindseekerOracle, "Windseeker Centaur", "prm", "Magic Online Promos", "35966", digital: true, "2012-04-29", "null"),
            // Made-up cards for the MTGO id. The Forest's newest printing is paper-only, two older paper ones
            // are on MTGO, and so is a newer digital one. The Mox is on MTGO in digital printings only.
            Printing("22222222-0000-4000-8000-000000000001", ForestOracle, "Test Forest", "fa3", "fa3", "3", digital: false, "2010-01-01", "null", mtgoId: "301"),
            Printing("22222222-0000-4000-8000-000000000002", ForestOracle, "Test Forest", "fa2", "fa2", "2", digital: false, "2015-01-01", "null", mtgoId: "302"),
            Printing("22222222-0000-4000-8000-000000000003", ForestOracle, "Test Forest", "fa1", "fa1", "1", digital: false, "2024-01-01", "null", mtgoId: "null"),
            Printing("22222222-0000-4000-8000-000000000004", ForestOracle, "Test Forest", "fd1", "fd1", "4", digital: true, "2025-01-01", "null", mtgoId: "304"),
            Printing("22222222-0000-4000-8000-000000000005", MoxOracle, "Test Mox", "md1", "md1", "1", digital: true, "2014-01-01", "null", mtgoId: "401"),
            Printing("22222222-0000-4000-8000-000000000006", MoxOracle, "Test Mox", "md2", "md2", "2", digital: true, "2019-01-01", "null", mtgoId: "402"),
            Printing("22222222-0000-4000-8000-000000000007", MoxOracle, "Test Mox", "md3", "md3", "3", digital: true, "2011-01-01", "null", mtgoId: "403"),
            Printing("22222222-0000-4000-8000-000000000008", MoxOracle, "Test Mox", "md4", "md4", "4", digital: true, "2024-01-01", "null", mtgoId: "null"),
            Printing("22222222-0000-4000-8000-000000000009", MoxOracle, "Test Mox", "ma1", "ma1", "5", digital: false, "1993-01-01", "null", mtgoId: "null"),
            Printing("11111111-0000-4000-8000-000000000008", WindseekerOracle, "Windseeker Centaur", "phpr", "HarperPrism Book Promos", "3", digital: false, "1995-01-01", "null"),
        ]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var factory = new Factory(_network);
        _catalog = new BulkDataService(new ScryfallService(factory, NullLogger<ScryfallService>.Instance, config), factory,
            NullLogger<BulkDataService>.Instance, config);
        await _catalog.RebuildIndexesAsync();

        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose()
    {
        _catalog.Dispose();
        _connection.Dispose();
        try
        { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Theory]
    [InlineData(MineSecurity, MineSecurityOracle, "yeoe", "Alchemy: Edge of Eternities", "16")]
    [InlineData(PalinchronVma, PalinchronOracle, "vma", "Vintage Masters", "86")]
    [InlineData(PalinchronUlg, PalinchronOracle, "ulg", "Urza's Legacy", "38")]
    [InlineData(BoltPrm, BoltOracle, "prm", "Magic Online Promos", "72886")]
    public async Task Every_english_printing_digital_ones_included_resolves_by_its_scryfall_id_without_going_online(
        string scryfallId, string oracleId, string setCode, string setName, string number)
    {
        var card = await _catalog.GetLocalByScryfallIdAsync(scryfallId);
        // Through the interface, as the import asks for it.
        var printing = await ((ICardLookup)_catalog).GetLocalPrintingAsync(scryfallId);

        Assert.Equal((oracleId, setCode, number), (card?.OracleId, card?.SetCode, card?.CollectorNumber));
        Assert.Equal((scryfallId, setCode, setName, number), (printing?.ScryfallId, printing?.SetCode, printing?.SetName, printing?.CollectorNumber));
        Assert.Equal(0, _network.Calls);
    }

    // An import's cancelled request stops at the printing lookup too, as at the card lookup.
    [Fact]
    public async Task A_cancelled_printing_lookup_throws_rather_than_answering()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ((ICardLookup)_catalog).GetLocalPrintingAsync(MineSecurity, cancelled.Token));
    }

    [Fact]
    public async Task A_paper_card_whose_oracle_entry_is_a_digital_printing_is_found_by_name_on_its_newest_paper_printing()
    {
        var card = await _catalog.GetLocalByNameAsync("Palinchron");

        Assert.Equal((PalinchronOracle, "ulg", "38", 38.49m), (card?.OracleId, card?.SetCode, card?.CollectorNumber, card?.Prices.Usd));
        Assert.Equal("https://img.invalid/" + PalinchronUlg + "/n.jpg", card?.ImageUriNormal);
        Assert.Equal(PalinchronOracle, (await _catalog.GetLocalByOracleIdAsync(PalinchronOracle))?.OracleId);
    }

    [Fact]
    public async Task A_digital_only_card_resolves_by_its_oracle_id_without_going_online()
    {
        Assert.Equal("Mine Security", (await _catalog.GetLocalByOracleIdAsync(MineSecurityOracle))?.Name);
        Assert.Equal("Mine Security", (await _catalog.GetByOracleIdAsync(MineSecurityOracle))?.Name);
        Assert.Equal(0, _network.Calls);
    }

    [Fact]
    public async Task Filter_choices_name_only_the_held_sets_in_release_order_including_pinned_digital_printings()
    {
        var binder = new Collection(Owner, "Binder");
        var bolt = new CollectionCard(binder.Id, BoltOracle, BoltM11);
        _db.Collections.Add(binder);
        _db.CollectionCards.AddRange(new CollectionCard(binder.Id, PalinchronOracle, PalinchronUlg),
            bolt,
            new CollectionCard(binder.Id, PalinchronOracle, PalinchronVma),
            new CollectionCard(binder.Id, MineSecurityOracle, MineSecurity));
        await _db.SaveChangesAsync();
        using var cache = new CollectionReadCache();
        var cards = new CollectionService(_db, _catalog, new CardHistoryService(_db));
        var reads = new CollectionReadService(_db, cards, _catalog, cache);

        var choices = await reads.FilterChoicesAsync(binder.Id, Owner, "unmatched", default);
        var sets = JsonSerializer.SerializeToElement(choices, JsonSerializerOptions.Web).GetProperty("set");
        Assert.Equal(["yeoe", "vma", "m11", "ulg"], sets.EnumerateArray().Select(s => s.GetProperty("code").GetString()));
        Assert.Equal(["Alchemy: Edge of Eternities", "Vintage Masters", "Magic 2011", "Urza's Legacy"],
            sets.EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        // The PRM printing is from 2019, but the set dates to 2012, before VMA.
        await cards.UpdateCollectionCardAsync(binder.Id, bolt.Id, Owner, new(1, 0, BoltPrm), default);
        var changed = await reads.FilterChoicesAsync(binder.Id, Owner, null, default);
        var after = JsonSerializer.SerializeToElement(changed, JsonSerializerOptions.Web).GetProperty("set");
        Assert.Equal(["yeoe", "vma", "prm", "ulg"], after.EnumerateArray().Select(s => s.GetProperty("code").GetString()));
        Assert.Equal(0, _network.Calls);
    }

    // Found by id is all a digital printing gets: names, printing pickers and the set list stay paper.
    [Fact]
    public async Task Digital_printings_stay_out_of_name_lookup_printing_lists_and_the_set_list()
    {
        Assert.Null(await _catalog.GetLocalByNameAsync("Mine Security"));
        Assert.Equal(["ulg"], (await _catalog.GetPrintingsAsync(PalinchronOracle)).Select(p => p.SetCode));
        Assert.Equal(["m11"], (await _catalog.GetPrintingsAsync(BoltOracle)).Select(p => p.SetCode));
        Assert.Equal(["30A", "FA1", "FA2", "FA3", "LEA", "M11", "MA1", "P30A", "PHPR", "ULG"], (await _catalog.GetSetsAsync()).Select(s => s.Code).Order());
        Assert.Equal(0, _network.Calls);
    }

    // Taking the file's first printing gives 301 and 401; letting a digital printing win gives 304.
    [Theory]
    [InlineData(ForestOracle, 302)]
    [InlineData(MoxOracle, 402)]
    [InlineData(BoltOracle, null)]
    public void The_mtgo_id_of_a_card_is_its_usual_paper_printings_then_its_newest_digital_ones(string oracleId, int? expected)
    {
        Assert.Equal(expected, _catalog.GetLocalMtgoId(oracleId));
        Assert.Equal(expected, _catalog.GetLocalMtgoId(oracleId.ToUpperInvariant()));
        Assert.Equal(0, _network.Calls);
    }

    private async Task<ImportDeckResult> ImportAsync(string text, string file)
    {
        using var budget = new DeckImportLookupBudget(Options.Create(new DeckImportOptions { LiveLookupsPerImport = 0 }));
        var import = new DeckImportService(_catalog, new CollectionService(_db, _catalog, new CardHistoryService(_db)), _db, budget);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await import.ImportFileAsync(Owner, stream, stream.Length, file, null, null, default);
    }

    // The export gives the Mox the id of its newest digital printing. Reading that back as an unknown
    // printing warns about a file the app wrote itself (#1273).
    [Fact]
    public async Task Our_own_dek_comes_back_without_a_warning_for_a_card_mtgo_sells_only_in_a_digital_set()
    {
        var source = await ImportAsync("1 Test Mox", "deck.txt");
        var export = new DeckExportService(new CollectionService(_db, _catalog, new CardHistoryService(_db)), _catalog);

        var file = await export.ExportAsync(source.Deck.Id, Owner, "mtgo", default);
        var result = await ImportAsync(file.Content, file.FileName);

        Assert.Contains("CatID=\"402\"", file.Content, StringComparison.Ordinal);
        Assert.Empty(result.Issues);
        Assert.Equal("22222222-0000-4000-8000-000000000009", Assert.Single(result.Deck.Cards).ScryfallId);
    }

    // Asking only for the id an export would write warns about 401 and 304. Asking whether any card has
    // the id says nothing about 304 on the Mox, whose digital printing it is not.
    [Theory]
    [InlineData("Test Mox", 401, 9, null)]
    [InlineData("Test Forest", 304, 3, null)]
    [InlineData("Test Mox", 304, 9, "printingFallback")]
    [InlineData("Test Mox", 999, 9, "printingFallback")]
    public async Task A_dek_line_warns_only_when_its_catid_is_no_printing_of_that_card(string name, int catId, int printing, string? reason)
    {
        var result = await ImportAsync($"""<Deck><Cards CatID="{catId}" Quantity="1" Sideboard="false" Name="{name}" /></Deck>""", "deck.dek");

        Assert.Equal(reason, result.Issues.SingleOrDefault()?.Reason);
        Assert.Equal($"22222222-0000-4000-8000-{printing:D12}", Assert.Single(result.Deck.Cards).ScryfallId);
    }

    // Card search reads the catalogue's paper index with no other guard, so it is the reader that
    // would surface a digital-only card if that card ever joined the paper index.
    [Fact]
    public async Task Card_search_finds_a_promoted_paper_card_and_never_a_digital_only_one()
    {
        Assert.Empty(await _catalog.SearchAsync("Mine Security"));
        Assert.Empty(await _catalog.SearchAsync("Mine Security", sortBy: "cmc"));
        Assert.Equal([("Palinchron", "ulg")], (await _catalog.SearchAsync("Palinchron")).Select(c => (c.Name, c.SetCode)));
        Assert.Equal(0, _network.Calls);
    }

    // Tundra's oracle entry is a digital printing and its newest paper printings share a date. The
    // default printing is then the lowest set code and collector number, whatever order the file
    // lists them in, so a card does not change printing from one daily download to the next.
    [Fact]
    public async Task Printings_of_one_date_order_by_set_then_collector_number_and_the_first_is_the_card_default()
    {
        Assert.Equal(
            ["30a 99", "30a 100", "30a 280", "30a 577", "p30a 1", "lea 285"],
            (await _catalog.GetPrintingsAsync(TundraOracle)).Select(p => $"{p.SetCode} {p.CollectorNumber}"));
        var card = await _catalog.GetLocalByNameAsync("Tundra");
        Assert.Equal(("30a", "99"), (card?.SetCode, card?.CollectorNumber));
    }

    // Windseeker Centaur's only paper printing is a HarperPrism book promo, so the card joins the
    // catalogue on that promo rather than staying digital-only.
    [Fact]
    public async Task A_card_whose_only_paper_printing_is_a_promo_joins_the_catalogue_on_that_promo()
    {
        var card = await _catalog.GetLocalByNameAsync("Windseeker Centaur");

        Assert.Equal((WindseekerOracle, "phpr", "3"), (card?.OracleId, card?.SetCode, card?.CollectorNumber));
    }

    // The issue's round trip: a binder holding digital printings exports the full CSV, and the
    // file previews and commits back to the same printings, from the local catalogue only.
    [Fact]
    public async Task Full_csv_export_of_digital_printings_previews_and_commits_back_to_the_same_printings()
    {
        var target = new Collection(Owner, "Target");
        _db.Collections.Add(target);
        await _db.SaveChangesAsync();
        var held = new (string ScryfallId, string OracleId, string Name, string Set, string Number)[]
        {
            (MineSecurity, MineSecurityOracle, "Mine Security", "yeoe", "16"),
            (PalinchronVma, PalinchronOracle, "Palinchron", "vma", "86"),
            (PalinchronUlg, PalinchronOracle, "Palinchron", "ulg", "38"),
            (BoltPrm, BoltOracle, "Lightning Bolt", "prm", "72886"),
        };
        var metadata = new Dictionary<Guid, CollectionCard>();
        var cards = held.Select(h =>
        {
            var row = new CollectionCard { ScryfallId = h.ScryfallId, OracleId = h.OracleId, Quantity = 2 };
            metadata[row.Id] = row;
            return new CollectionCardDto
            {
                Id = row.Id,
                ScryfallId = h.ScryfallId,
                OracleId = h.OracleId,
                Quantity = 2,
                CardDetails = new CardDto { Name = h.Name, SetCode = h.Set, CollectorNumber = h.Number },
            };
        }).ToArray();
        var bytes = Encoding.UTF8.GetBytes(CollectionExportService.Format(new CollectionDetailDto { Cards = cards }, metadata, "csv").Content);
        var importer = new CollectionImportService(_db, _catalog, new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);

        var preview = await importer.PreviewAsync(target.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal((4, 0, 0, 0), (preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal(
            ["Lightning Bolt prm Magic Online Promos 72886", "Mine Security yeoe Alchemy: Edge of Eternities 16", "Palinchron ulg Urza's Legacy 38", "Palinchron vma Vintage Masters 86"],
            preview.Rows.Select(r => $"{r.Match!.Name} {r.Match.SetCode} {r.Match.SetName} {r.Match.CollectorNumber}").Order());
        var request = new CollectionImportRequest([.. preview.Rows.Select(r => new CollectionImportLine(r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity))]);
        var result = await importer.ApplyAsync(await importer.PlanAsync(target.Id, Owner, request, default), Owner, default);

        Assert.Equal((4, 8), (result.Created, result.Copies));
        Assert.Equal(
            held.Select(h => $"{h.ScryfallId} {h.OracleId} x2").Order(),
            (await _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == target.Id).ToListAsync())
                .Select(c => $"{c.ScryfallId} {c.OracleId} x{c.Quantity}").Order());
        Assert.Equal(0, _network.Calls);
    }
}

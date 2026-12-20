using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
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

    private static string Printing(string id, string oracleId, string name, string set, string setName, string number, bool digital, string released, string usd) =>
        $$$"""{"id":"{{{id}}}","oracle_id":"{{{oracleId}}}","name":"{{{name}}}","lang":"en","set":"{{{set}}}","set_name":"{{{setName}}}","set_type":"expansion","collector_number":"{{{number}}}","released_at":"{{{released}}}","digital":{{{(digital ? "true" : "false")}}},"prices":{"usd":{{{usd}}}},"image_uris":{"small":"https://img.invalid/{{{id}}}/s.jpg","normal":"https://img.invalid/{{{id}}}/n.jpg"}}""";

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
        ]);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"),
        [
            Printing(MineSecurity, MineSecurityOracle, "Mine Security", "yeoe", "Alchemy: Edge of Eternities", "16", digital: true, "2025-08-19", "null"),
            Printing(PalinchronVma, PalinchronOracle, "Palinchron", "vma", "Vintage Masters", "86", digital: true, "2014-06-16", "null"),
            Printing(PalinchronUlg, PalinchronOracle, "Palinchron", "ulg", "Urza's Legacy", "38", digital: false, "1999-02-15", "\"38.49\""),
            Printing(BoltPrm, BoltOracle, "Lightning Bolt", "prm", "Magic Online Promos", "72886", digital: true, "2019-01-01", "null"),
            Printing(BoltM11, BoltOracle, "Lightning Bolt", "m11", "Magic 2011", "149", digital: false, "2010-07-16", "\"1.25\""),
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

    // Found by id is all a digital printing gets: names, printing pickers and the set list stay paper.
    [Fact]
    public async Task Digital_printings_stay_out_of_name_lookup_printing_lists_and_the_set_list()
    {
        Assert.Null(await _catalog.GetLocalByNameAsync("Mine Security"));
        Assert.Equal(["ulg"], (await _catalog.GetPrintingsAsync(PalinchronOracle)).Select(p => p.SetCode));
        Assert.Equal(["m11"], (await _catalog.GetPrintingsAsync(BoltOracle)).Select(p => p.SetCode));
        Assert.Equal(["M11", "ULG"], (await _catalog.GetSetsAsync()).Select(s => s.Code).Order());
        Assert.Equal(0, _network.Calls);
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

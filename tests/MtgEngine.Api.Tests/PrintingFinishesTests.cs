using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Each printing's finishes (#633). Scryfall's card objects carry <c>finishes</c>, "an array of
/// computer-readable flags that indicate if this card can come in foil, nonfoil, or etched
/// finishes" (scryfall.com/docs/api/cards, Print Fields). The catalogue keeps it on every printing
/// and card, and a collection write refuses a finish the printing was never made in. The first
/// three printings are real lines from Scryfall's default_cards file, trimmed to the fields the
/// loader reads: a nonfoil-only basic land, a foil-only promo and an etched-only Commander card.
/// The rest are made up to show the order, an unknown value and a printing with no data.
/// </summary>
public sealed class PrintingFinishesTests : IAsyncLifetime, IDisposable
{
    private const string WastesOracle = "05d24b0c-904a-46b6-b42a-96a4d91a0dd4";
    private const string WastesCmm = "2585d250-1cce-431c-a9d1-a3adce9d70cd";
    private const string SolRingOracle = "6ad8011d-3471-4369-9d68-b264cc027487";
    private const string SolRingPfdn = "120e2b4b-afc7-4bf0-a09f-568e08f6bd8f";
    private const string OmoOracle = "021b91ea-18d8-4b50-97da-dd003380cd68";
    private const string OmoM3c = "5be300b8-af07-4f90-91ce-888b14dd9be0";
    private const string MadeUpOracle = "22222222-0000-4000-8000-000000000000";
    private const string Shuffled = "22222222-0000-4000-8000-000000000001";
    private const string Glossy = "22222222-0000-4000-8000-000000000002";
    private const string AlsoGlossy = "22222222-0000-4000-8000-000000000003";
    private const string NoData = "22222222-0000-4000-8000-000000000004";
    private const string NullData = "22222222-0000-4000-8000-000000000005";
    private const string NotInCatalogue = "33333333-0000-4000-8000-000000000000";
    private const string Owner = "owner";

    private const string WastesLine = """{"id":"2585d250-1cce-431c-a9d1-a3adce9d70cd","oracle_id":"05d24b0c-904a-46b6-b42a-96a4d91a0dd4","name":"Wastes","lang":"en","set":"cmm","set_name":"Commander Masters","set_type":"masters","collector_number":"1056","released_at":"2023-08-04","digital":false,"promo":false,"finishes":["nonfoil"],"type_line":"Basic Land","mana_cost":"","cmc":0,"rarity":"common","image_uris":{"normal":"https://cards.scryfall.io/normal/front/2/5/2585d250-1cce-431c-a9d1-a3adce9d70cd.jpg?1783915369"}}""";
    private const string SolRingLine = """{"id":"120e2b4b-afc7-4bf0-a09f-568e08f6bd8f","oracle_id":"6ad8011d-3471-4369-9d68-b264cc027487","name":"Sol Ring","lang":"en","set":"pfdn","set_name":"Foundations Promos","set_type":"promo","collector_number":"1","released_at":"2024-11-15","digital":false,"promo":true,"finishes":["foil"],"type_line":"Artifact","mana_cost":"{1}","cmc":1,"rarity":"rare","image_uris":{"normal":"https://cards.scryfall.io/normal/front/1/2/120e2b4b-afc7-4bf0-a09f-568e08f6bd8f.jpg?1783908554"}}""";
    private const string OmoLine = """{"id":"5be300b8-af07-4f90-91ce-888b14dd9be0","oracle_id":"021b91ea-18d8-4b50-97da-dd003380cd68","name":"Omo, Queen of Vesuva","lang":"en","set":"m3c","set_name":"Modern Horizons 3 Commander","set_type":"commander","collector_number":"149","released_at":"2024-06-14","digital":false,"promo":false,"finishes":["etched"],"type_line":"Legendary Creature — Shapeshifter Noble","mana_cost":"{2}{G/U}","cmc":3,"rarity":"mythic","image_uris":{"normal":"https://cards.scryfall.io/normal/front/5/b/5be300b8-af07-4f90-91ce-888b14dd9be0.jpg?1783911396"}}""";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-printing-finishes", Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly LogCapture _logs = new();
    private BulkDataService _catalog = null!;
    private MtgEngineDbContext _db = null!;
    private Collection _collection = null!;

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://catalog.invalid/") };
    }

    private static string MadeUp(string id, string number, string finishes) =>
        $$$"""{"id":"{{{id}}}","oracle_id":"{{{MadeUpOracle}}}","name":"Finish Probe","lang":"en","set":"tst","set_name":"Test Set","set_type":"expansion","collector_number":"{{{number}}}","released_at":"2024-01-0{{{number}}}","digital":false,{{{finishes}}}"type_line":"Artifact","mana_cost":"{1}","cmc":1,"rarity":"rare","image_uris":{"normal":"https://img.invalid/{{{id}}}.jpg"}}""";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), [WastesLine, SolRingLine, OmoLine, MadeUp(Shuffled, "1", "\"finishes\":[\"etched\",\"nonfoil\",\"foil\"],")]);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"),
        [
            WastesLine, SolRingLine, OmoLine,
            MadeUp(Shuffled, "1", "\"finishes\":[\"etched\",\"nonfoil\",\"foil\"],"),
            MadeUp(Glossy, "2", "\"finishes\":[\"foil\",\"glossy\"],"),
            MadeUp(AlsoGlossy, "3", "\"finishes\":[\"glossy\",\"etched\"],"),
            MadeUp(NoData, "4", ""),
            MadeUp(NullData, "5", "\"finishes\":null,"),
        ]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var factory = new Factory(new Offline());
        _catalog = new BulkDataService(new ScryfallService(factory, NullLogger<ScryfallService>.Instance, config), factory,
            _logs.For<BulkDataService>(), config);
        await _catalog.RebuildIndexesAsync();

        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _collection = new Collection(Owner, "Binder");
        _db.Collections.Add(_collection);
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose()
    {
        _catalog.Dispose();
        _connection.Dispose();
        _logs.Dispose();
        try
        { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private CollectionService Service() => new(_db, _catalog, new CardHistoryService(_db));

    private async Task<string[]> PrintingFinishes(string oracleId, string scryfallId) =>
        (await _catalog.GetPrintingsAsync(oracleId)).Single(p => p.ScryfallId == scryfallId).Finishes;

    private async Task<List<CollectionCard>> Rows() => await _db.CollectionCards.AsNoTracking().ToListAsync();

    [Theory]
    [InlineData(WastesOracle, WastesCmm, new[] { "nonfoil" })]
    [InlineData(SolRingOracle, SolRingPfdn, new[] { "foil" })]
    [InlineData(OmoOracle, OmoM3c, new[] { "etched" })]
    public async Task A_printing_lists_the_finishes_scryfall_gives_it(string oracleId, string scryfallId, string[] expected)
    {
        Assert.Equal(expected, await PrintingFinishes(oracleId, scryfallId));
        // The card a collection row shows for that printing says the same.
        Assert.Equal(expected, DomainMapper.ToDto((await _catalog.GetLocalByScryfallIdAsync(scryfallId))!).Finishes);
    }

    [Fact]
    public async Task Finishes_come_in_the_apps_order_whatever_order_scryfall_lists_them_in()
    {
        Assert.Equal(["nonfoil", "foil", "etched"], await PrintingFinishes(MadeUpOracle, Shuffled));
        // The card read from the oracle file carries its own printing's finishes, in the same order.
        Assert.Equal(["nonfoil", "foil", "etched"], DomainMapper.ToDto((await _catalog.GetLocalByOracleIdAsync(MadeUpOracle))!).Finishes);
    }

    [Fact]
    public async Task An_unknown_finish_is_dropped_and_logged_once_with_the_first_printing_that_had_it()
    {
        Assert.Equal(["foil"], await PrintingFinishes(MadeUpOracle, Glossy));
        Assert.Equal(["etched"], await PrintingFinishes(MadeUpOracle, AlsoGlossy));

        var logged = Assert.Single(_logs.Entries, e => e.Message.Contains("glossy", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, logged.Level);
        Assert.Contains(Glossy, logged.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(NoData)]
    [InlineData(NullData)]
    public async Task A_printing_without_finish_data_says_nonfoil_and_logs_one_warning(string scryfallId)
    {
        Assert.Equal(["nonfoil"], await PrintingFinishes(MadeUpOracle, scryfallId));

        var warning = Assert.Single(_logs.Entries, e => e.Message.Contains(scryfallId, StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
    }

    [Fact]
    public void A_card_not_read_from_a_scryfall_printing_says_nonfoil()
    {
        Assert.Equal(["nonfoil"], DomainMapper.ToDto(new CardDefinition { OracleId = WastesOracle, Name = "Wastes" }).Finishes);
    }

    // The live Scryfall fallback parses cards through its own reader, so its finishes are reported too.
    [Fact]
    public void A_card_parsed_with_a_reader_reports_through_it()
    {
        using var capture = new LogCapture();
        using var json = System.Text.Json.JsonDocument.Parse(MadeUp(NoData, "4", ""));

        var card = CardParser.Parse(json.RootElement, new PrintingFinishReader(capture));

        Assert.Equal(["nonfoil"], card!.Finishes);
        Assert.Equal(LogLevel.Warning, Assert.Single(capture.Entries).Level);
    }

    private sealed class ServesOmo : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri!.AbsolutePath == "/cards/search" ? $$"""{"data":[{{OmoLine}}]}""" : OmoLine,
                    System.Text.Encoding.UTF8,
                    "application/json"),
            });
    }

    // A card the bulk catalogue lacks is fetched live, by id or by name, and carries its finishes too.
    [Fact]
    public async Task A_card_fetched_live_carries_its_printings_finishes()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "live-cache"),
        }).Build();
        using var live = new ScryfallService(new Factory(new ServesOmo()), NullLogger<ScryfallService>.Instance, config);

        // By oracle id first: a by-id fetch also files the card under its oracle id in memory.
        Assert.Equal(["etched"], (await live.GetByOracleIdAsync(OmoOracle))?.Finishes);
        Assert.Equal(["etched"], (await live.GetByScryfallIdAsync(OmoM3c))?.Finishes);
        Assert.Equal(["etched"], (await live.GetByNameAsync("Omo, Queen of Vesuva"))?.Finishes);
    }

    [Fact]
    public async Task A_card_scryfall_does_not_have_is_not_found_live()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "missing-cache"),
        }).Build();
        using var live = new ScryfallService(new Factory(new Offline()), NullLogger<ScryfallService>.Instance, config);

        Assert.Null(await live.GetByScryfallIdAsync(NotInCatalogue));
        Assert.Null(await live.GetByNameAsync("No Such Card"));
        Assert.Null(await live.GetByOracleIdAsync(NotInCatalogue));
    }

    // A pinned printing replaces the card's finishes wholesale, as it does the prices.
    [Fact]
    public async Task A_card_on_another_printing_takes_that_printings_finishes_and_keeps_its_own_when_none_are_given()
    {
        var oracle = (await _catalog.GetLocalByOracleIdAsync(MadeUpOracle))!;

        Assert.Equal(["foil"], CardParser.WithPrinting(oracle, null, null, null, null, "tst", finishes: ["foil"]).Finishes);
        Assert.Equal(["nonfoil", "foil", "etched"], CardParser.WithPrinting(oracle, null, null, null, null, "tst").Finishes);
    }

    [Fact]
    public async Task Adding_an_etched_copy_of_a_printing_never_made_etched_is_refused_and_writes_nothing()
    {
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => Service().AddCardToCollectionAsync(_collection.Id, Owner,
            new AddCardToCollectionRequest(SolRingOracle, SolRingPfdn, Quantity: 0, QuantityEtched: 1)));

        Assert.Equal("This printing doesn't come in etched.", refused.Message);
        Assert.Empty(await Rows());
    }

    // The app's add runs through the undo wrapper, which looks the printing up before its write lock.
    [Fact]
    public async Task An_undoable_add_of_a_finish_the_printing_lacks_is_refused_with_no_row_and_no_undo()
    {
        var history = new CardHistoryService(_db);
        var changes = new UndoableCollectionChanges(Service(),
            new CollectionMutationUndoService(_db, TimeProvider.System, history), null!);

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => changes.AddAsync(_collection.Id, Owner,
            new AddCardToCollectionRequest(SolRingOracle, SolRingPfdn), default));

        Assert.Equal("This printing doesn't come in nonfoil.", refused.Message);
        Assert.Empty(await Rows());
        Assert.False(await _db.CollectionUndos.AnyAsync());
    }

    [Fact]
    public async Task Adding_a_finish_the_printing_has_is_saved()
    {
        await Service().AddCardToCollectionAsync(_collection.Id, Owner, new AddCardToCollectionRequest(SolRingOracle, SolRingPfdn, Quantity: 0, QuantityFoil: 2));

        Assert.Equal((0, 2, 0), (await Rows()).Select(r => (r.Quantity, r.QuantityFoil, r.QuantityEtched)).Single());
    }

    [Fact]
    public async Task Adding_a_nonfoil_copy_of_a_foil_only_printing_is_refused()
    {
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => Service().AddCardToCollectionAsync(_collection.Id, Owner,
            new AddCardToCollectionRequest(SolRingOracle, SolRingPfdn)));

        Assert.Equal("This printing doesn't come in nonfoil.", refused.Message);
        Assert.Empty(await Rows());
    }

    // A deck pins the card's default printing, chosen without the finish in mind: Zaffai's and
    // Master of Waves's are foil-only, and a deck import or a search add sends one regular copy.
    [Fact]
    public async Task A_deck_takes_a_regular_copy_of_a_foil_only_printing()
    {
        var deck = new Collection(Owner, "Deck", isDeck: true);
        _db.Collections.Add(deck);
        await _db.SaveChangesAsync();

        await Service().AddCardToCollectionAsync(deck.Id, Owner, new AddCardToCollectionRequest(SolRingOracle, SolRingPfdn));

        Assert.Equal((deck.Id, 1, 0), (await Rows()).Select(r => (r.CollectionId, r.Quantity, r.QuantityFoil)).Single());
    }

    private async Task<CollectionCard> Stored(string oracleId, string? scryfallId, int nonfoil, int foil, int etched)
    {
        var row = new CollectionCard(_collection.Id, oracleId, scryfallId, nonfoil, foil, null, "main") { QuantityEtched = etched };
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return row;
    }

    [Fact]
    public async Task Updating_to_a_foil_copy_of_a_nonfoil_only_printing_is_refused_and_the_row_is_unchanged()
    {
        var row = await Stored(WastesOracle, WastesCmm, 1, 0, 0);

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => Service().UpdateCollectionCardAsync(_collection.Id, row.Id, Owner,
            new UpdateCollectionCardRequest(Quantity: 1, QuantityFoil: 1)));

        Assert.Equal("This printing doesn't come in foil.", refused.Message);
        Assert.Equal((1, 0, 0), (await Rows()).Select(r => (r.Quantity, r.QuantityFoil, r.QuantityEtched)).Single());
    }

    // Rows saved before this check, holding finishes their printing was never made in: an edit
    // that does not raise those counts keeps them. Wastes CMM is nonfoil only, Sol Ring PFDN foil only.
    [Theory]
    [InlineData(WastesOracle, WastesCmm, 1, 1, 2, 3, 1)]
    [InlineData(SolRingOracle, SolRingPfdn, 1, 1, 0, 1, 2)]
    public async Task Counts_a_row_already_holds_are_left_alone_when_another_finish_changes(
        string oracleId, string scryfallId, int nonfoil, int foil, int etched, int newNonfoil, int newFoil)
    {
        var row = await Stored(oracleId, scryfallId, nonfoil, foil, etched);

        await Service().UpdateCollectionCardAsync(_collection.Id, row.Id, Owner, new UpdateCollectionCardRequest(Quantity: newNonfoil, QuantityFoil: newFoil));

        Assert.Equal((newNonfoil, newFoil, etched), (await Rows()).Select(r => (r.Quantity, r.QuantityFoil, r.QuantityEtched)).Single());
    }

    [Fact]
    public async Task Moving_an_unpinned_row_onto_a_printing_without_its_finish_is_refused()
    {
        var row = await Stored(OmoOracle, null, 1, 0, 0);

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => Service().UpdateCollectionCardAsync(_collection.Id, row.Id, Owner,
            new UpdateCollectionCardRequest(Quantity: 1, QuantityFoil: 0, ScryfallId: OmoM3c)));

        Assert.Equal("This printing doesn't come in nonfoil.", refused.Message);
        Assert.Null((await Rows()).Single().ScryfallId);
    }

    // Moving to another printing checks every finish the row will hold against the new printing,
    // including counts the edit does not change. Shuffled has all three; Glossy is foil only, NoData nonfoil only.
    [Theory]
    [InlineData(1, 0, 0, Glossy, "nonfoil")]
    [InlineData(0, 1, 0, NoData, "foil")]
    [InlineData(0, 0, 1, Glossy, "etched")]
    public async Task Moving_a_row_to_another_printing_is_refused_when_that_printing_lacks_a_finish_the_row_holds(
        int nonfoil, int foil, int etched, string target, string missing)
    {
        var row = await Stored(MadeUpOracle, Shuffled, nonfoil, foil, etched);

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => Service().UpdateCollectionCardAsync(_collection.Id, row.Id, Owner,
            new UpdateCollectionCardRequest(Quantity: nonfoil, QuantityFoil: foil, ScryfallId: target)));

        Assert.Equal($"This printing doesn't come in {missing}.", refused.Message);
        Assert.Equal(Shuffled, (await Rows()).Single().ScryfallId);
    }

    // No printing, or one the catalogue cannot read: nothing to check against, so the copies are saved.
    [Theory]
    [InlineData(null)]
    [InlineData(NotInCatalogue)]
    public async Task An_add_without_a_known_printing_is_not_checked(string? scryfallId)
    {
        await Service().AddCardToCollectionAsync(_collection.Id, Owner, new AddCardToCollectionRequest(SolRingOracle, scryfallId, Quantity: 0, QuantityEtched: 1));

        Assert.Equal(1, (await Rows()).Single().QuantityEtched);
    }
}

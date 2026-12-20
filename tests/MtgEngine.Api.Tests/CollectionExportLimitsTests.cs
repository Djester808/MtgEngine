using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// What each export preset changes or leaves out of this collection (#329): the server counts the
/// affected copies, so the export dialog can warn before the file is made.
/// </summary>
public sealed class CollectionExportLimitsTests
{
    private readonly List<CollectionCardDto> _cards = [];
    private readonly Dictionary<Guid, CollectionCard> _metadata = [];

    private CollectionCard Add(string? scryfallId = "printing", string language = "en", int quantity = 0, int foil = 0, int etched = 0, string board = "main")
    {
        var row = new CollectionCard { ScryfallId = scryfallId, OracleId = "oracle-" + _cards.Count, Quantity = quantity, QuantityFoil = foil, QuantityEtched = etched, Language = language, Board = board, Condition = "NM" };
        _metadata[row.Id] = row;
        _cards.Add(new CollectionCardDto
        {
            Id = row.Id,
            ScryfallId = scryfallId,
            OracleId = row.OracleId,
            Quantity = quantity,
            QuantityFoil = foil,
            QuantityEtched = etched,
            CardDetails = new CardDto { Name = "Card " + _cards.Count, SetCode = "clb", CollectorNumber = "1" },
        });
        return row;
    }

    private Dictionary<string, CollectionExportPresetLimitsDto> Limits() =>
        CollectionExportService.Limits(new CollectionDetailDto { Cards = [.. _cards] }, _metadata).Presets.ToDictionary(p => p.Format);

    [Fact]
    public void Etched_copies_warn_only_for_tcgplayer_with_their_count()
    {
        Add(quantity: 1, etched: 2);
        Add(etched: 1);

        var limits = Limits();

        Assert.Equal(["3 etched cards will be marked Foil."], limits["tcgplayer"].Warnings);
        Assert.Empty(limits["manabox"].Warnings);
        Assert.Empty(limits["moxfield"].Warnings);
        Assert.Empty(limits["archidekt"].Warnings);
    }

    [Fact]
    public void One_etched_copy_is_named_in_the_singular()
    {
        Add(etched: 1);

        Assert.Equal(["1 etched card will be marked Foil."], Limits()["tcgplayer"].Warnings);
    }

    [Fact]
    public void One_copy_with_a_storage_location_is_named_in_the_singular()
    {
        Add(quantity: 1).StorageLocationId = Guid.NewGuid();

        foreach (var preset in CollectionExportPresets.Names)
            Assert.Equal(["Storage location on 1 card will not be included."], Limits()[preset].Warnings);
    }

    [Fact]
    public void A_storage_location_warns_for_every_preset_once_per_copy()
    {
        Add(quantity: 2, foil: 1).StorageLocationId = Guid.NewGuid();

        foreach (var preset in CollectionExportPresets.Names)
            Assert.Equal(["Storage locations on 3 cards will not be included."], Limits()[preset].Warnings);
    }

    [Fact]
    public void Notes_tags_and_purchase_prices_warn_for_every_preset()
    {
        var row = Add(quantity: 2, foil: 1);
        row.Notes = "from a trade";
        row.TagsJson = "[\"trade\"]";
        row.PurchasePrice = 1.5m;
        // A finish with its own details still carries the card note: the note belongs to the row.
        CollectionFinishData.Write(row, "foil", new CollectionFinishMetadata("NM", null, null, [], null));

        foreach (var preset in CollectionExportPresets.Names)
            Assert.Equal(["Notes on 3 cards will not be included.", "Tags on 2 cards will not be included.", "Purchase prices on 2 cards will not be included."], Limits()[preset].Warnings);
    }

    [Fact]
    public void Undocumented_languages_warn_with_the_apps_name_and_sourced_ones_do_not()
    {
        Add(language: "qya", quantity: 1, foil: 1);
        Add(language: "ph", quantity: 1);
        Add(language: "ja", quantity: 4);
        Add(language: "zht", quantity: 4);

        var limits = Limits();

        Assert.Equal(["3 cards are in languages Moxfield may not accept."], limits["moxfield"].Warnings);
        Assert.Equal(["3 cards are in languages TCGplayer may not accept."], limits["tcgplayer"].Warnings);
        Assert.Equal(["3 cards are in languages ManaBox may not accept."], limits["manabox"].Warnings);
        Assert.Equal(["3 cards are in languages Archidekt may not accept."], limits["archidekt"].Warnings);
    }

    [Fact]
    public void One_card_in_an_undocumented_language_is_named_in_the_singular()
    {
        Add(language: "tlh", quantity: 1);

        Assert.Equal(["1 card is in a language ManaBox may not accept."], Limits()["manabox"].Warnings);
    }

    [Fact]
    public void Unpinned_copies_and_other_boards_warn_with_their_counts()
    {
        Add(scryfallId: null, quantity: 2);
        Add(quantity: 1, board: "side");

        Assert.Equal(["2 cards have no chosen printing and will be matched by name only.", "1 card not on the main board will lose its board."], Limits()["archidekt"].Warnings);
    }

    [Fact]
    public void One_copy_reads_in_the_singular_and_two_on_other_boards_in_the_plural()
    {
        var row = Add(scryfallId: null, quantity: 1);
        row.Notes = "signed";
        row.TagsJson = "[\"trade\"]";
        row.PurchasePrice = 2m;
        Add(quantity: 2, board: "side");

        Assert.Equal(
            ["1 card has no chosen printing and will be matched by name only.", "Notes on 1 card will not be included.", "Tags on 1 card will not be included.",
                "Purchase price on 1 card will not be included.", "2 cards not on the main board will lose their board."],
            Limits()["moxfield"].Warnings);
    }

    [Fact]
    public void A_collection_nothing_is_lost_from_gives_no_warnings()
    {
        Add(quantity: 3, language: "de");

        Assert.All(Limits().Values, preset => Assert.Empty(preset.Warnings));
    }

    [Fact]
    public void Foil_copies_warn_only_for_mass_entry()
    {
        Add(quantity: 3, foil: 1, language: "de");

        var limits = Limits();

        Assert.Equal(["1 foil card will be written without its finish. Imported back here, it counts as nonfoil."],
            limits[CollectionExportPresets.MassEntry].Warnings);
        Assert.All(CollectionExportPresets.Names, preset => Assert.Empty(limits[preset].Warnings));
    }

    // The Mass Entry warning names only the finishes this collection holds (#412): a foil-only
    // collection must not be told about etched copies, nor an etched-only one about foil.
    [Theory]
    [InlineData(2, 0, "2 foil cards will be written without their finish. Imported back here, they count as nonfoil.")]
    [InlineData(0, 1, "1 etched card will be written without its finish. Imported back here, it counts as nonfoil.")]
    [InlineData(0, 4, "4 etched cards will be written without their finish. Imported back here, they count as nonfoil.")]
    [InlineData(1, 1, "1 foil and 1 etched cards will be written without their finish. Imported back here, they count as nonfoil.")]
    public void Mass_entry_names_only_the_finishes_the_collection_holds(int foil, int etched, string warning)
    {
        Add(quantity: 5, foil: foil);
        Add(etched: etched);

        Assert.Equal([warning], Limits()[CollectionExportPresets.MassEntry].Warnings);
    }

    [Fact]
    public void Mass_entry_counts_foil_and_etched_copies_and_the_owned_details_but_not_board_or_language()
    {
        Add(quantity: 1, foil: 2, etched: 3, board: "side", language: "he");
        var noted = Add(scryfallId: null, quantity: 4);
        noted.Notes = "keep";

        Assert.Equal(
        [
            "2 foil and 3 etched cards will be written without their finish. Imported back here, they count as nonfoil.",
            "4 cards have no chosen printing and will be matched by name only.",
            "Notes on 4 cards will not be included.",
        ], Limits()[CollectionExportPresets.MassEntry].Warnings);
    }

    [Fact]
    public void Fixed_limits_are_listed_per_preset_whatever_the_collection_holds()
    {
        var limits = Limits();

        Assert.Equal([.. CollectionExportPresets.Names, CollectionExportPresets.MassEntry], limits.Keys);
        const string always = "Added dates and prices at the time of adding are not included.";
        const string noScryfallId = "No Scryfall ID: each printing is matched by set code and collector number.";
        Assert.Equal([always], limits["manabox"].Fixed);
        Assert.Equal([always], limits["archidekt"].Fixed);
        Assert.Equal([always, noScryfallId], limits["moxfield"].Fixed);
        Assert.Equal([always, noScryfallId, "The card name is written in Name. Whether TCGplayer's import reads it there is unverified."], limits["tcgplayer"].Fixed);
        Assert.Equal([always, noScryfallId, "Language, condition and board are not included."], limits[CollectionExportPresets.MassEntry].Fixed);
    }

    private sealed class Lookup : StubScryfallService;

    [Fact]
    public async Task Limits_are_owner_only_and_refuse_decks()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new Collection("owner", "Binder");
        var deck = new Collection("owner", "Deck", isDeck: true);
        db.Collections.AddRange(collection, deck);
        await db.SaveChangesAsync();
        var service = new CollectionExportService(new CollectionService(db, new Lookup(), new CardHistoryService(db)), db);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.LimitsAsync(collection.Id, "stranger", default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.LimitsAsync(deck.Id, "owner", default));
        var limits = await service.LimitsAsync(collection.Id, "owner", default);
        Assert.All(limits.Presets, preset => Assert.Empty(preset.Warnings));
    }

    [Fact]
    public async Task Limits_refuse_a_foreign_collection_with_the_fixed_detail()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new Collection("owner", "Binder");
        db.Collections.Add(collection);
        await db.SaveChangesAsync();
        var service = new CollectionExportService(new CollectionService(db, new Lookup(), new CardHistoryService(db)), db);

        var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.LimitsAsync(collection.Id, "stranger", default));

        Assert.Equal("Collection not found.", error.Message);
    }

    [Fact]
    public async Task Limits_count_from_the_rows_without_looking_up_a_card()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new Collection("owner", "Binder");
        db.Collections.Add(collection);
        db.CollectionCards.AddRange(
            new CollectionCard { CollectionId = collection.Id, OracleId = "o1", ScryfallId = "p1", Quantity = 1, QuantityFoil = 2, QuantityEtched = 3, Language = "qya", Board = "side", Notes = "n", PurchasePrice = 5m, TagsJson = "[\"t\"]" },
            new CollectionCard { CollectionId = collection.Id, OracleId = "o2", ScryfallId = null, Quantity = 4 });
        db.CollectionCards.Add(new CollectionCard { CollectionId = collection.Id, OracleId = "o3", ScryfallId = "p3", Quantity = 2, QuantityFoil = 1, Notes = "card note" });
        await db.SaveChangesAsync();
        // Lookup throws on every call, so any card resolution fails the test.
        var service = new CollectionExportService(new CollectionService(db, new Lookup(), new CardHistoryService(db)), db);

        var limits = (await service.LimitsAsync(collection.Id, "owner", default)).Presets.ToDictionary(p => p.Format);

        Assert.Equal(
            ["3 etched cards will be marked Foil.", "6 cards are in languages TCGplayer may not accept.", "4 cards have no chosen printing and will be matched by name only.",
                "Notes on 9 cards will not be included.", "Tags on 6 cards will not be included.", "Purchase prices on 6 cards will not be included.", "6 cards not on the main board will lose their board."],
            limits["tcgplayer"].Warnings);
        Assert.DoesNotContain(limits["manabox"].Warnings, w => w.Contains("etched", StringComparison.Ordinal));
    }
}

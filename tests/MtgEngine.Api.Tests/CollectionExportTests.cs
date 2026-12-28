using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
namespace MtgEngine.Api.Tests;

public sealed class CollectionExportTests
{
    [Fact]
    public void ExportEndsEachRowWithTheStorageLocationNameInBothFormats()
    {
        var shelf = Guid.NewGuid();
        var row = new CollectionCard { ScryfallId = "printing", OracleId = "oracle", Quantity = 1, StorageLocationId = shelf };
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = row.OracleId, Quantity = 1, CardDetails = new CardDto { Name = "Card" } }] };
        var metadata = new Dictionary<Guid, CollectionCard> { { row.Id, row } };
        var names = new Dictionary<Guid, string> { [shelf] = "Shelf, top" };

        var lines = CollectionExportService.Format(collection, metadata, "csv", names).Content.Split("\r\n");
        var text = CollectionExportService.Format(collection, metadata, "text", names).Content;

        Assert.EndsWith(",priceUsdEtchedAtAddCents,location", lines[0]);
        Assert.EndsWith(",\"Shelf, top\"", lines[1]);
        Assert.EndsWith(" | location=Shelf, top\r\n", text);
        // A row with no location, or one the owner no longer has, leaves the cell empty.
        Assert.EndsWith(",\"\"", CollectionExportService.Format(collection, metadata, "csv").Content.Split("\r\n")[1]);
        Assert.EndsWith(",\"\"", CollectionExportService.Format(collection, metadata, "csv", new Dictionary<Guid, string>()).Content.Split("\r\n")[1]);
    }

    [Fact]
    public void ExportIncludesLegacyMetadataAndCentColumns()
    {
        var row = new CollectionCard { ScryfallId = "printing", OracleId = "oracle", Quantity = 1, Board = "side", Language = "ja", PurchasePrice = 1.25m, Notes = "copy notes" };
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = row.OracleId, Quantity = 1, CardDetails = new CardDto { Name = "Card", CollectorNumber = "42a" } }] };
        var metadata = new Dictionary<Guid, CollectionCard> { { row.Id, row } };
        var csv = CollectionExportService.Format(collection, metadata, "csv").Content;
        Assert.Contains("unpinned", csv);
        Assert.Contains("collectorNumber", csv);
        Assert.Contains("purchasePriceCents", csv);
        Assert.Contains("priceUsdAtAddCents", csv);
        Assert.Contains("\"42a\"", csv);
        Assert.Contains("\"125\"", csv);
        var text = CollectionExportService.Format(collection, metadata, "text").Content;
        Assert.Contains("language=ja", text);
        Assert.Contains("board=side", text);
        Assert.Contains("purchasePriceCents=125", text);
        Assert.Contains("notes=copy notes", text);
    }
    [Fact]
    public void EtchedExportUsesItsOwnDetailsAndLeavesUnpinnedSetUnspecified()
    {
        var row = new CollectionCard { OracleId = "o", Quantity = 1, QuantityEtched = 2, Condition = "NM", PurchasePrice = 1m };
        CollectionFinishData.Write(row, "etched", new CollectionFinishMetadata("LP", 4m, "USD", ["Etched tag"]));
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, OracleId = "o", Quantity = 1, QuantityEtched = 2, CardDetails = new CardDto { Name = "Card", SetCode = "DEFAULT", CollectorNumber = "42" } }] };
        var csv = CollectionExportService.Format(collection, new Dictionary<Guid, CollectionCard> { { row.Id, row } }, "csv").Content;
        Assert.Contains("\"2\",\"etched\",\"en\",\"main\",\"LP\",\"400\"", csv);
        Assert.Contains("Etched tag", csv);
        Assert.DoesNotContain("DEFAULT", csv);
        Assert.Contains("*E*", CollectionExportService.Format(collection, new Dictionary<Guid, CollectionCard> { { row.Id, row } }, "text").Content);
    }
    [Fact]
    public void Every_finish_exports_the_card_note_and_never_a_stale_per_finish_note()
    {
        var row = new CollectionCard { OracleId = "o", Quantity = 1, QuantityFoil = 1, Notes = "the one note", FinishMetadataJson = """{"foil":{"Notes":"stale finish note"}}""" };
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, OracleId = "o", Quantity = 1, QuantityFoil = 1, CardDetails = new CardDto { Name = "Card" } }] };
        var metadata = new Dictionary<Guid, CollectionCard> { { row.Id, row } };
        var text = CollectionExportService.Format(collection, metadata, "text").Content;
        Assert.Equal(2, text.Split("notes=the one note").Length - 1);
        Assert.DoesNotContain("stale finish note", text);
        Assert.DoesNotContain("stale finish note", CollectionExportService.Format(collection, metadata, "csv").Content);
    }
    private sealed class Lookup : StubScryfallService;
    [Fact]
    public void Export_preserves_finishes_private_metadata_csv_escaping_and_unspecified_printings()
    {
        var row = new CollectionCard { Quantity = 2, QuantityFoil = 1, OracleId = "oracle", Language = "ja", Condition = "LP", PurchasePrice = 1.25m, PurchaseCurrency = "EUR", TagsJson = "[\"trade\"]", Notes = "=HYPERLINK(\"unsafe\")\nsecond line" };
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, Quantity = 2, QuantityFoil = 1, OracleId = "oracle", CardDetails = new CardDto { Name = "Card, \"quoted\"", SetCode = "SET" } }] };
        var metadata = new Dictionary<Guid, CollectionCard> { { row.Id, row } };
        var csv = CollectionExportService.Format(collection, metadata, "csv");
        Assert.Contains("\"Card, \"\"quoted\"\"\"", csv.Content);
        Assert.Contains("\"2\",\"nonfoil\",\"ja\",\"main\",\"LP\",\"125\",\"EUR\"", csv.Content);
        Assert.Contains("\"1\",\"foil\"", csv.Content);
        Assert.Contains("'=HYPERLINK", csv.Content);
        Assert.Contains("trade", csv.Content);
        var text = CollectionExportService.Format(collection, metadata, "text");
        Assert.Contains("2 Card, \"quoted\"", text.Content);
        Assert.Contains("1 Card, \"quoted\" *F*", text.Content);
        Assert.Contains("notes==HYPERLINK", text.Content);
        Assert.DoesNotContain("NaN", csv.Content);
    }
    [Fact]
    public async Task Export_refuses_other_owners_decks_and_invalid_formats_and_handles_empty_collection()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new Collection("owner", "Empty");
        var deck = new Collection("owner", "Deck", isDeck: true);
        db.Collections.AddRange(collection, deck);
        await db.SaveChangesAsync();
        var service = new CollectionExportService(new Lookup(), db);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.ExportAsync(collection.Id, "stranger", "csv", default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.ExportAsync(deck.Id, "owner", "csv", default));
        await Assert.ThrowsAsync<InvalidRequestException>(() => service.ExportAsync(collection.Id, "owner", "html", default));
        var result = await service.ExportAsync(collection.Id, "owner", "csv", default);
        Assert.StartsWith("scryfallId,", result.Content);
        Assert.Equal("", (await service.ExportAsync(collection.Id, "owner", "text", default)).Content);
    }

    private sealed class Printings : StubScryfallService
    {
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = "oracle-" + scryfallId, Name = scryfallId == "p3" ? "Arcane Signet" : "Sol Ring" });
    }

    // The rows come from an unordered query, so the file's order must not depend on how the database returns them.
    [Theory]
    [InlineData("text", "scryfallId=")]
    [InlineData("manabox", "")]
    public async Task Export_orders_rows_by_name_then_row_id_whatever_order_the_database_returns(string format, string before)
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        var collection = new Collection("owner", "Binder");
        db.Collections.Add(collection);
        CollectionCard Row(string printing, int id) => new(collection.Id, "oracle-" + printing, printing, quantity: 1) { Id = new Guid(id, 0, 0, new byte[8]) };
        db.CollectionCards.AddRange(Row("p1", 2), Row("p2", 1), Row("p3", 3));
        await db.SaveChangesAsync();

        var file = await new CollectionExportService(new Printings(), db).ExportAsync(collection.Id, "owner", format, default);

        var lines = file.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var printed = lines.TakeLast(3).Select(l => new[] { "p1", "p2", "p3" }.Single(p => l.Contains(before + p, StringComparison.Ordinal)));
        Assert.Equal(["p3", "p2", "p1"], printed);
    }
}

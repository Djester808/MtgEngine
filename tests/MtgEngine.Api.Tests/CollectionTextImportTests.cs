using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Text lists in the collection import (#322): the app's plain-text export and TCGplayer Mass Entry
/// each read back through the preview, and a line the import cannot use shows as invalid there.
/// </summary>
public sealed class CollectionTextImportTests : IAsyncLifetime, IDisposable
{
    private const string Owner = "owner";
    private const string Tutor = "77be13ed-5ef5-4452-a16f-ccd3599d8555";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private MtgEngineDbContext _db = null!;
    private CollectionImportService _importer = null!;
    private Guid _collection;

    public async Task InitializeAsync()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        var collection = new Collection(Owner, "Binder");
        _db.Collections.Add(collection);
        await _db.SaveChangesAsync();
        _collection = collection.Id;
        _importer = new CollectionImportService(_db, ImportCatalog.Samples(), new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    public void Dispose() => _connection.Dispose();

    private Task<CollectionImportPreviewDto> PreviewAsync(string text, string? source = null)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, source, default);
    }

    // Two finishes of one row, etched, The List, three non-English languages and an unpinned row.
    private static (CollectionDetailDto Collection, Dictionary<Guid, CollectionCard> Metadata) Sample()
    {
        var cards = new List<CollectionCardDto>();
        var metadata = new Dictionary<Guid, CollectionCard>();
        void Add(string? scryfallId, string name, string setCode, string number, string language, string? condition, int quantity = 0, int foil = 0, int etched = 0)
        {
            var row = new CollectionCard { ScryfallId = scryfallId, OracleId = "o-" + name, Quantity = quantity, QuantityFoil = foil, QuantityEtched = etched, Language = language, Condition = condition };
            if (etched > 0)
                CollectionFinishData.Write(row, "etched", new CollectionFinishMetadata(condition, null, null, [], null));
            metadata[row.Id] = row;
            cards.Add(new CollectionCardDto
            {
                Id = row.Id,
                ScryfallId = scryfallId,
                OracleId = row.OracleId,
                Quantity = quantity,
                QuantityFoil = foil,
                QuantityEtched = etched,
                CardDetails = new CardDto { Name = name, SetCode = setCode, CollectorNumber = number },
            });
        }
        Add(ImportCatalog.Bolt, "Lightning Bolt", "clb", "187", "en", "NM", quantity: 2, foil: 1);
        Add(Tutor, "Demonic Tutor", "plst", "DDC-49", "en", "MP", etched: 1);
        Add(ImportCatalog.Id(82), "Counterspell", "lea", "54", "ja", "HP", quantity: 3);
        Add(ImportCatalog.Id(91), "Sol Ring", "cmr", "472", "zhs", "DMG", foil: 4);
        Add(ImportCatalog.Id(121), "Abuelo's Awakening", "lci", "1", "ko", "NM", quantity: 1);
        Add(null, "Abandon the Post", "mid", "127", "de", "LP", quantity: 5);
        return (new CollectionDetailDto { Cards = [.. cards] }, metadata);
    }

    private static string[] Actual(CollectionImportPreviewDto preview) =>
        [.. preview.Rows.Select(r => $"{r.Match?.ScryfallId ?? r.Status} {r.Finish} x{r.Quantity} {r.Language} {r.Condition}")];

    [Fact]
    public async Task Text_export_imports_back_to_the_same_printing_finish_quantity_language_and_condition()
    {
        var (collection, metadata) = Sample();
        var file = CollectionExportService.Format(collection, metadata, "text");

        var preview = await PreviewAsync(file.Content);

        Assert.Equal((CollectionTextList.Source, 7, 0), (preview.Source, preview.Matched, preview.Invalid));
        Assert.Equal(
        [
            $"{ImportCatalog.Id(61)} nonfoil x5 de LP",
            $"{ImportCatalog.Id(121)} nonfoil x1 ko NM",
            $"{ImportCatalog.Id(82)} nonfoil x3 ja HP",
            $"{Tutor} etched x1 en MP",
            $"{ImportCatalog.Bolt} nonfoil x2 en NM",
            $"{ImportCatalog.Bolt} foil x1 en NM",
            $"{ImportCatalog.Id(91)} foil x4 zhs DMG",
        ], Actual(preview));
    }

    [Fact]
    public async Task Text_export_commits_back_with_board_purchase_price_currency_tags_and_a_note_that_holds_a_bar()
    {
        var (collection, metadata) = Sample();
        var bolt = metadata.Values.Single(r => r.ScryfallId == ImportCatalog.Bolt);
        bolt.Board = "side";
        bolt.Notes = "from a trade | keep";
        CollectionFinishData.Write(bolt, "nonfoil", new CollectionFinishMetadata("NM", 1.25m, "USD", ["burn", "deck"], null));
        var file = CollectionExportService.Format(collection, metadata, "text");

        var row = (await PreviewAsync(file.Content)).Rows.Single(r => r.Match?.ScryfallId == ImportCatalog.Bolt && r.Finish == "nonfoil");

        Assert.Equal(("side", 1.25m, "USD", "burn;deck", "from a trade | keep"),
            (row.Board, row.PurchasePrice, row.Currency, string.Join(";", row.Tags ?? []), row.Notes));
    }

    [Fact]
    public async Task Mass_entry_export_imports_back_to_the_same_printing_and_quantity_as_nonfoil()
    {
        var (collection, metadata) = Sample();
        var file = CollectionExportService.Format(collection, metadata, CollectionExportPresets.MassEntry);
        Assert.Equal(("text/plain; charset=utf-8", "collection-tcgplayer-mass-entry.txt"), (file.ContentType, file.FileName));
        Assert.Contains("1 Demonic Tutor [PLST] DDC-49\r\n", file.Content, StringComparison.Ordinal);
        Assert.Contains("5 Abandon the Post\r\n", file.Content, StringComparison.Ordinal);

        var preview = await PreviewAsync(file.Content);

        Assert.Equal((CollectionTextList.Source, 7, 0), (preview.Source, preview.Matched, preview.Invalid));
        Assert.Equal(
        [
            $"{ImportCatalog.Id(61)} nonfoil x5 en ",
            $"{ImportCatalog.Id(121)} nonfoil x1 en ",
            $"{ImportCatalog.Id(82)} nonfoil x3 en ",
            $"{Tutor} nonfoil x1 en ",
            $"{ImportCatalog.Bolt} nonfoil x2 en ",
            $"{ImportCatalog.Bolt} nonfoil x1 en ",
            $"{ImportCatalog.Id(91)} nonfoil x4 en ",
        ], Actual(preview));
    }

    [Fact]
    public async Task Mass_entry_line_with_no_set_or_number_previews_as_ambiguous_with_every_printing()
    {
        var preview = await PreviewAsync("4 Lightning Bolt\n");

        var bolt = Assert.Single(preview.Rows);
        Assert.Equal(("ambiguous", "Choose which printing.", 4), (bolt.Status, bolt.Reason, bolt.Quantity));
        Assert.Equal(["187", "401", "149"], bolt.Candidates.Select(c => c.CollectorNumber));
    }

    [Theory]
    [InlineData("2 Lightning Bolt [M11] 149", "m11#149 nonfoil x2")]
    [InlineData("2x Lightning Bolt (CLB) 401 *F*", "clb#401 foil x2")]
    [InlineData("1 Demonic Tutor (CMM) 509 *E*", "cmm#509 etched x1")]
    public async Task Deck_and_mass_entry_lines_match_their_printing_and_finish(string line, string expected)
    {
        var row = Assert.Single((await PreviewAsync(line)).Rows);

        Assert.Equal("matched", row.Status);
        Assert.Equal(expected, $"{row.Match!.SetCode}#{row.Match.CollectorNumber} {row.Finish} x{row.Quantity}");
    }

    [Fact]
    public async Task Lines_the_import_cannot_use_show_as_invalid_in_the_preview_beside_the_lines_it_can()
    {
        var preview = await PreviewAsync(string.Join('\n',
            "// my binder",
            "Sideboard",
            "1 Sol Ring",
            "0 Lightning Bolt",
            "1 Counterspell | colour=blue",
            "1 Counterspell | language=xx",
            "1 Counterspell | finish=shiny",
            "99999999999 Sol Ring",
            ""));

        Assert.Equal((1, 5), (preview.Matched, preview.Invalid));
        Assert.Equal(
        [
            "3 matched ",
            "4 invalid The quantity must be a whole number from 1 to 9,999.",
            "5 invalid The line has a field this app does not read.",
            "6 invalid The language is not one this app knows.",
            "7 invalid The finish is not normal, foil or etched.",
            "8 invalid The quantity must be a whole number from 1 to 9,999.",
        ], preview.Rows.Select(r => $"{r.Line} {r.Status} {r.Reason}"));
    }

    [Fact]
    public async Task A_text_list_named_as_its_source_is_read_as_text_even_without_a_count()
    {
        var preview = await PreviewAsync("Sol Ring\n", CollectionTextList.Source);

        Assert.Equal((CollectionTextList.Source, 1, 1), (preview.Source, preview.Matched, preview.Rows[0].Quantity));
    }

    [Fact]
    public async Task A_list_with_no_card_lines_is_refused()
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync("// nothing\nDeck\n", CollectionTextList.Source));

        Assert.Equal("The list has no card lines.", error.Message);
    }

    [Fact]
    public async Task A_list_longer_than_the_row_cap_is_refused()
    {
        var text = string.Concat(Enumerable.Repeat("1 Sol Ring\n", CollectionImportLimits.MaxRows + 1));

        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync(text));

        Assert.StartsWith("A file can have at most 5,000 card rows.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_list_at_the_row_cap_is_read()
    {
        var text = string.Concat(Enumerable.Repeat("1 Sol Ring\n", CollectionImportLimits.MaxRows));

        var preview = await PreviewAsync(text);

        Assert.Equal(CollectionImportLimits.MaxRows, preview.Matched);
    }

    [Fact]
    public async Task A_body_longer_than_its_declared_length_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('1', (int)CollectionImportLimits.MaxFileBytes + 1));

        await Assert.ThrowsAsync<ContentTooLargeException>(() =>
            _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), 10, CollectionTextList.Source, default));
    }
}

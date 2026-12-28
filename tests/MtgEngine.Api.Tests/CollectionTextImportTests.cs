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
        CollectionFinishData.Write(bolt, "nonfoil", new CollectionFinishMetadata("NM", 1.25m, "USD", ["burn", "deck | edh"], null));
        var file = CollectionExportService.Format(collection, metadata, "text");

        var row = (await PreviewAsync(file.Content)).Rows.Single(r => r.Match?.ScryfallId == ImportCatalog.Bolt && r.Finish == "nonfoil");

        Assert.Equal(("side", 1.25m, "USD", "burn;deck | edh", "from a trade | keep"),
            (row.Board, row.PurchasePrice, row.Currency, string.Join(";", row.Tags ?? []), row.Notes));
    }

    [Fact]
    public async Task A_list_with_a_byte_order_mark_is_still_told_as_text()
    {
        var preview = await PreviewAsync("﻿1 Sol Ring\n");

        Assert.Equal((CollectionTextList.Source, 1), (preview.Source, preview.Matched));
    }

    [Fact]
    public async Task A_body_of_exactly_the_size_cap_is_read()
    {
        var line = "1 Sol Ring\n";
        var text = string.Concat(Enumerable.Repeat(line, (int)CollectionImportLimits.MaxFileBytes / line.Length));
        text += new string(' ', (int)CollectionImportLimits.MaxFileBytes - text.Length);

        // Read whole, so the row cap answers, not the size cap.
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync(text));

        Assert.StartsWith("A file can have at most 5,000 card rows.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_detection_needs_a_count_then_a_space_on_the_first_card_line()
    {
        Assert.True(CollectionTextList.LooksLikeText("// list\n\nDeck\n4 Sol Ring"));
        Assert.True(CollectionTextList.LooksLikeText("4x Sol Ring"));
        Assert.True(CollectionTextList.LooksLikeText("12\tSol Ring"));
        Assert.False(CollectionTextList.LooksLikeText("Count,Name"));
        Assert.False(CollectionTextList.LooksLikeText("44"));
        Assert.False(CollectionTextList.LooksLikeText("4x"));
        Assert.False(CollectionTextList.LooksLikeText("4Sol Ring"));
        Assert.False(CollectionTextList.LooksLikeText("x Sol Ring"));
        Assert.False(CollectionTextList.LooksLikeText("// only a comment\n"));
    }

    [Fact]
    public void Reading_stops_one_line_past_the_cap_and_honours_cancellation()
    {
        Assert.Equal(2, CollectionTextList.Read("1 A\n1 B\n1 C\n1 D", 1, default).Count);
        Assert.Throws<OperationCanceledException>(() => CollectionTextList.Read("1 A", 1, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Mass_entry_writes_one_line_per_printing_and_leaves_a_missing_number_off()
    {
        var text = CollectionExportPresets.WriteMassEntry(
        [
            new("Lightning\nBolt", "clb", "187", null, 2, "foil", "en", null),
            new("Sol Ring", "cmr", "", null, 1, "nonfoil", "en", null),
            new("Counterspell", null, "54", null, 3, "nonfoil", "en", null),
            new("Lightning\nBolt", "CLB", "187", null, 4, "nonfoil", "ja", null),
            new("Counterspell", null, null, null, 1, "etched", "en", null),
            new("Lightning Bolt", "clb", "401", null, 1, "nonfoil", "en", null),
        ]);

        Assert.Equal("6 Lightning Bolt [CLB] 187\r\n1 Sol Ring [CMR]\r\n4 Counterspell\r\n1 Lightning Bolt [CLB] 401\r\n", text);
    }

    [Fact]
    public async Task Mass_entry_round_trip_of_foil_copies_is_one_nonfoil_line_the_preview_and_limits_warn_about()
    {
        // 4 nonfoil and 2 foil of one printing. Mass Entry has no finish, so the file says 6 copies.
        var line = new CollectionImportLine(ImportCatalog.Id(52), "en", "nonfoil", 4);
        await CommitAsync(line, line with { Finish = "foil", Quantity = 2 });
        var (collection, metadata) = await LoadAsync();

        var file = CollectionExportService.Format(collection, metadata, CollectionExportPresets.MassEntry);
        var limits = CollectionExportService.Limits(collection, metadata).Presets.Single(p => p.Format == CollectionExportPresets.MassEntry);
        var row = Assert.Single((await PreviewAsync(file.Content)).Rows);

        Assert.Equal("6 Lightning Bolt [M11] 149\r\n", file.Content);
        Assert.Equal(["2 foil cards will be written without their finish. Imported back here, they count as nonfoil when the printing has it."], limits.Warnings);
        // The reason is spelled out: it says "regular", the client's word for nonfoil (#633).
        Assert.Equal(("matched", "nonfoil", 6, "Finish not given; counted as regular."), (row.Status, row.Finish, row.Quantity, row.Reason));

        // Committed into the same collection, nonfoil is set to 6 and foil is left alone: 8 copies.
        // That is the warned behaviour; the file cannot say which 2 were foil.
        await CommitAsync(new CollectionImportLine(row.Match!.ScryfallId, row.Language, row.Finish, row.Quantity));
        var bolt = await _db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal((6, 2), (bolt.Quantity, bolt.QuantityFoil));
    }

    [Fact]
    public async Task A_line_that_names_its_finish_carries_no_finish_note()
    {
        var preview = await PreviewAsync("1 Sol Ring | finish=nonfoil\n1 Sol Ring *F*\n1 Sol Ring *F* | finish=foil\n1 Sol Ring\n");

        Assert.Equal([null, null, null, CollectionTextList.NoFinish], preview.Rows.Select(r => r.Reason));
    }

    [Fact]
    public async Task A_note_alone_or_tags_alone_run_to_the_end_of_the_line_and_tags_before_a_note_are_refused()
    {
        var preview = await PreviewAsync("1 Sol Ring | notes=x | board=side\n1 Sol Ring | tags=a | board=side\n1 Sol Ring | tags=a | notes=b\n");

        Assert.Equal(
        [
            "matched main x | board=side ",
            "matched main  a | board=side",
            "invalid main  ",
        ], preview.Rows.Select(r => $"{r.Status} {r.Board} {r.Notes} {string.Join(";", r.Tags ?? [])}"));
        Assert.Equal("The line has a field this app does not read.", preview.Rows[2].Reason);
    }

    [Fact]
    public async Task A_note_or_tag_that_holds_a_field_is_read_as_text_not_as_the_field()
    {
        var preview = await PreviewAsync(
            "1 Sol Ring | finish=foil | board=main | notes=swap | board=side | finish=etched | tags=a | tags=b;c | board=maybe\n");

        var row = Assert.Single(preview.Rows);
        Assert.Equal(("foil", "main", "swap | board=side | finish=etched | tags=a"), (row.Finish, row.Board, row.Notes));
        Assert.Equal(["b", "c | board=maybe"], row.Tags ?? []);
    }

    [Fact]
    public async Task Text_export_of_a_note_that_holds_a_field_imports_back_unchanged()
    {
        var (collection, metadata) = Sample();
        var bolt = metadata.Values.Single(r => r.ScryfallId == ImportCatalog.Bolt);
        bolt.Notes = "trade | board=side | finish=etched";
        var file = CollectionExportService.Format(collection, metadata, "text");

        var rows = (await PreviewAsync(file.Content)).Rows.Where(r => r.Match?.ScryfallId == ImportCatalog.Bolt).ToArray();

        Assert.Equal(["main nonfoil trade | board=side | finish=etched", "main foil trade | board=side | finish=etched"],
            rows.Select(r => $"{r.Board} {r.Finish} {r.Notes}"));
    }

    [Fact]
    public async Task A_utf16_list_with_a_byte_order_mark_is_read()
    {
        // Notepad's "Unicode" and Excel's "Unicode Text" save UTF-16LE with a byte order mark.
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("1 Sol Ring\r\n")).ToArray();

        var preview = await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal((CollectionTextList.Source, 1, "Sol Ring"), (preview.Source, preview.Matched, preview.Rows[0].Name));
    }

    private async Task CommitAsync(params CollectionImportLine[] lines) =>
        await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, new CollectionImportRequest(lines), default), Owner, default);

    // The collection's rows as the export reads them, with the catalogue's name and printing.
    private async Task<(CollectionDetailDto Collection, Dictionary<Guid, CollectionCard> Metadata)> LoadAsync()
    {
        var rows = await _db.CollectionCards.AsNoTracking().ToListAsync();
        var catalog = ImportCatalog.Samples();
        var cards = new List<CollectionCardDto>();
        foreach (var row in rows)
        {
            var card = (await catalog.GetLocalByScryfallIdAsync(row.ScryfallId!, default))!;
            var printing = (await catalog.GetPrintingsAsync(card.OracleId, default)).Single(p => p.ScryfallId == row.ScryfallId);
            cards.Add(new CollectionCardDto
            {
                Id = row.Id,
                ScryfallId = row.ScryfallId,
                OracleId = row.OracleId,
                Quantity = row.Quantity,
                QuantityFoil = row.QuantityFoil,
                QuantityEtched = row.QuantityEtched,
                CardDetails = new CardDto { Name = card.Name, SetCode = printing.SetCode, CollectorNumber = printing.CollectorNumber },
            });
        }
        return (new CollectionDetailDto { Cards = [.. cards] }, rows.ToDictionary(r => r.Id));
    }

    [Fact]
    public async Task Mass_entry_export_sums_copies_as_nonfoil_when_the_printings_support_it()
    {
        var (collection, metadata) = Sample();
        var file = CollectionExportService.Format(collection, metadata, CollectionExportPresets.MassEntry);
        Assert.Equal(("text/plain; charset=utf-8", "collection-tcgplayer-mass-entry.txt"), (file.ContentType, file.FileName));
        Assert.Contains("1 Demonic Tutor [PLST] DDC-49\r\n", file.Content, StringComparison.Ordinal);
        Assert.Contains("5 Abandon the Post\r\n", file.Content, StringComparison.Ordinal);

        var preview = await PreviewAsync(file.Content);

        Assert.Equal((CollectionTextList.Source, 6, 0), (preview.Source, preview.Matched, preview.Invalid));
        Assert.Equal(
        [
            $"{ImportCatalog.Id(61)} nonfoil x5 en ",
            $"{ImportCatalog.Id(121)} nonfoil x1 en ",
            $"{ImportCatalog.Id(82)} nonfoil x3 en ",
            $"{Tutor} nonfoil x1 en ",
            $"{ImportCatalog.Bolt} nonfoil x3 en ",
            $"{ImportCatalog.Id(91)} nonfoil x4 en ",
        ], Actual(preview));
        Assert.All(preview.Rows, r =>
        {
            Assert.True(r.FinishAssumed);
            Assert.Equal("Finish not given; counted as regular.", r.Reason);
        });
    }

    [Fact]
    public async Task Mass_entry_line_with_no_set_or_number_previews_as_ambiguous_with_every_printing()
    {
        var preview = await PreviewAsync("4 Lightning Bolt\n");

        var bolt = Assert.Single(preview.Rows);
        Assert.Equal(("ambiguous", "Choose which printing. " + CollectionTextList.NoFinish, 4), (bolt.Status, bolt.Reason, bolt.Quantity));
        Assert.Equal(["187", "401", "149"], bolt.Candidates.Select(c => c.CollectorNumber));
    }

    [Theory]
    [InlineData("2 Lightning Bolt [M11] 149", "m11#149 nonfoil x2")]
    [InlineData("2x Lightning Bolt (CLB) 401 *F*", "clb#401 foil x2")]
    [InlineData("1 Demonic Tutor (CMM) 509 *E*", "cmm#509 etched x1")]
    [InlineData("1 Counterspell [LEA]", "lea#54 nonfoil x1")]
    [InlineData("4{gap}Sol Ring [CMR] 472", "cmr#472 nonfoil x4")]
    [InlineData("5 Sol Ring{gap}(CMR) 472 *E*", "cmr#472 etched x5")]
    [InlineData("6 *cmdr*{gap}Sol Ring *F*", "cmr#472 foil x6")]
    [InlineData("7 {markers}Sol Ring", "cmr#472 nonfoil x7")]
    public async Task Deck_and_mass_entry_lines_match_their_printing_and_finish(string line, string expected)
    {
        if (line.Contains("{gap}", StringComparison.Ordinal))
            line = line.Replace("{gap}", new string(' ', 250_000), StringComparison.Ordinal);
        if (line.Contains("{markers}", StringComparison.Ordinal))
            line = line.Replace("{markers}", string.Concat(Enumerable.Repeat("*cmdr*", 20_000)), StringComparison.Ordinal);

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
            "1 Counterspell | name=Sol Ring",
            "1 Counterspell | language=xx",
            "1 Counterspell | finish=shiny",
            "99999999999 Sol Ring",
            "*CMDR*",
            ""));

        Assert.Equal((1, 6), (preview.Matched, preview.Invalid));
        Assert.Equal(
        [
            "3 matched " + CollectionTextList.NoFinish,
            "4 invalid The quantity must be a whole number from 1 to 9,999.",
            "5 invalid The line has a field this app does not read.",
            "6 invalid The language is not one this app knows.",
            "7 invalid The finish is not normal, foil or etched.",
            "8 invalid The quantity must be a whole number from 1 to 9,999.",
            "9 invalid The line names no card.",
        ], preview.Rows.Select(r => $"{r.Line} {r.Status} {r.Reason}"));
        Assert.Equal("*CMDR*", preview.Rows[^1].Name);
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

        Assert.Equal(CollectionImportLimits.MaxRows, preview.Rows.Length);
        Assert.All(preview.Rows, (row, index) =>
            Assert.Equal((index + 1, "matched", "Sol Ring", 1), (row.Line, row.Status, row.Name, row.Quantity)));
        Assert.Equal(CollectionImportLimits.MaxRows, preview.Matched);
    }

    [Fact]
    public async Task A_body_longer_than_its_declared_length_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('1', (int)CollectionImportLimits.MaxFileBytes + 1));

        var error = await Assert.ThrowsAsync<ContentTooLargeException>(() =>
            _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), 10, CollectionTextList.Source, default));

        Assert.Equal("The file is larger than 2 MB. Split it and import each part.", error.Message);
    }
}

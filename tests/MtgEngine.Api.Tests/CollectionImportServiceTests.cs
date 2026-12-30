using System.Data.Common;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// CSV collection import (#116) through the service: the preview of each sample export, the
/// idempotent commit, and the Undo that puts the collection back.
/// </summary>
public sealed class CollectionImportServiceTests : IAsyncLifetime, IDisposable
{
    private const string Owner = "owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private MtgEngineDbContext _db = null!;
    private CollectionImportService _importer = null!;
    private readonly ManualClock _undoClock = new();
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

    private Task<CollectionImportPreviewDto> PreviewAsync(string csv, string? source = null, Guid? collection = null, string owner = Owner, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(csv);
        return _importer.PreviewAsync(collection ?? _collection, owner, new MemoryStream(bytes), bytes.Length, source, ct);
    }

    private static CollectionImportLine[] Lines(CollectionImportPreviewDto preview) =>
        [.. preview.Rows.Where(r => r.Match is not null).Select(r => new CollectionImportLine(r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity, r.Condition))];

    private UndoableCollectionChanges Changes() =>
        new(null!, new CollectionMutationUndoService(_db, _undoClock, new CardHistoryService(_db)), _importer);

    private async Task<CollectionImportResultDto> CommitAsync(params CollectionImportLine[] lines) =>
        await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, new CollectionImportRequest(lines), default), Owner, default);

    private async Task<CollectionCard[]> RowsAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.CollectionCards.AsNoTracking().OrderBy(c => c.OracleId).ThenBy(c => c.Language).ToArrayAsync();
    }

    private static string Summary(CollectionImportRowDto row) =>
        $"{row.Line} {row.Status} {row.Match?.SetCode}#{row.Match?.CollectorNumber} {row.Finish} x{row.Quantity} {row.Language} {row.Condition}";

    [Fact]
    public async Task Preview_reports_existing_finish_counts_without_applying_rows_and_replaying_keeps_other_finishes()
    {
        var id = ImportCatalog.Id(52);
        await CommitAsync(new(id, "en", "nonfoil", 4), new(id, "en", "foil", 2));
        var text = "4 Lightning Bolt [M11] 149\n2 Lightning Bolt [M11] 149\n";
        var preview = await PreviewAsync(text);
        Assert.Equal(2, preview.Matched);
        Assert.All(preview.Rows, row =>
        {
            Assert.Equal(CollectionTextList.NoFinish, row.Reason);
            Assert.True(row.FinishAssumed);
            Assert.Equal(new CollectionImportCounts(4, 2, 0), row.Match!.Owned);
        });
        Assert.Equal(4, Assert.Single(await RowsAsync()).Quantity);
        var lines = preview.Rows.Select(r => new CollectionImportLine(r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity)).ToArray();
        await CommitAsync(lines);
        Assert.Equal(1, (await CommitAsync(lines)).Unchanged);
        var saved = Assert.Single(await RowsAsync());
        Assert.Equal((6, 2), (saved.Quantity, saved.QuantityFoil));
        var again = await PreviewAsync(text);
        Assert.Equal(new CollectionImportCounts(6, 2, 0), again.Rows[0].Match!.Owned);
    }

    [Fact]
    public async Task Suggestions_use_only_the_requested_binder_printing_language_and_board()
    {
        var id = ImportCatalog.Bolt;
        await CommitAsync(new(id, "en", "nonfoil", 2), new(id, "ja", "foil", 3),
            new(id, "ja", "etched", 5, Board: "side"), new(ImportCatalog.Id(51), "ja", "nonfoil", 7, Board: "side"));
        var other = new Collection("someone", "Other");
        _db.Collections.Add(other);
        _db.CollectionCards.Add(new CollectionCard(other.Id, ImportCatalog.Oracle(5), ImportCatalog.Id(52), 99));
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(5), null, 88));
        await _db.SaveChangesAsync();

        var preview = await PreviewAsync("1 Lightning Bolt | language=ja | board=side\n1 Lightning Bolt *F*\n1 Lightning Bolt | language=ja | finish=nonfoil\n");
        Assert.Equal(3, preview.Ambiguous);
        var rows = preview.Rows;
        Assert.False(rows[1].FinishAssumed);
        Assert.False(rows[2].FinishAssumed);
        Assert.Equal(new CollectionImportCounts(0, 0, 5), rows[0].Candidates[0].Owned);
        Assert.Equal(new CollectionImportCounts(7, 0, 0), rows[0].Candidates[1].Owned);
        Assert.Equal(new CollectionImportCounts(2, 0, 0), rows[1].Candidates[0].Owned);
        Assert.Equal(new CollectionImportCounts(0, 3, 0), rows[2].Candidates[0].Owned);
        Assert.Equal(new CollectionImportCounts(0, 0, 0), rows[1].Candidates[2].Owned);
    }

    [Fact]
    public async Task Rejected_wishlist_location_keeps_the_finish_hint_but_omits_counts()
    {
        var wish = new Collection(Owner, "Wanted") { Kind = CollectionKinds.Wishlist };
        _db.Collections.Add(wish);
        await _db.SaveChangesAsync();
        var preview = await PreviewAsync("1 Sol Ring | location=Box\n1 No Such Card\n", collection: wish.Id);
        Assert.Equal("invalid", preview.Rows[0].Status);
        Assert.Equal(StorageLocationService.WishlistDetail, preview.Rows[0].Reason);
        Assert.Equal("unmatched", preview.Rows[1].Status);
        Assert.All(preview.Rows, row => Assert.True(row.FinishAssumed));
        Assert.Null(preview.Rows[0].Match!.Owned);
    }

    [Fact]
    public async Task Csv_suggestions_can_span_more_printings_than_one_commit()
    {
        var catalog = new ImportCatalog();
        var csv = new StringBuilder("Count,Name,Foil\n");
        const int choices = CollectionImportLimits.MaxCandidates;
        const int cards = CollectionImportLimits.MaxRows / choices + 1;
        for (var i = 0; i < cards; i++)
        {
            catalog.Add($"Card {i}", ImportCatalog.Oracle(i),
                [.. Enumerable.Range(1, choices).Select(n => ImportCatalog.P(ImportCatalog.Id(i * choices + n), "set", "Set", $"{n}"))]);
            csv.AppendLine($"1,Card {i},");
        }
        _importer = new CollectionImportService(_db, catalog, new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(cards - 1), ImportCatalog.Id(cards * choices), 4));
        await _db.SaveChangesAsync();

        var preview = await PreviewAsync(csv.ToString());

        Assert.Equal(cards, preview.Ambiguous);
        Assert.False(preview.Rows[0].FinishAssumed);
        Assert.Equal(new CollectionImportCounts(0, 0, 0), preview.Rows[0].Candidates[0].Owned);
        Assert.Equal(new CollectionImportCounts(4, 0, 0), preview.Rows[^1].Candidates[^1].Owned);
    }

    private sealed class CancelAfterCounts(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains(nameof(CollectionCard.QuantityEtched), StringComparison.Ordinal))
                cancellation.Cancel();
            return result;
        }
    }

    [Fact]
    public async Task A_disconnect_after_reading_counts_stops_before_building_the_preview()
    {
        using var cancellation = new CancellationTokenSource();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection)
            .AddInterceptors(new CancelAfterCounts(cancellation)).Options;
        await using var db = new MtgEngineDbContext(options);
        _importer = new CollectionImportService(db, ImportCatalog.Samples(), new CardHistoryService(db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreviewAsync("1 Sol Ring\n", ct: cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task A_ManaBox_export_matches_every_row_by_scryfall_id_or_set_and_number()
    {
        var preview = await PreviewAsync(ImportCatalog.Fixture("manabox.csv"));

        Assert.Equal(("manabox", 6, 0, 0, 0), (preview.Source, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal(
        [
            "2 matched voc#1 nonfoil x1 en NM",
            "3 matched mh2#151 nonfoil x2 en MP",
            "4 matched mid#2 foil x2 de NM",
            "5 matched cmm#509 etched x1 en NM",
            "6 matched clb#187 nonfoil x4 zht HP",
            "7 matched clb#187 foil x1 en NM",
        ], preview.Rows.Select(Summary));
        Assert.Equal("Millicent, Restless Revenant", preview.Rows[0].Name);
    }

    [Fact]
    public async Task A_Moxfield_export_reports_ambiguous_and_unmatched_rows()
    {
        var preview = await PreviewAsync(ImportCatalog.Fixture("moxfield.csv"));

        Assert.Equal(("moxfield", 3, 1, 1, 0), (preview.Source, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        var bolt = preview.Rows[3];
        Assert.Equal(("ambiguous", "Choose which printing.", ImportCatalog.Oracle(5)), (bolt.Status, bolt.Reason, bolt.OracleId));
        Assert.Equal(["187", "401"], bolt.Candidates.Select(c => c.CollectorNumber));
        Assert.Null(bolt.Match);
        var unknown = preview.Rows[4];
        Assert.Equal(("unmatched", "No card has this name.", "Not A Real Card Name"), (unknown.Status, unknown.Reason, unknown.Name));
        Assert.Equal("3 matched otj#251 foil x2 en LP", Summary(preview.Rows[1]));
    }

    [Fact]
    public async Task An_Archidekt_export_keeps_multi_line_cells_and_reports_a_bad_quantity_on_its_line()
    {
        var preview = await PreviewAsync(ImportCatalog.Fixture("archidekt.csv"));

        Assert.Equal(("archidekt", 5, 0, 0, 1), (preview.Source, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal(
        [
            "2 matched dmr#45 nonfoil x3 en NM",
            "3 matched cmr#472 foil x1 ja LP",
            "5 matched khm#112 nonfoil x1 en MP",
            "6 matched cmm#509 etched x1 en NM",
            "7 matched gk2#1 nonfoil x1 en NM",
            "8 invalid # nonfoil x0 en ",
        ], preview.Rows.Select(Summary));
        Assert.Equal(("The quantity must be a whole number from 1 to 9,999.", "Lightning Bolt"), (preview.Rows[5].Reason, preview.Rows[5].Name));
    }

    [Fact]
    public async Task A_Tcgplayer_export_matches_variant_names_and_the_list_and_refuses_an_unknown_language()
    {
        var preview = await PreviewAsync(ImportCatalog.Fixture("tcgplayer.csv"));

        Assert.Equal(("tcgplayer", 5, 0, 0, 1), (preview.Source, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal(
        [
            "2 matched lci#1 nonfoil x1 en NM",
            "3 matched plst#C16-177 nonfoil x1 en NM",
            "4 matched mh3#405 nonfoil x1 en MP",
            "5 matched ltr#433 foil x2 en NM",
            "6 matched sld#VS foil x1 zht NM",
        ], preview.Rows.Take(5).Select(Summary));
        Assert.Equal(("invalid", "The language is not one this app knows.", "Lightning Bolt"), (preview.Rows[5].Status, preview.Rows[5].Reason, preview.Rows[5].Name));
    }

    [Fact]
    public async Task A_set_without_the_collector_number_offers_that_sets_printings()
    {
        var preview = await PreviewAsync("Count,Name,Edition,Collector Number,Foil\n1,Lightning Bolt,clb,999,\n1,Lightning Bolt,m11,,\n1,Lightning Bolt,zzz,,\n1,Lightning Bolt,,,\n");

        Assert.Equal(("ambiguous", "No printing in that set has this collector number. Choose one."), (preview.Rows[0].Status, preview.Rows[0].Reason));
        Assert.Equal(["187", "401"], preview.Rows[0].Candidates.Select(c => c.CollectorNumber));
        Assert.Equal("3 matched m11#149 nonfoil x1 en ", Summary(preview.Rows[1]));
        Assert.Equal(("ambiguous", "No printing in that set. Choose one.", 3), (preview.Rows[2].Status, preview.Rows[2].Reason, preview.Rows[2].Candidates.Length));
        Assert.Equal(("ambiguous", "Choose which printing.", 3), (preview.Rows[3].Status, preview.Rows[3].Reason, preview.Rows[3].Candidates.Length));
        // A set or number that matches nothing is the reader's to fix, not an outage (#1140).
        Assert.All(preview.Rows, row => Assert.Null(row.ReasonCode));
    }

    [Fact]
    public async Task A_set_name_stands_in_for_a_missing_set_code()
    {
        var preview = await PreviewAsync("Quantity,Name,Finish,Edition Name,Collector Number\n1,Counterspell,Normal,Limited Edition Alpha,\n");

        Assert.Equal("2 matched lea#54 nonfoil x1 en ", Summary(Assert.Single(preview.Rows)));
    }

    [Fact]
    public async Task A_scryfall_id_the_catalogue_lacks_falls_back_to_the_name_set_and_number()
    {
        var preview = await PreviewAsync("Quantity,Name,Finish,Edition Code,Scryfall ID,Collector Number\n1,Sol Ring,Foil,cmr,11111111-1111-4111-8111-111111111111,472\n");

        Assert.Equal("2 matched cmr#472 foil x1 en ", Summary(Assert.Single(preview.Rows)));
    }

    [Fact]
    public async Task A_front_face_name_finds_a_double_faced_card()
    {
        var preview = await PreviewAsync("Quantity,Name,Simple Name,Card Number,Set Code,Printing\n1,Tergrid (Showcase),\"Tergrid, God of Fright\",112,KHM,Normal\n");

        Assert.Equal(ImportCatalog.Id(101), Assert.Single(preview.Rows).Match!.ScryfallId);
    }

    [Fact]
    public async Task Candidates_are_capped()
    {
        var catalog = new ImportCatalog().Add("Plains", ImportCatalog.Oracle(99),
            [.. Enumerable.Range(1, 30).Select(i => new ImportCatalog.Printing(ImportCatalog.Id(1000 + i), "set" + i, "Set " + i, i.ToString(System.Globalization.CultureInfo.InvariantCulture)))]);
        _importer = new CollectionImportService(_db, catalog, new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);

        var preview = await PreviewAsync("Count,Name\n1,Plains\n");

        Assert.Equal(CollectionImportLimits.MaxCandidates, preview.Rows[0].Candidates.Length);
    }

    [Fact]
    public async Task A_row_whose_width_is_not_the_headers_is_reported_and_the_rest_still_import()
    {
        var preview = await PreviewAsync("Count,Name\n1,Sol Ring,extra\n2,Sol Ring\n1\n");

        Assert.Equal(["invalid", "matched", "invalid"], preview.Rows.Select(r => r.Status));
        Assert.Equal(("The row has 3 columns; the header has 2.", ""), (preview.Rows[0].Reason, preview.Rows[0].Name));
        Assert.Equal(4, preview.Rows[2].Line);
    }

    [Fact]
    public async Task An_unclosed_quote_is_reported_on_its_line()
    {
        var preview = await PreviewAsync("Count,Name\n1,Sol Ring\n1,\"Sol Ring\n");

        Assert.Equal(("invalid", 3, "A quoted field is never closed.", ""), (preview.Rows[1].Status, preview.Rows[1].Line, preview.Rows[1].Reason, preview.Rows[1].Name));
    }

    [Fact]
    public async Task A_long_cell_is_cut_to_200_characters_in_the_preview()
    {
        var preview = await PreviewAsync("Count,Name\n1," + new string('x', 5000) + "\n");

        Assert.Equal(200, preview.Rows[0].Name.Length);
    }

    [Theory]
    [InlineData("", "Choose a file to import.")]
    [InlineData("\"never closed", "The file has no header row.")]
    public async Task A_file_with_no_header_is_refused(string csv, string message)
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync(csv));

        Assert.Equal(message, error.Message);
    }

    [Fact]
    public async Task A_file_with_only_blank_lines_has_no_header()
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync("\n\n\n"));

        Assert.Equal("The file has no header row.", error.Message);
    }

    [Fact]
    public async Task More_than_5000_card_rows_are_refused_and_5000_are_read()
    {
        var header = "Count,Name\n";
        var preview = await PreviewAsync(header + string.Concat(Enumerable.Repeat("1,Sol Ring\n", 5000)));
        Assert.Equal(5000, preview.Matched);

        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => PreviewAsync(header + string.Concat(Enumerable.Repeat("1,Sol Ring\n", 5001))));
        Assert.Equal("A file can have at most 5,000 card rows. Split it and import each part.", error.Message);
    }

    [Fact]
    public async Task A_file_over_2_MB_is_refused_before_it_is_read()
    {
        // 413, as Kestrel answers a body past the endpoint's limit: one status for "too large".
        var error = await Assert.ThrowsAsync<ContentTooLargeException>(
            () => _importer.PreviewAsync(_collection, Owner, new MemoryStream(), CollectionImportLimits.MaxFileBytes + 1, null, default));

        Assert.Equal("The file is larger than 2 MB. Split it and import each part.", error.Message);
        var exactly = Encoding.UTF8.GetBytes("Count,Name\n1,Sol Ring\n");
        Assert.Equal(1, (await _importer.PreviewAsync(_collection, Owner, new MemoryStream(exactly), CollectionImportLimits.MaxFileBytes, null, default)).Matched);
    }

    [Fact]
    public async Task A_deck_or_another_users_collection_is_not_found()
    {
        var deck = new Collection(Owner, "Deck", isDeck: true);
        _db.Collections.Add(deck);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => PreviewAsync("Count,Name\n1,Sol Ring\n", collection: deck.Id));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => PreviewAsync("Count,Name\n1,Sol Ring\n", owner: "stranger"));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _importer.PlanAsync(deck.Id, Owner, new CollectionImportRequest([new(ImportCatalog.Bolt, "en", "nonfoil", 1)]), default));
    }

    [Fact]
    public async Task A_cancelled_preview_stops()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreviewAsync("Count,Name\n1,Sol Ring\n", ct: new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Committing_a_preview_keeps_printings_finishes_languages_and_conditions()
    {
        var result = await CommitAsync(Lines(await PreviewAsync(ImportCatalog.Fixture("manabox.csv"))));

        Assert.Equal(new CollectionImportResultDto(6, 0, 0, 11), result);
        var rows = await RowsAsync();
        Assert.Equal(
        [
            $"{ImportCatalog.Oracle(1)} 2b86b538-0766-440d-a2cd-f5d5bfcfb010 en 1/0/0",
            $"{ImportCatalog.Oracle(2)} 1785cf85-1ac0-4246-9b89-1a8221a8e1b2 en 2/0/0",
            $"{ImportCatalog.Oracle(3)} 54d4e7c3-294d-4900-8b70-faafda17cc33 de 0/2/0",
            $"{ImportCatalog.Oracle(4)} 89153e75-2333-42e8-bc28-1b3d1e4726dd en 0/0/1",
            $"{ImportCatalog.Oracle(5)} {ImportCatalog.Bolt} en 0/1/0",
            $"{ImportCatalog.Oracle(5)} {ImportCatalog.Bolt} zht 4/0/0",
        ], rows.Select(r => $"{r.OracleId} {r.ScryfallId} {r.Language} {r.Quantity}/{r.QuantityFoil}/{r.QuantityEtched}"));
        Assert.All(rows, r => Assert.Equal("main", r.Board));
        var bolt = rows.Single(r => r.Language == "zht");
        Assert.Equal("HP", CollectionFinishData.Read(bolt, "nonfoil").Condition);
        Assert.Equal(1.5m, CollectionFinishData.Read(bolt, "nonfoil").PriceAtAdd);
        Assert.Equal(1.5m, bolt.PriceUsdAtAdd);
        Assert.Equal(4m, rows.Single(r => r.QuantityEtched == 1).PriceUsdEtchedAtAdd);
        Assert.Equal("MP", CollectionFinishData.Read(rows.Single(r => r.OracleId == ImportCatalog.Oracle(2)), "nonfoil").Condition);
    }

    [Fact]
    public async Task Importing_the_same_lines_twice_changes_nothing_the_second_time()
    {
        var lines = Lines(await PreviewAsync(ImportCatalog.Fixture("tcgplayer.csv")));
        await CommitAsync(lines);
        var first = (await RowsAsync()).Select(r => (r.Id, r.Quantity, r.QuantityFoil, r.FinishMetadataJson)).ToArray();
        var events = await _db.CollectionCardEvents.CountAsync();

        var second = await CommitAsync(lines);

        Assert.Equal(new CollectionImportResultDto(0, 0, 5, 6), second);
        Assert.Equal(first, (await RowsAsync()).Select(r => (r.Id, r.Quantity, r.QuantityFoil, r.FinishMetadataJson)));
        Assert.Equal(events, await _db.CollectionCardEvents.CountAsync());
    }

    [Fact]
    public async Task A_commit_stores_an_alias_as_its_code_and_rejects_an_unknown_language_before_writing()
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => CommitAsync(
            new CollectionImportLine(ImportCatalog.Id(91), "jp", "nonfoil", 1),
            new CollectionImportLine(ImportCatalog.Bolt, "xx", "nonfoil", 1)));
        Assert.Equal("Choose one of the listed card languages.", error.Message);
        Assert.Empty(await RowsAsync());

        await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "jp", "nonfoil", 1));

        Assert.Equal("ja", Assert.Single(await RowsAsync()).Language);
    }

    [Fact]
    public async Task An_import_writes_the_main_board_and_leaves_the_same_card_in_a_sideboard()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 4) { Board = "sideboard" });
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2));

        Assert.Equal(new CollectionImportResultDto(1, 0, 0, 2), result);
        var rows = await RowsAsync();
        Assert.Equal([("main", 2), ("sideboard", 4)], rows.Select(r => (r.Board, r.Quantity)).OrderBy(r => r.Board));
    }

    // CARD_COLLECTION_FEATURE.md: an unpinned row for the same card is not adopted; the import
    // creates a pinned row beside it. Adopting it would silently re-pin cards the user owns.
    [Fact]
    public async Task An_unpinned_row_of_the_same_card_is_left_alone_and_a_pinned_row_is_made_beside_it()
    {
        var unpinned = new CollectionCard(_collection, ImportCatalog.Oracle(5), quantity: 7) { Notes = "binder page 3" };
        _db.CollectionCards.Add(unpinned);
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 2));

        Assert.Equal(new CollectionImportResultDto(1, 0, 0, 2), result);
        var rows = await RowsAsync();
        Assert.Equal(2, rows.Length);
        var kept = Assert.Single(rows, r => r.Id == unpinned.Id);
        Assert.Equal((null, 7, 0, "binder page 3"), (kept.ScryfallId, kept.Quantity, kept.QuantityFoil, kept.Notes));
        var pinned = Assert.Single(rows, r => r.Id != unpinned.Id);
        Assert.Equal((ImportCatalog.Bolt, 2, ImportCatalog.Oracle(5)), (pinned.ScryfallId, pinned.Quantity, pinned.OracleId));
    }

    [Fact]
    public async Task A_new_finish_on_an_owned_card_is_an_update_priced_as_it_is_added()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 2));
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 1), new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 2));

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 3), result);
        var bolt = Assert.Single(await RowsAsync());
        Assert.Equal((2, 1), (bolt.Quantity, bolt.QuantityFoil));
        Assert.Equal(3m, CollectionFinishData.Read(bolt, "foil").PriceAtAdd);
        Assert.Null(CollectionFinishData.Read(bolt, "nonfoil").PriceAtAdd);
    }

    [Fact]
    public async Task The_collection_is_marked_changed_only_when_the_import_changed_it()
    {
        var line = new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2);
        var before = (await _db.Collections.AsNoTracking().SingleAsync()).UpdatedAt;

        await CommitAsync(line);
        _db.ChangeTracker.Clear();
        var changed = (await _db.Collections.AsNoTracking().SingleAsync()).UpdatedAt;
        await CommitAsync(line);
        _db.ChangeTracker.Clear();

        Assert.True(changed > before);
        Assert.Equal(changed, (await _db.Collections.AsNoTracking().SingleAsync()).UpdatedAt);
    }

    [Fact]
    public async Task A_match_shows_its_own_printings_image()
    {
        var preview = await PreviewAsync("Count,Name,Edition,Collector Number\n1,Lightning Bolt,m11,149\n");

        Assert.Equal("https://img.test/" + ImportCatalog.Id(52), Assert.Single(preview.Rows).Match?.ImageUriSmall);
    }

    [Fact]
    public async Task Two_printings_with_the_same_set_and_number_are_both_offered_and_no_other()
    {
        var catalog = new ImportCatalog().Add("Twin", ImportCatalog.Oracle(20),
            ImportCatalog.P(ImportCatalog.Id(201), "sld", "Secret Lair Drop", "1"),
            ImportCatalog.P(ImportCatalog.Id(202), "sld", "Secret Lair Drop", "1"),
            ImportCatalog.P(ImportCatalog.Id(203), "sld", "Secret Lair Drop", "2"));
        _importer = new CollectionImportService(_db, catalog, new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);

        var row = Assert.Single((await PreviewAsync("Count,Name,Edition,Collector Number,Foil\n1,Twin,sld,1,\n")).Rows);

        Assert.Equal(("ambiguous", "Choose which printing."), (row.Status, row.Reason));
        Assert.Equal([ImportCatalog.Id(201), ImportCatalog.Id(202)], row.Candidates.Select(c => c.ScryfallId));
    }

    [Fact]
    public async Task An_import_sets_the_finishes_it_names_and_leaves_the_others()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 7, quantityFoil: 3) { QuantityEtched = 1 });
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2));
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 2), new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 1, "LP"));

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 3), result);
        var rows = await RowsAsync();
        var bolt = rows.Single(r => r.OracleId == ImportCatalog.Oracle(5));
        Assert.Equal((3, 3, 1), (bolt.Quantity, bolt.QuantityFoil, bolt.QuantityEtched));
        Assert.Equal("LP", CollectionFinishData.Read(bolt, "nonfoil").Condition);
        Assert.Equal(2, rows.Single(r => r.OracleId == ImportCatalog.Oracle(9)).Quantity);
        var history = Assert.Single(await _db.CollectionCardEvents.ToArrayAsync());
        Assert.Equal((CollectionCardEventType.QuantityChanged, -4, 0, 3), (history.EventType, history.QuantityDelta, history.QuantityFoilDelta, history.QuantityAfter));
    }

    [Fact]
    public async Task The_first_condition_given_for_a_finish_wins()
    {
        var sol = ImportCatalog.Id(91);

        await CommitAsync(new CollectionImportLine(sol, "en", "nonfoil", 1), new CollectionImportLine(sol, "en", "nonfoil", 1, "MP"), new CollectionImportLine(sol, "en", "nonfoil", 1, "HP"));

        var row = Assert.Single(await RowsAsync());
        Assert.Equal((3, "MP"), (row.Quantity, CollectionFinishData.Read(row, "nonfoil").Condition));
    }

    [Fact]
    public async Task The_first_price_and_currency_given_for_a_finish_win_and_the_tags_join()
    {
        var sol = ImportCatalog.Id(91);

        await CommitAsync(
            new CollectionImportLine(sol, "en", "nonfoil", 1),
            new CollectionImportLine(sol, "en", "nonfoil", 1, PurchasePrice: 1.5m, Currency: "EUR", Tags: ["trade"]),
            new CollectionImportLine(sol, "en", "nonfoil", 1, PurchasePrice: 9m, Currency: "GBP", Tags: ["keep"]));

        var stored = CollectionFinishData.Read(Assert.Single(await RowsAsync()), "nonfoil");
        Assert.Equal((1.5m, "EUR", "keep;trade"), (stored.PurchasePrice, stored.Currency, string.Join(";", stored.Tags ?? [])));
    }

    [Fact]
    public async Task Details_a_line_leaves_empty_keep_the_rows_own_and_stated_ones_replace_them()
    {
        var row = new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2);
        CollectionFinishData.Write(row, "nonfoil", new CollectionFinishMetadata("HP", 4m, "USD", ["binder"]));
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();

        Assert.Equal(new CollectionImportResultDto(0, 0, 1, 2), await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2)));
        var kept = CollectionFinishData.Read(Assert.Single(await RowsAsync()), "nonfoil");
        Assert.Equal(("HP", 4m, "USD", "binder"), (kept.Condition, kept.PurchasePrice, kept.Currency, string.Join(";", kept.Tags ?? [])));

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 2), await CommitAsync(
            new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2, "LP", PurchasePrice: 6m, Currency: "EUR", Tags: ["deck"])));
        var replaced = CollectionFinishData.Read(Assert.Single(await RowsAsync()), "nonfoil");
        Assert.Equal(("LP", 6m, "EUR", "deck"), (replaced.Condition, replaced.PurchasePrice, replaced.Currency, string.Join(";", replaced.Tags ?? [])));
    }

    // The row's tags live in TagsJson until a finish is written; the same tags from the file are
    // not a change, and tags on a row that has none are set.
    [Fact]
    public async Task The_same_tags_as_the_row_are_unchanged_and_tags_on_an_untagged_row_are_set()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2) { TagsJson = "[\"binder\"]" });
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 1));
        await _db.SaveChangesAsync();

        var result = await CommitAsync(
            new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2, Tags: ["binder"]),
            new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 1, Tags: ["burn"]));

        Assert.Equal(new CollectionImportResultDto(0, 1, 1, 3), result);
        var bolt = (await RowsAsync()).Single(r => r.ScryfallId == ImportCatalog.Bolt);
        Assert.Equal(new[] { "burn" }, CollectionFinishData.Read(bolt, "nonfoil").Tags);
    }

    // Commit tags are stored as the metadata path stores them (#359): trimmed, no blanks, no
    // case-insensitive duplicates, sorted. A re-commit of the same file then changes nothing.
    [Fact]
    public async Task Commit_tags_are_trimmed_deduplicated_and_sorted_and_a_retry_changes_nothing()
    {
        var line = new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2, Tags: [" b ", "A", "a", " ", "'=x"]);

        await CommitAsync(line);
        var retry = await CommitAsync(line);

        Assert.Equal(new[] { "'=x", "A", "b" }, CollectionFinishData.Read(Assert.Single(await RowsAsync()), "nonfoil").Tags);
        Assert.Equal(new CollectionImportResultDto(0, 0, 1, 2), retry);
    }

    // The edit path keeps a note as typed; a commit into a new row does too (#359).
    [Fact]
    public async Task A_commit_keeps_a_notes_edge_spaces()
    {
        await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 1, Notes: " plain lead "));

        Assert.Equal(" plain lead ", Assert.Single(await RowsAsync()).Notes);
    }

    // A finish written with no tags stores Tags as null; tags from the file still apply to it.
    [Fact]
    public async Task Tags_from_the_file_are_set_on_a_finish_stored_with_no_tags()
    {
        var row = new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2);
        CollectionFinishData.Write(row, "nonfoil", new CollectionFinishMetadata("NM"));
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2, Tags: ["trade", "binder"]));

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 2), result);
        var stored = CollectionFinishData.Read(Assert.Single(await RowsAsync()), "nonfoil");
        Assert.Equal(("NM", "binder;trade"), (stored.Condition, string.Join(";", stored.Tags ?? [])));
    }

    // The commit reads only this collection's pinned rows: the same printing in the owner's other
    // collection is neither updated nor counted, and an unpinned row of the card is left alone.
    [Fact]
    public async Task A_commit_touches_only_this_collections_pinned_rows()
    {
        var other = new Collection(Owner, "Trade binder");
        _db.Collections.Add(other);
        await _db.SaveChangesAsync();
        _db.CollectionCards.Add(new CollectionCard(other.Id, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 5));
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), quantity: 6));
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2));

        Assert.Equal(new CollectionImportResultDto(1, 0, 0, 2), result);
        var rows = await RowsAsync();
        Assert.Equal(
            [(other.Id, ImportCatalog.Id(91), 5), (_collection, null, 6), (_collection, ImportCatalog.Id(91), 2)],
            rows.Select(r => (r.CollectionId, r.ScryfallId, r.Quantity)).OrderBy(r => r.CollectionId == other.Id ? 0 : 1).ThenBy(r => r.ScryfallId is null ? 0 : 1));
    }

    [Fact]
    public async Task A_note_that_would_pass_4000_characters_fails_the_commit_and_one_of_exactly_4000_is_kept()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2) { Notes = new string('a', 3990) });
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<InvalidRequestException>(() =>
            CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 3, Notes: new string('b', 10))));
        Assert.Equal("The joined note of Sol Ring is longer than 4,000 characters. Shorten one of the two notes.", error.Message);
        Assert.Equal((2, 3990), (await RowsAsync()).Select(r => (r.Quantity, r.Notes!.Length)).Single());

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 3), await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 3, Notes: new string('b', 9))));
        Assert.Equal(4000, Assert.Single(await RowsAsync()).Notes!.Length);
    }

    [Fact]
    public async Task A_count_only_change_to_the_normal_finish_is_an_update()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2, quantityFoil: 1));
        await _db.SaveChangesAsync();

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 3), await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 3)));
        Assert.Equal((3, 1), (await RowsAsync()).Select(r => (r.Quantity, r.QuantityFoil)).Single());
    }

    [Fact]
    public async Task A_condition_only_change_is_an_update_with_no_history()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(9), ImportCatalog.Id(91), quantity: 2));
        await _db.SaveChangesAsync();

        var result = await CommitAsync(new CollectionImportLine(ImportCatalog.Id(91), "en", "nonfoil", 2, "LP"));

        Assert.Equal(new CollectionImportResultDto(0, 1, 0, 2), result);
        Assert.Equal("LP", CollectionFinishData.Read((await RowsAsync()).Single(), "nonfoil").Condition);
        Assert.Empty(await _db.CollectionCardEvents.ToArrayAsync());
    }

    [Fact]
    public async Task A_new_row_records_one_added_event_with_every_finish()
    {
        await CommitAsync(new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 2), new CollectionImportLine(ImportCatalog.Bolt, "en", "etched", 1));

        var added = Assert.Single(await _db.CollectionCardEvents.ToArrayAsync());
        Assert.Equal((CollectionCardEventType.Added, 2, 0, 2, 1, 1), (added.EventType, added.QuantityDelta, added.QuantityFoilDelta, added.QuantityAfter, added.QuantityEtchedDelta, added.QuantityEtchedAfter));
    }

    [Fact]
    public async Task A_line_the_catalogue_does_not_hold_fails_the_whole_commit()
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => CommitAsync(
            new CollectionImportLine(ImportCatalog.Bolt, "en", "nonfoil", 2), new CollectionImportLine("22222222-2222-4222-8222-222222222222", "en", "nonfoil", 1)));

        Assert.Equal("A card in the import is not in the catalogue. Preview the file again.", error.Message);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task More_than_9999_copies_of_one_finish_fail_the_commit()
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => CommitAsync(
            new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 9999), new CollectionImportLine(ImportCatalog.Bolt, "EN", "foil", 1)));

        Assert.Equal("One finish of a printing can hold at most 9,999 copies.", error.Message);
        Assert.Equal(new CollectionImportResultDto(1, 0, 0, 9999), await CommitAsync(new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 9998), new CollectionImportLine(ImportCatalog.Bolt, "EN", "foil", 1)));
    }

    [Fact]
    public async Task Undo_puts_back_every_card_the_import_named()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 7) { Notes = "binder page 3" });
        await _db.SaveChangesAsync();
        var changes = Changes();
        var lines = Lines(await PreviewAsync(ImportCatalog.Fixture("manabox.csv")));

        var offer = await changes.ImportAsync(_collection, Owner, new CollectionImportRequest(lines), default);

        Assert.Equal("import", offer.Kind);
        Assert.Equal([_collection], offer.Collections);
        Assert.Equal(new CollectionImportResultDto(5, 1, 0, 11), offer.Change.Value);
        Assert.Equal(_undoClock.GetUtcNow().UtcDateTime.AddHours(1), offer.Change.ExpiresAt);
        Assert.Equal(6, (await RowsAsync()).Length);
        Assert.True(await new CollectionMutationUndoService(_db, _undoClock, new CardHistoryService(_db)).TryUndoAsync(offer.Change.Token, Owner, default));
        var restored = Assert.Single(await RowsAsync());
        Assert.Equal((7, 0, "binder page 3"), (restored.Quantity, restored.QuantityFoil, restored.Notes));
    }

    [Theory]
    [InlineData(9999, null)] // two such lines pass the copy limit of one finish
    [InlineData(1, 'n')] // with the taken line's note, one such line passes the note limit
    public async Task A_refused_line_does_not_count_towards_the_copy_or_note_limit(int quantity, char? noteOf)
    {
        var printing = ImportCatalog.Id(91);
        var catalogue = new ImportCatalog().Add("Sol Ring", ImportCatalog.Oracle(9),
            ImportCatalog.P(printing, "cmr", "Commander Legends", "472") with { Finishes = ["nonfoil"] });
        var importer = new CollectionImportService(_db, catalogue, new CardHistoryService(_db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);
        string? Note(char? of) => of is { } letter ? new string(letter, CardRowLimits.Notes) : null;
        var taken = new CollectionImportLine(printing, "en", "nonfoil", 1, Notes: Note(noteOf is null ? null : 't'));
        var refusedLine = new CollectionImportLine(printing, "en", "foil", quantity, Notes: Note(noteOf));

        var refusal = await Assert.ThrowsAsync<RefusedImportLinesException>(() => importer.PlanAsync(
            _collection, Owner, new CollectionImportRequest([taken, refusedLine, refusedLine]), default));

        Assert.Equal(2, refusal.Total);
    }

    public void Dispose() => _connection.Dispose();
}

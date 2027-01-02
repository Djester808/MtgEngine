using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.ImportCatalog;

namespace MtgEngine.Api.Tests;

public sealed class DeckImportFileTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly DeckImportLookupBudget _budget = new(Options.Create(new DeckImportOptions { LiveLookupsPerImport = 0 }));
    private readonly DeckImportService _import;
    private readonly ImportCatalog _catalog;

    public DeckImportFileTests()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _catalog = Samples()
            .Add("Hazmat Suit (Used)", Oracle(20), P(Id(201), "ust", "Unstable", "1"))
            .AddSplit(
                "Refuse // Cooperate",
                Oracle(17),
                P(Id(171), "akh", "Amonkhet", "1"),
                P(Id(172), "hou", "Hour of Devastation", "156") with { MtgoId = 64801 })
            .Add(
                "Mountain",
                Oracle(18),
                P(Id(181), "lea", "Alpha", "290") with { Finishes = ["nonfoil"] },
                P(Id(182), "m11", "Magic 2011", "242") with { Finishes = ["foil"] })
            .Add(
                "Sheoldred",
                Oracle(19),
                P(Id(191), "pro", "Promos", "1") with { Finishes = ["foil"] },
                P(Id(192), "dmu", "Dominaria United", "107") with { Finishes = ["nonfoil"] });
        _import = new DeckImportService(_catalog, new CollectionService(_db, _catalog, new CardHistoryService(_db)), _db, _budget);
    }

    public void Dispose()
    {
        _budget.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private async Task<ImportDeckResult> FileAsync(string text, string file = "deck.txt")
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await _import.ImportFileAsync("owner", stream, stream.Length, file, null, null, default);
    }

    private static CollectionCardDto Row(ImportDeckResult result, int oracle, string board) =>
        Assert.Single(result.Deck.Cards, c => c.OracleId == Oracle(oracle) && c.Board == board);

    // Skipping a header, clearing the board on a type or letting SB change the next row breaks this.
    [Theory]
    [InlineData("Deck")]
    [InlineData("Main: 2")]
    [InlineData("Mainboard (2):")]
    public async Task Board_headings_survive_type_groups_and_line_overrides(string main)
    {
        var result = await FileAsync($"""
            Commander: (2)
            1 Millicent, Restless Revenant
            1 Chatterfang, Squirrel General

            Sideboard (1)
            Instants: 1
            1 Lightning Bolt
            Considering:
            Creatures
            2 Ambitious Farmhand
            Maybeboard
            1 Sol Ring
            {main}
            1 Sol Ring
            SB: 2 Sol Ring
            3 Sol Ring
            Companion
            1 Counterspell
            """);
        Assert.Equal((Oracle(1), Oracle(2)), (result.Deck.CommanderOracleId, result.Deck.SecondaryCommanderOracleId));
        Assert.Equal((8, 9, 7), (result.CardsResolved, result.CardsTotal, result.Deck.Cards.Length));
        Assert.Equal(1, Row(result, 5, "side").Quantity);
        Assert.Equal(2, Row(result, 3, "maybe").Quantity);
        Assert.Equal(1, Row(result, 9, "maybe").Quantity);
        Assert.Equal(2, Row(result, 9, "side").Quantity);
        Assert.Equal(4, Row(result, 9, "main").Quantity);
        Assert.Equal(new DeckImportIssue(18, "1 Counterspell", "companion"), Assert.Single(result.Issues));
    }

    // Treating every blank as a sideboard (or ignoring all blanks) reverses at least one case.
    [Theory]
    [InlineData("2 Lightning Bolt (M11) 149\n\n1 Counterspell (DMR) 45", "side")]
    [InlineData("Deck\n2 Lightning Bolt (M11) 149\n\n1 Counterspell (DMR) 45", "main")]
    [InlineData("2 Lightning Bolt\n\n1 Counterspell", "main")]
    [InlineData("2 Lightning Bolt (M11) 149\n\n1 Counterspell", "main")]
    public async Task Only_old_headerless_Arena_blocks_imply_sideboard(string list, string board)
    {
        var result = await FileAsync(list);
        Assert.Equal(2, Row(result, 5, "main").Quantity);
        Assert.Equal(1, Row(result, 8, board).Quantity);
        Assert.Equal(board == "side" ? ["sideboardGuess"] : [], result.Issues.Select(i => i.Reason));
    }

    private const string TwoBlocks = "2 Lightning Bolt (M11) 149\n\n1 Counterspell (DMR) 45";

    // A format with commanders has no sideboard; dropping the format check moves the block.
    [Theory]
    [InlineData("commander")]
    [InlineData("Brawl")]
    public async Task A_commander_format_gets_no_sideboard_guess(string format)
    {
        var pasted = await _import.ImportAsync("owner", new(Text: TwoBlocks, Format: format), default);
        Assert.Equal(1, Row(pasted, 8, "main").Quantity);
        Assert.Empty(pasted.Issues);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(TwoBlocks));
        var uploaded = await _import.ImportFileAsync("owner", stream, stream.Length, "deck.txt", null, format, default);
        Assert.Equal(1, Row(uploaded, 8, "main").Quantity);
    }

    // Guessing from any blank, not only the first, turns the last block of three into a sideboard.
    [Fact]
    public async Task Three_headerless_blocks_make_no_sideboard_guess()
    {
        var result = await FileAsync(TwoBlocks + "\n\n1 Sol Ring (CMR) 472");
        Assert.All(result.Deck.Cards, c => Assert.Equal("main", c.Board));
        Assert.Empty(result.Issues);
    }

    // Summing the refused line as an int overflows into a 500.
    [Fact]
    public async Task An_unreadable_count_in_the_second_block_is_one_refused_line()
    {
        var result = await FileAsync("1 Lightning Bolt (M11) 149\n\n99999999999 Sol Ring (CMR) 472\n1 Counterspell (DMR) 45");
        Assert.Equal(1, Row(result, 8, "side").Quantity);
        Assert.Equal([(3, "quantity"), (4, "sideboardGuess")], result.Issues.Select(i => (i.Line, i.Reason)));
    }

    // Ending the section at any blank loses the commander; never ending it takes the whole deck.
    [Theory]
    [InlineData("Commander\n\n1 Sol Ring\n\n1 Counterspell")]
    [InlineData("Commanders\n1 Sol Ring\n\n1 Counterspell")]
    [InlineData("//Commander\n1 Sol Ring\n\n1 Counterspell")]
    public async Task A_commander_section_ends_at_a_blank_only_after_a_card(string list)
    {
        var result = await FileAsync(list);
        Assert.Equal((Oracle(9), null, "commander"), (result.Deck.CommanderOracleId, result.Deck.SecondaryCommanderOracleId, result.Deck.Format));
        Assert.Equal(1, Row(result, 8, "main").Quantity);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task A_commander_heading_alone_sets_the_format()
    {
        var result = await FileAsync("Commander\nDeck\n1 Sol Ring");
        Assert.Equal("commander", result.Deck.Format);
    }

    // Letting the marker win would add the companion to the deck as its commander.
    [Fact]
    public async Task A_commander_marker_in_a_companion_section_stays_a_companion()
    {
        var result = await FileAsync("1 Sol Ring\nCompanion\n1 Lightning Bolt *CMDR*");
        Assert.Null(result.Deck.CommanderOracleId);
        Assert.Equal(Oracle(9), Assert.Single(result.Deck.Cards).OracleId);
        Assert.Equal([(3, "companion")], result.Issues.Select(i => (i.Line, i.Reason)));
    }

    [Fact]
    public async Task A_companion_section_ends_at_a_blank_after_its_card()
    {
        var result = await FileAsync("Companion\n\n1 Lightning Bolt\n\n1 Sol Ring");
        Assert.Equal(1, Row(result, 9, "main").Quantity);
        Assert.Equal([(3, "companion")], result.Issues.Select(i => (i.Line, i.Reason)));
    }

    [Theory]
    [InlineData("//Sideboard", "side")]
    [InlineData("// Maybeboard (1)", "maybe")]
    [InlineData("// Sideboard cards I like", "main")]
    public async Task A_slashed_heading_is_a_heading_and_any_other_slashed_line_a_comment(string line, string board)
    {
        var result = await FileAsync($"1 Sol Ring\n{line}\n1 Counterspell");
        Assert.Equal(1, Row(result, 8, board).Quantity);
        Assert.Empty(result.Issues);
    }

    [Theory]
    [InlineData("Battle")]
    [InlineData("Battles (1)")]
    public async Task A_battle_heading_is_not_a_card(string heading)
    {
        var result = await FileAsync($"{heading}\n1 Sol Ring");
        Assert.Equal((1, 1), (result.CardsResolved, result.CardsTotal));
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task An_explicit_format_is_matched_in_any_case()
    {
        var result = await _import.ImportAsync("owner", new(Text: "1 Sol Ring *CMDR*", Format: "Commander"), default);
        Assert.Equal((Oracle(9), "commander"), (result.Deck.CommanderOracleId, result.Deck.Format));
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task A_format_without_commanders_reports_each_dropped_commander()
    {
        var result = await _import.ImportAsync("owner", new(Text: "1 Sol Ring *CMDR*\n1 Counterspell *CMDR*", Format: "modern"), default);
        Assert.Null(result.Deck.CommanderOracleId);
        Assert.Equal(2, result.Deck.Cards.Count(c => c.Board == "main"));
        Assert.Equal([(1, "commanderNotAllowed"), (2, "commanderNotAllowed")], result.Issues.Select(i => (i.Line, i.Reason)));
    }

    // Some card names end in parentheses; reading them as a set code finds no card.
    [Fact]
    public async Task A_name_that_ends_in_parentheses_is_read_whole()
    {
        var result = await FileAsync("1 Hazmat Suit (Used)");
        Assert.Equal(1, Row(result, 20, "main").Quantity);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task The_cards_language_is_kept()
    {
        var result = await FileAsync("quantity,name,board,language\n1,Sol Ring,main,ja", "deck.csv");
        Assert.Equal("ja", Assert.Single(result.Deck.Cards).Language);
    }

    private sealed class Commands(Action<string>? before = null) : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        private void See(DbCommand command)
        {
            Texts.Add(command.CommandText);
            before?.Invoke(command.CommandText);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return ValueTask.FromResult(result);
        }
    }

    private async Task<ImportDeckResult> ObservedAsync(Commands commands, string list, CancellationToken ct = default)
    {
        using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_connection).AddInterceptors(commands).Options);
        var importer = new DeckImportService(_catalog, new CollectionService(db, _catalog, new CardHistoryService(db)), db, _budget);
        return await importer.ImportAsync("owner", new(Text: list), ct);
    }

    // Adding card by card costs a dozen commands each and holds the write lock for all of them.
    [Fact]
    public async Task A_longer_list_adds_only_its_inserts_to_the_commands()
    {
        var two = new Commands();
        await ObservedAsync(two, "1 Sol Ring\n1 Counterspell");
        var eight = new Commands();
        await ObservedAsync(eight, "1 Sol Ring\n1 Counterspell\n1 Lightning Bolt\n1 Demonic Tutor\n1 Abzan Charm\n1 Viscera Seer\n1 Abraded Bluffs\n1 Abandon the Post");
        // One row and one event for each of the six further cards.
        Assert.Equal(two.Texts.Count + 12, eight.Texts.Count);
    }

    [Fact]
    public async Task Cancelling_at_the_second_insert_leaves_no_deck()
    {
        using var abort = new CancellationTokenSource();
        var inserts = 0;
        var commands = new Commands(text =>
        {
            if (text.Contains("INSERT INTO \"CollectionCards\"", StringComparison.Ordinal) && ++inserts == 2)
                abort.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ObservedAsync(commands, "1 Sol Ring\n1 Counterspell", abort.Token));
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync());
        Assert.False(await _db.CollectionCards.IgnoreQueryFilters().AnyAsync());
    }

    // Without the outer transaction the deck stays behind a failed request, and a retry doubles it.
    [Fact]
    public async Task A_failure_reading_the_new_deck_back_leaves_no_deck()
    {
        var written = false;
        var commands = new Commands(text =>
        {
            written |= text.Contains("INSERT INTO \"CollectionCards\"", StringComparison.Ordinal);
            if (written && text.TrimStart().StartsWith("SELECT", StringComparison.Ordinal))
                throw new TimeoutException("read");
        });
        await Assert.ThrowsAsync<TimeoutException>(() => ObservedAsync(commands, "1 Sol Ring"));
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync());
    }

    // Every difference from adding card by card shows here: rows, prices at add, events, history.
    [Fact]
    public async Task The_batch_writes_what_adding_card_by_card_writes()
    {
        var sol = Id(91);
        AddCardToCollectionRequest[] requests =
        [
            new(Oracle(9), sol, 2),
            new(Oracle(5), Bolt, 0, 0, Board: "side", QuantityEtched: 1),
            new(Oracle(9), sol, 0, 3),
            new(Oracle(9), sol, 1),
            new(Oracle(9), sol, 1, Language: "ja"),
            new(Oracle(8), null, 4),
            new(Oracle(8), null, 1),
        ];
        var service = new CollectionService(_db, _catalog, new CardHistoryService(_db));
        var adds = new List<PreparedCardAdd>();
        foreach (var request in requests)
        {
            var pinned = request.ScryfallId is { } id ? await _catalog.GetLocalByScryfallIdAsync(id, default) : null;
            var display = pinned ?? await _catalog.GetLocalByNameAsync(request.OracleId == Oracle(8) ? "Counterspell" : "Sol Ring", default);
            adds.Add(new(request, pinned, display));
        }

        Guid single;
        using (new DeckHistory(DeckChange.Import))
        {
            await using var tx = await _db.Database.BeginTransactionAsync();
            single = (await service.CreateDeckAsync("owner", new("Same"), default)).Id;
            foreach (var add in adds)
                await service.AddPreparedCardAsync(single, "owner", add, default);
            await tx.CommitAsync();
        }
        _db.ChangeTracker.Clear();
        Guid batch;
        using (new DeckHistory(DeckChange.Import))
            batch = await service.CreateDeckWithCardsAsync("owner", new("Same"), adds, null, default);
        _db.ChangeTracker.Clear();

        Assert.Equal(await StoredAsync(single), await StoredAsync(batch));
    }

    private async Task<List<string>> StoredAsync(Guid deck)
    {
        var rows = (await _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == deck).ToListAsync())
            .Select(c => $"row {c.OracleId} {c.ScryfallId} {c.Board} {c.Language} {c.Quantity}/{c.QuantityFoil}/{c.QuantityEtched} " +
                $"{c.PriceUsdAtAdd}/{c.PriceUsdFoilAtAdd}/{c.PriceUsdEtchedAtAdd} " +
                Regex.Replace(c.FinishMetadataJson, "\\d{4}-\\d\\d-\\d\\dT[^\"]+", "time", RegexOptions.None, TimeSpan.FromSeconds(1)))
            .Order(StringComparer.Ordinal);
        var events = (await _db.CollectionCardEvents.AsNoTracking().Where(e => e.CollectionId == deck).ToListAsync())
            .Select(e => $"event {e.OracleId} {e.ScryfallId} {e.Board} {e.EventType} {e.QuantityDelta}/{e.QuantityFoilDelta}/{e.QuantityEtchedDelta} " +
                $"{e.QuantityAfter}/{e.QuantityFoilAfter}/{e.QuantityEtchedAfter} {e.SetCode} {e.PriceUsd} {e.CollectionName} {e.IsDeck} {e.UserId}")
            .Order(StringComparer.Ordinal);
        var history = (await _db.DeckHistory.AsNoTracking().Where(h => h.DeckId == deck).ToListAsync())
            .Select(h =>
            {
                var before = DeckHistory.Read(h.Before);
                return $"history {h.Kind} {h.Count} {h.From} {h.To} {h.CardName} {h.OracleId} {h.RowId.HasValue} {before.Name} {before.Format} {before.Rows.Length}";
            });
        return [.. rows, .. events, .. history];
    }

    // Dropping the size check, or moving its boundary either way, fails one of these.
    [Theory]
    [InlineData(15, "side")]
    [InlineData(16, "main")]
    public async Task A_second_headerless_block_is_a_sideboard_only_up_to_fifteen_cards(int copies, string board)
    {
        var result = await FileAsync($"2 Lightning Bolt (M11) 149\n\n{copies - 1} Sol Ring (CMR) 472\n1 Counterspell (DMR) 45");
        Assert.Equal(2, Row(result, 5, "main").Quantity);
        Assert.Equal(copies - 1, Row(result, 9, board).Quantity);
        Assert.Equal(1, Row(result, 8, board).Quantity);
    }

    // Refusing at depth 8 instead of past it rejects this file.
    [Fact]
    public async Task Dek_elements_eight_deep_are_still_read()
    {
        var result = await FileAsync("<Deck><Cards Name='Sol Ring' Quantity='1'/><a><b><c><d><e><f><g><h/></g></f></e></d></c></b></a></Deck>", "deck.dek");
        Assert.Equal(1, Row(result, 9, "main").Quantity);
    }

    // Taking the newest printing whatever its finish gives a plain list foil copies, and skips
    // a foil line whose printing does not exist although another printing has foil.
    [Theory]
    [InlineData("1 Sheoldred", 192, 1, 0, null)]
    [InlineData("1 Sheoldred *F*", 191, 0, 1, null)]
    [InlineData("1 Sheoldred (ZZZ) 1", 192, 1, 0, "printingFallback")]
    public async Task The_default_printing_is_the_newest_with_the_lines_finish(
        string line, int printing, int nonfoil, int foil, string? reason)
    {
        var result = await FileAsync(line);
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal((Id(printing), nonfoil, foil), (row.ScryfallId, row.Quantity, row.QuantityFoil));
        Assert.Equal(reason, result.Issues.SingleOrDefault()?.Reason);
    }

    // Using only the first commander or replacing the partner with the third loses these ids.
    [Fact]
    public async Task Inline_commanders_keep_the_first_two_and_report_the_extra_card()
    {
        var result = await FileAsync("1 Sol Ring *CMDR*\n1 Counterspell [Commander]\n1 Lightning Bolt *CMDR*");
        Assert.Equal((Oracle(9), Oracle(8)), (result.Deck.CommanderOracleId, result.Deck.SecondaryCommanderOracleId));
        Assert.Equal(1, Row(result, 5, "main").Quantity);
        Assert.Equal(new DeckImportIssue(3, "1 Lightning Bolt *CMDR*", "extraCommander"), Assert.Single(result.Issues));
    }

    // Ignoring number, substituting a different finish or truncating quantity changes the stored copies.
    [Fact]
    public async Task Fallback_is_a_warning_but_an_impossible_finish_or_bad_count_skips_the_line()
    {
        var bad = new string('x', 201);
        var result = await FileAsync($"  2 Lightning Bolt (CLB) 999 *F*  \n1 Mountain (LEA) 290 *E*\n100 Sol Ring\n{bad}\n99 Sol Ring");
        Assert.Equal((2, 5, 3), (result.CardsResolved, result.CardsTotal, result.UnresolvedCards.Count));
        Assert.Equal(2, result.Deck.Cards.Length);
        var bolt = Row(result, 5, "main");
        Assert.Equal((Bolt, 0, 2), (bolt.ScryfallId, bolt.Quantity, bolt.QuantityFoil));
        Assert.Equal(99, Row(result, 9, "main").Quantity);
        Assert.Equal([
            new DeckImportIssue(1, "  2 Lightning Bolt (CLB) 999 *F*  ", "printingFallback"),
            new DeckImportIssue(2, "1 Mountain (LEA) 290 *E*", "finish"),
            new DeckImportIssue(3, "100 Sol Ring", "quantity"),
            new DeckImportIssue(4, bad[..200], "invalid"),
        ], result.Issues);
    }

    // Dropping board, CatID, collector number, either finish or a commander breaks a round trip.
    [Theory]
    [InlineData("text")]
    [InlineData("arena")]
    [InlineData("moxfield")]
    [InlineData("mtgo")]
    [InlineData("csv")]
    public async Task Each_real_export_preserves_every_field_the_format_carries(string format)
    {
        var source = await FileAsync("""
            Commander
            1 Chatterfang, Squirrel General
            1 Millicent, Restless Revenant
            Deck
            1 Refuse // Cooperate (HOU) 156
            2 Lightning Bolt (CLB) 401 *E*
            1 Lightning Bolt (CLB) 401 *F*
            Sideboard
            2 Sol Ring
            Maybeboard
            1 Counterspell
            """);
        Assert.Empty(source.Issues);
        var file = DeckExportService.Format(source.Deck, format);
        var result = await FileAsync(file.Content, file.FileName);
        Assert.Empty(result.Issues);
        var mtgo = format == "mtgo";
        var exact = format is "moxfield" or "csv";
        Assert.Equal(mtgo ? null : Oracle(2), result.Deck.CommanderOracleId);
        Assert.Equal(mtgo ? null : Oracle(1), result.Deck.SecondaryCommanderOracleId);
        Assert.Equal(1, Row(result, 1, mtgo ? "side" : "main").Quantity);
        Assert.Equal(1, Row(result, 2, mtgo ? "side" : "main").Quantity);
        Assert.Equal(2, Row(result, 9, "side").Quantity);
        var maybe = !mtgo && format != "arena";
        Assert.Equal(maybe ? 6 : 5, result.Deck.Cards.Length);
        if (maybe)
            Assert.Equal(1, Row(result, 8, "maybe").Quantity);
        Assert.Equal(Id(mtgo || exact ? 172 : 171), Row(result, 17, "main").ScryfallId);
        var bolt = Row(result, 5, "main");
        Assert.Equal(exact ? Id(51) : Bolt, bolt.ScryfallId);
        Assert.Equal(exact ? (0, 1, 2) : (3, 0, 0), (bolt.Quantity, bolt.QuantityFoil, bolt.QuantityEtched));
    }

    // Bypassing the collection column maps loses Simple Name, Edition, Count or the quoted names.
    [Theory]
    [InlineData("manabox.csv", 6, 3, 2)]
    [InlineData("archidekt.csv", 5, 9, 1)]
    [InlineData("moxfield.csv", 4, 7, 2)]
    [InlineData("tcgplayer.csv", 5, 15, 2)]
    public async Task Collection_export_columns_are_read_by_deck_uploads(string file, int resolved, int oracle, int foils)
    {
        var result = await FileAsync(Fixture(file), file);
        Assert.Equal(resolved, result.CardsResolved);
        Assert.Equal(foils, Row(result, oracle, "main").QuantityFoil);
    }

    // Matching by set alone would put all three copies on CLB 187. Substituting nonfoil loses the foil.
    [Fact]
    public async Task Two_printings_in_one_set_keep_separate_rows_and_finishes()
    {
        var result = await FileAsync("1 Lightning Bolt (CLB) 187\n2 Lightning Bolt (CLB) 401 *F*");
        Assert.Empty(result.Issues);
        Assert.Equal(2, result.Deck.Cards.Length);
        var first = Assert.Single(result.Deck.Cards, c => c.ScryfallId == Bolt);
        var second = Assert.Single(result.Deck.Cards, c => c.ScryfallId == Id(51));
        Assert.Equal((1, 0), (first.Quantity, first.QuantityFoil));
        Assert.Equal((0, 2), (second.Quantity, second.QuantityFoil));
    }

    // Taking the newest printing unconditionally would reject the first line. Ignoring the
    // selected set would turn the second into another foil. Assuming regular loses the third.
    [Fact]
    public async Task Finish_only_selects_a_compatible_printing_without_overriding_a_pin()
    {
        var result = await FileAsync("1 Mountain *F*\n1 Mountain (LEA) 290 *F*\n2 Mountain (M11) 242");
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal((Id(182), 0, 3), (row.ScryfallId, row.Quantity, row.QuantityFoil));
        Assert.Equal(new DeckImportIssue(2, "1 Mountain (LEA) 290 *F*", "finish"), Assert.Single(result.Issues));
    }

    // Counting records instead of physical lines shifts the errors after the embedded newline.
    [Fact]
    public async Task Csv_reports_bad_rows_and_preserves_the_pinned_printing()
    {
        var result = await FileAsync($"quantity,name,board,finish,scryfallId,categories\n1,Lightning Bolt,side,foil,{Id(52)},\"a\nb\"\n100,Sol Ring,main,foil,,\n1,Sol Ring,other,foil,,\nbroken", "deck.csv");
        Assert.Equal(Id(52), Row(result, 5, "side").ScryfallId);
        Assert.Equal([
            new DeckImportIssue(4, "100,Sol Ring,main,foil,,", "quantity"),
            new DeckImportIssue(5, "1,Sol Ring,other,foil,,", "board"),
            new DeckImportIssue(6, "broken", "invalid"),
        ], result.Issues);
    }

    // Allowing DTDs, ignoring the root or dropping the depth guard accepts one of these documents.
    [Theory]
    [InlineData("<!DOCTYPE Deck [<!ENTITY card 'Sol Ring'>]><Deck><Cards Name='&card;' Quantity='1'/></Deck>")]
    [InlineData("<Deck><a><b><c><d><e><f><g><h><i/></h></g></f></e></d></c></b></a></Deck>")]
    [InlineData("<Other/>")]
    [InlineData("<Deck><Cards Name='Sol Ring' Quantity='1'/></Bad>")]
    public async Task Bad_dek_is_refused_before_writing(string xml)
    {
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => FileAsync(xml, "deck.dek"));
        Assert.Equal("The file is not a valid MTGO deck.", error.Message);
        Assert.False(await _db.Collections.AnyAsync());
    }

    // Changing the row check to >= refuses the 5,000th report.
    [Fact]
    public async Task Uploads_allow_five_thousand_card_rows_and_refuse_the_next()
    {
        var list = string.Concat(Enumerable.Repeat("100 Sol Ring\n", 5000));
        var result = await FileAsync(list);
        Assert.Equal(5000, result.Issues.Count);
        Assert.Equal(5000, result.Issues[^1].Line);
        var error = await Assert.ThrowsAsync<InvalidRequestException>(() => FileAsync(list + "1 Sol Ring"));
        Assert.Equal("A file can have at most 5,000 card rows. Split it and import each part.", error.Message);
        Assert.Single(await _db.Collections.ToListAsync());
    }

    // Trusting CatID blindly, clamping a quantity or ignoring Sideboard changes these rows.
    [Fact]
    public async Task Mtgo_reports_unknown_catalog_ids_and_invalid_counts_on_their_source_lines()
    {
        const string xml = """
            <Deck>
              <Cards CatID="999" Quantity="2" Sideboard="true" Name="Sol Ring" />
              <Cards CatID="0" Quantity="100" Sideboard="false" Name="Mountain" />
            </Deck>
            """;
        var result = await FileAsync(xml, "cards.DEK");
        Assert.Equal(Id(91), Row(result, 9, "side").ScryfallId);
        Assert.Equal((1, 2), (result.CardsResolved, result.CardsTotal));
        Assert.Equal([(2, "printingFallback"), (3, "quantity")], result.Issues.Select(i => (i.Line, i.Reason)));
    }

    // Writing the rows in separate saves leaves the deck, first row, events and Import revision.
    [Fact]
    public async Task A_failure_on_the_second_insert_rolls_back_the_entire_import()
    {
        await _db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_second BEFORE INSERT ON CollectionCards
            WHEN EXISTS (SELECT 1 FROM CollectionCards)
            BEGIN SELECT RAISE(ABORT, 'stop'); END;
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => FileAsync("1 Sol Ring\n1 Lightning Bolt"));
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync());
        Assert.False(await _db.CollectionCards.IgnoreQueryFilters().AnyAsync());
        Assert.False(await _db.CollectionCardEvents.AnyAsync());
        Assert.False(await _db.DeckHistory.AnyAsync());
    }
}

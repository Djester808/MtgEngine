using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.ImportCatalog;

namespace MtgEngine.Api.Tests;

public sealed class DeckImportFileTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly DeckImportLookupBudget _budget = new(Options.Create(new DeckImportOptions { LiveLookupsPerImport = 0 }));
    private readonly DeckImportService _import;

    public DeckImportFileTests()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var catalog = Samples()
            .Add(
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
        _import = new DeckImportService(catalog, new CollectionService(_db, catalog, new CardHistoryService(_db)), _db, _budget);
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
        Assert.Empty(result.Issues);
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

    // Removing the outer transaction leaves the deck, first row, events and Import revision.
    [Fact]
    public async Task A_failure_on_the_second_insert_rolls_back_the_entire_import()
    {
        await _db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_second BEFORE INSERT ON CollectionCards
            WHEN EXISTS (SELECT 1 FROM CollectionCards)
            BEGIN SELECT RAISE(ABORT, 'stop'); END;
            """);
        await Assert.ThrowsAsync<InvalidResourceStateException>(() => FileAsync("1 Sol Ring\n1 Lightning Bolt"));
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync());
        Assert.False(await _db.CollectionCards.IgnoreQueryFilters().AnyAsync());
        Assert.False(await _db.CollectionCardEvents.AnyAsync());
        Assert.False(await _db.DeckHistory.AnyAsync());
    }
}

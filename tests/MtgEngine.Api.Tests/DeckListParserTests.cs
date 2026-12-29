using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The plain-text importer takes arbitrary pasted input, so the parser has to
/// survive hostile quantities without a 500 and without inventing card names.
/// </summary>
public class DeckListParserTests
{
    [Theory]
    [InlineData("4 Lightning Bolt", 4)]
    [InlineData("4x Lightning Bolt", 4)]
    [InlineData("Lightning Bolt", 1)]
    [InlineData("0 Lightning Bolt", 1)]    // zero clamps up — a listed card exists at least once
    [InlineData("99 Lightning Bolt", 99)]
    public void Quantities_parse_up_to_the_per_line_limit(string line, int expectedQty)
    {
        var result = DeckListParser.Parse(line);
        var (qty, name) = Assert.Single(result.Cards);
        Assert.Equal(expectedQty, qty);
        Assert.Equal("Lightning Bolt", name);
    }

    // Clamping even an overflowing count to 99 would add a card here.
    [Theory]
    [InlineData("100")]
    [InlineData("99999999999")]
    public void Too_many_copies_are_reported_without_adding_the_line(string count)
    {
        var result = DeckListParser.Parse($"{count} Sol Ring");
        Assert.Empty(result.Cards);
        Assert.Equal("quantity", Assert.Single(result.Lines).Error);
    }

    [Fact]
    public void CommanderSection_TagsTheFirstCard()
    {
        var result = DeckListParser.Parse("Commander\n1 Krenko, Mob Boss\n\nDeck\n40 Mountain");
        Assert.Equal("Krenko, Mob Boss", result.CommanderName);
        Assert.Equal("commander", result.DetectedFormat);
        Assert.Equal(2, result.Cards.Count);
    }

    [Fact]
    public void SetNotation_And_Comments_AreStripped()
    {
        var result = DeckListParser.Parse("// my deck\n3 Shock (M21) 159\n# note");
        var (qty, name) = Assert.Single(result.Cards);
        Assert.Equal(3, qty);
        Assert.Equal("Shock", name);
    }

    [Theory]
    [InlineData("1 Lightning Bolt [SLD] 84", 1, "Lightning Bolt", "SLD", "84", "nonfoil")]
    [InlineData("1 Lightning Bolt [SLD]", 1, "Lightning Bolt", "SLD", null, "nonfoil")]
    [InlineData("3x Shock (M21) 159 *F*", 3, "Shock", "M21", "159", "foil")]
    [InlineData("Shock (M21) *E*", null, "Shock", "M21", null, "etched")]
    [InlineData("2 Sol Ring", 2, "Sol Ring", null, null, "nonfoil")]
    public void Line_reads_count_name_printing_and_finish(string line, int? qty, string name, string? set, string? number, string finish) =>
        Assert.Equal(new DeckListLine.Parsed(qty, name, set, number, finish, false), DeckListLine.Parse(line));

    // Reading the commander marker last hides either the number or the finish.
    [Theory]
    [InlineData("1 Sol Ring (CMR) 472 *E* [Commander]")]
    [InlineData("1 Sol Ring (CMR) 472 *CMDR* *E*")]
    public void Commander_markers_keep_printing_and_finish(string line) =>
        Assert.Equal(new DeckListLine.Parsed(1, "Sol Ring", "CMR", "472", "etched", true), DeckListLine.Parse(line));

    [Fact]
    public void Commander_marker_in_brackets_is_not_a_mass_entry_set()
    {
        var card = DeckListLine.Parse("1 Atraxa, Praetors' Voice [Commander]");
        Assert.Equal(("Atraxa, Praetors' Voice", null, true), (card!.Name, card.SetCode, card.IsCommander));
    }

    [Fact]
    public void Commander_marker_is_read_in_any_case_and_anywhere_in_the_line()
    {
        var card = DeckListLine.Parse("2 *cmdr* Atraxa, Praetors' Voice");
        Assert.Equal((2, "Atraxa, Praetors' Voice", true), (card!.Quantity, card.Name, card.IsCommander));
    }

    [Theory]
    [InlineData("*CMDR*")]
    [InlineData("[Commander]")]
    public void Line_with_only_markers_names_no_card(string line) =>
        Assert.Null(DeckListLine.Parse(line));

    [Fact]
    public void Mass_entry_printing_is_stripped_from_a_deck_line()
    {
        var (qty, name) = Assert.Single(DeckListParser.Parse("4 Lightning Bolt [SLD] 84").Cards);
        Assert.Equal((4, "Lightning Bolt"), (qty, name));
    }
}

/// <summary>
/// Board is a free string on the wire; everything unrecognised lands in "main"
/// so casing or a bogus value can never strand cards on an invisible board.
/// </summary>
public class CollectionBoardTests
{
    [Theory]
    [InlineData(null, "main")]
    [InlineData("", "main")]
    [InlineData("main", "main")]
    [InlineData("Main", "main")]
    [InlineData("  SIDE  ", "side")]
    [InlineData("maybe", "maybe")]
    [InlineData("sideboard", "main")] // not in the whitelist → main
    public void NormalizeBoard_WhitelistsAndDefaults(string? input, string expected) =>
        Assert.Equal(expected, CollectionService.NormalizeBoard(input));
}

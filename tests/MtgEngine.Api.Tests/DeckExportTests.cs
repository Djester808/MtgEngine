using System.Xml.Linq;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <see cref="DeckExportService.Format"/> for each format: the exact text, which board every copy
/// lands on, where the commander goes, and that the app's own importer reads the lists back.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class DeckExportTests
{
    private const string AtraxaId = "d0d33d52-3d28-4635-b985-51e126289259";

    private static CollectionCardDto Row(string name, int quantity, string board = "main", int foil = 0, int etched = 0,
        string? oracleId = null, string? scryfallId = null, string? set = null, string? number = null, int? mtgoId = null, string? back = null, string? layout = null) => new()
        {
            Id = Guid.NewGuid(),
            OracleId = oracleId ?? Guid.NewGuid().ToString(),
            ScryfallId = scryfallId,
            Quantity = quantity,
            QuantityFoil = foil,
            QuantityEtched = etched,
            Board = board,
            CardDetails = new CardDto
            {
                Name = name,
                Layout = layout,
                SetCode = set,
                CollectorNumber = number,
                ImageUriNormalBack = back,
                Prices = mtgoId is null ? null : new CardPricesDto { MtgoId = mtgoId },
            },
        };

    /// <summary>
    /// A commander deck with every board: the commander row holds two copies (one of them is the
    /// commander), a pinned foil printing, a split card, a double-faced card and a maybeboard.
    /// </summary>
    private static DeckDetailDto Deck() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Atraxa & Friends",
        Format = "commander",
        CommanderOracleId = AtraxaId,
        Cards =
        [
            Row("Sol Ring", 1, foil: 1, scryfallId: "p-sol", set: "c21", number: "263", mtgoId: 91234),
            Row("Atraxa, Praetors' Voice", 2, oracleId: AtraxaId, scryfallId: "p-atraxa", set: "2x2", number: "190"),
            Row("Refuse // Cooperate", 1, layout: "split"),
            Row("Delver of Secrets // Insectile Aberration", 3, back: "https://example.test/back.jpg"),
            Row("Negate", 2, board: "side", etched: 1, scryfallId: "p-negate", set: "m21", number: "A-59"),
            // Unpinned: the catalog shows a default printing, but the deck never chose one.
            Row("Forest", 7, board: "maybe", set: "lea", number: "294"),
        ],
    };

    private static string Export(DeckDetailDto deck, string format) => DeckExportService.Format(deck, format).Content;

    [Fact]
    public void Plain_text_lists_every_board_under_its_header_with_the_commander_copy_on_its_own()
    {
        Assert.Equal(
            "Commander\n1 Atraxa, Praetors' Voice\n\n" +
            "Deck\n1 Atraxa, Praetors' Voice\n3 Delver of Secrets // Insectile Aberration\n1 Refuse // Cooperate\n2 Sol Ring\n\n" +
            "Sideboard\n3 Negate\n\n" +
            "Maybeboard\n7 Forest\n",
            Export(Deck(), "text"));
    }

    [Fact]
    public void Arena_names_the_deck_in_About_uses_front_faces_and_leaves_out_the_maybeboard()
    {
        Assert.Equal(
            "About\nName Atraxa & Friends\n\n" +
            "Commander\n1 Atraxa, Praetors' Voice\n\n" +
            "Deck\n1 Atraxa, Praetors' Voice\n3 Delver of Secrets\n1 Refuse\n2 Sol Ring\n\n" +
            "Sideboard\n3 Negate\n",
            Export(Deck(), "arena"));
    }

    [Fact]
    public void Arena_always_writes_the_Deck_section_and_keeps_the_About_name_on_one_line()
    {
        var deck = new DeckDetailDto { Name = "Two\r\nlines", Cards = [Row("Negate", 1, board: "side")] };

        Assert.Equal("About\nName Two  lines\n\nDeck\n\nSideboard\n1 Negate\n", Export(deck, "arena"));
    }

    [Fact]
    public void Moxfield_writes_one_line_per_finish_with_the_printing_and_finish_marker()
    {
        Assert.Equal(
            "Commander\n1 Atraxa, Praetors' Voice (2X2) 190\n\n" +
            "Deck\n1 Atraxa, Praetors' Voice (2X2) 190\n3 Delver of Secrets // Insectile Aberration\n1 Refuse // Cooperate\n" +
            "1 Sol Ring (C21) 263\n1 Sol Ring (C21) 263 *F*\n\n" +
            "Sideboard\n2 Negate (M21) A-59\n1 Negate (M21) A-59 *E*\n\n" +
            "Maybeboard\n7 Forest\n",
            Export(Deck(), "moxfield"));
    }

    [Fact]
    public void A_foil_only_commander_row_gives_the_commander_its_foil_copy()
    {
        var deck = new DeckDetailDto
        {
            CommanderOracleId = AtraxaId,
            Cards = [Row("Atraxa, Praetors' Voice", 0, foil: 1, oracleId: AtraxaId, scryfallId: "p", set: "2x2", number: "190")],
        };

        Assert.Equal("Commander\n1 Atraxa, Praetors' Voice (2X2) 190 *F*\n", Export(deck, "moxfield"));
    }

    [Fact]
    public void An_etched_only_commander_row_gives_the_commander_its_etched_copy()
    {
        var deck = new DeckDetailDto
        {
            CommanderOracleId = AtraxaId,
            Cards = [Row("Atraxa, Praetors' Voice", 0, etched: 1, oracleId: AtraxaId)],
        };

        Assert.Equal("Commander\n1 Atraxa, Praetors' Voice *E*\n", Export(deck, "moxfield"));
    }

    [Fact]
    public void Partner_commanders_both_leave_the_deck_but_a_sideboard_copy_of_the_commander_does_not()
    {
        const string partnerId = "11111111-1111-1111-1111-111111111111";
        var deck = new DeckDetailDto
        {
            CommanderOracleId = AtraxaId,
            SecondaryCommanderOracleId = partnerId,
            Cards =
            [
                Row("Atraxa, Praetors' Voice", 1, board: "side", oracleId: AtraxaId),
                Row("Thrasios, Triton Hero", 1, oracleId: partnerId),
                Row("Atraxa, Praetors' Voice", 1, oracleId: AtraxaId),
            ],
        };

        Assert.Equal(
            "Commander\n1 Atraxa, Praetors' Voice\n1 Thrasios, Triton Hero\n\nSideboard\n1 Atraxa, Praetors' Voice\n",
            Export(deck, "text"));
    }

    [Fact]
    public void Mtgo_dek_matches_the_client_layout_with_the_commander_in_the_sideboard()
    {
        var dek = Export(Deck(), "mtgo");

        Assert.Equal(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<Deck xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n" +
            "  <NetDeckID>0</NetDeckID>\r\n" +
            "  <PreconstructedDeckID>0</PreconstructedDeckID>\r\n" +
            "  <Cards CatID=\"0\" Quantity=\"1\" Sideboard=\"true\" Name=\"Atraxa, Praetors&apos; Voice\" />\r\n" +
            "  <Cards CatID=\"0\" Quantity=\"1\" Sideboard=\"false\" Name=\"Atraxa, Praetors&apos; Voice\" />\r\n" +
            "  <Cards CatID=\"0\" Quantity=\"3\" Sideboard=\"false\" Name=\"Delver of Secrets\" />\r\n" +
            "  <Cards CatID=\"0\" Quantity=\"1\" Sideboard=\"false\" Name=\"Refuse/Cooperate\" />\r\n" +
            "  <Cards CatID=\"91234\" Quantity=\"2\" Sideboard=\"false\" Name=\"Sol Ring\" />\r\n" +
            "  <Cards CatID=\"0\" Quantity=\"3\" Sideboard=\"true\" Name=\"Negate\" />\r\n" +
            "</Deck>\r\n",
            dek);
    }

    [Fact]
    public void Mtgo_dek_escapes_names_into_well_formed_xml()
    {
        var deck = new DeckDetailDto { Cards = [Row("Ach! Hans, Run! <\"&\">", 1)] };

        var card = XDocument.Parse(Export(deck, "mtgo")).Root!.Element("Cards")!;

        Assert.Equal("Ach! Hans, Run! <\"&\">", card.Attribute("Name")!.Value);
    }

    // Dropping the fallback writes 0 for the paper-only printing; letting it win moves Sol Ring to another printing.
    [Theory]
    [InlineData(91234, 555, "91234")]
    [InlineData(null, 555, "555")]
    [InlineData(null, null, "0")]
    public void Mtgo_catid_is_the_printings_own_then_another_printings_then_zero(int? own, int? another, string expected)
    {
        var row = Row("Sol Ring", 1, oracleId: "sol-ring", scryfallId: "p-sol", mtgoId: own);

        var file = DeckExportService.Format(new DeckDetailDto { Cards = [row] }, "mtgo", id => id == "sol-ring" ? another : -1);

        Assert.Equal(expected, XDocument.Parse(file.Content).Root!.Element("Cards")!.Attribute("CatID")!.Value);
    }

    // Spellings from real MTGO exports (magefree/mage Mage.Tests/src/test/data/importer/testdeck.dek):
    // "Murderous Rider" (adventure), "Nezumi Shortfang" (flip), "Kessig Prowler" (transform),
    // "Riverglide Pathway" (modal_dfc), "Refuse/Cooperate" and "Dead/Gone" (split). A Room keeps its spaces in
    // MTGO's published deck lists. The types are the ones a guess from types would get wrong.
    [Theory]
    [InlineData("split", "Dead // Gone", CardTypeDto.Creature, "Dead/Gone", "Aura")]
    [InlineData("split", "Unholy Annex // Ritual Chamber", CardTypeDto.Enchantment, "Unholy Annex // Ritual Chamber", "Room")]
    [InlineData("adventure", "Murderous Rider // Swift End", CardTypeDto.Instant, "Murderous Rider")]
    [InlineData("flip", "Nezumi Shortfang // Stabwhisker the Odious", CardTypeDto.Instant, "Nezumi Shortfang")]
    [InlineData("transform", "Kessig Prowler // Sinuous Predator", CardTypeDto.Instant, "Kessig Prowler")]
    [InlineData("modal_dfc", "Riverglide Pathway // Lavaglide Pathway", CardTypeDto.Instant, "Riverglide Pathway")]
    [InlineData("prepare", "Front Half // Spell Half", CardTypeDto.Instant, "Front Half")]
    public void Mtgo_dek_names_a_card_by_its_layout_and_not_its_types(string layout, string name, CardTypeDto type, string expected, params string[] subtypes)
    {
        var row = Row(name, 1);
        row = row with { CardDetails = row.CardDetails! with { Layout = layout, CardTypes = [type], Subtypes = subtypes } };

        var card = XDocument.Parse(Export(new DeckDetailDto { Cards = [row] }, "mtgo")).Root!.Element("Cards")!;

        Assert.Equal(expected, card.Attribute("Name")!.Value);
    }

    [Fact]
    public void Csv_has_one_quoted_row_per_finish_with_its_board_and_blank_printing_when_unpinned()
    {
        var deck = Deck();
        var csv = Export(deck, "csv").Split("\r\n");
        var atraxa = deck.Cards[1];

        Assert.Equal("quantity,name,board,setCode,collectorNumber,finish,scryfallId,oracleId,categories", csv[0]);
        Assert.Equal($"\"1\",\"Atraxa, Praetors' Voice\",\"commander\",\"2x2\",\"190\",\"nonfoil\",\"p-atraxa\",\"{atraxa.OracleId}\",\"\"", csv[1]);
        Assert.Equal($"\"1\",\"Atraxa, Praetors' Voice\",\"main\",\"2x2\",\"190\",\"nonfoil\",\"p-atraxa\",\"{atraxa.OracleId}\",\"\"", csv[2]);
        Assert.Equal($"\"1\",\"Sol Ring\",\"main\",\"c21\",\"263\",\"foil\",\"p-sol\",\"{deck.Cards[0].OracleId}\",\"\"", csv[6]);
        Assert.Equal($"\"1\",\"Negate\",\"side\",\"m21\",\"A-59\",\"etched\",\"p-negate\",\"{deck.Cards[4].OracleId}\",\"\"", csv[8]);
        Assert.Equal($"\"7\",\"Forest\",\"maybe\",\"\",\"\",\"nonfoil\",\"\",\"{deck.Cards[5].OracleId}\",\"\"", csv[9]);
        Assert.Equal("", csv[10]);
        Assert.Equal(11, csv.Length);
    }

    [Fact]
    public void Csv_neutralises_formulas_and_doubles_quotes_through_the_shared_cell()
    {
        var deck = new DeckDetailDto { Cards = [Row("-Hans \"Run\"", 1, set: "x", scryfallId: "p", number: "1")] };

        Assert.Contains("\"'-Hans \"\"Run\"\"\"", Export(deck, "csv"));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("moxfield")]
    [InlineData("csv")]
    public void Every_copy_on_every_board_is_exported(string format)
    {
        var deck = Deck();
        var expected = deck.Cards.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched);

        Assert.Equal(expected, CopiesIn(Export(deck, format)));
    }

    [Theory]
    [InlineData("arena")]
    [InlineData("mtgo")]
    public void Formats_without_a_maybeboard_export_every_other_copy(string format)
    {
        var deck = Deck();
        var expected = deck.Cards.Where(c => c.Board != "maybe").Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched);

        Assert.Equal(expected, CopiesIn(Export(deck, format)));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("arena")]
    [InlineData("moxfield")]
    public void The_importer_reads_each_text_format_back_to_the_same_cards_and_commander(string format)
    {
        var deck = Deck();
        var parsed = DeckListParser.Parse(Export(deck, format));
        var arena = format == "arena";
        string Named(string name) => arena && name.Contains(" // ", StringComparison.Ordinal) ? name[..name.IndexOf(" // ", StringComparison.Ordinal)] : name;
        var expected = deck.Cards.Where(c => !arena || c.Board != "maybe")
            .GroupBy(c => Named(c.CardDetails!.Name))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched));

        var read = parsed.Cards.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.Sum(c => c.Qty));

        Assert.Equal(expected.OrderBy(p => p.Key), read.OrderBy(p => p.Key));
        Assert.Equal("Atraxa, Praetors' Voice", parsed.CommanderName);
        Assert.Equal("commander", parsed.DetectedFormat);
    }

    [Fact]
    public void The_importer_takes_the_deck_name_from_an_Arena_About_section()
    {
        var parsed = DeckListParser.Parse(Export(Deck(), "arena"));

        Assert.Equal("Atraxa & Friends", parsed.DeckName);
        Assert.DoesNotContain(parsed.Cards, c => c.Name.StartsWith("Name", StringComparison.Ordinal));
    }

    [Fact]
    public void The_About_name_is_the_first_Name_line_cut_to_two_hundred_characters_and_only_inside_About()
    {
        var parsed = DeckListParser.Parse($"About\nName {new string('x', 250)}\nName Second\n\nDeck\nName Tag Team\n");

        Assert.Equal(new string('x', 200), parsed.DeckName);
        // Outside About, "Name Tag Team" is a card line like any other.
        Assert.Equal([(1, "Name Tag Team")], parsed.Cards);
    }

    [Fact]
    public void A_list_without_About_has_no_deck_name()
    {
        Assert.Null(DeckListParser.Parse("Deck\n4 Shock\n").DeckName);
    }

    [Fact]
    public void A_bare_list_with_no_headers_is_all_cards()
    {
        var parsed = DeckListParser.Parse("4 Shock\nName Tag Team\n");

        Assert.Equal([(4, "Shock"), (1, "Name Tag Team")], parsed.Cards);
        Assert.Null(parsed.CommanderName);
    }

    [Fact]
    public void A_blank_line_ends_the_Commander_section_after_its_card()
    {
        Assert.Equal("Shock", DeckListParser.Parse("Commander\n\n4 Shock\n").CommanderName);
        Assert.Equal([(1, "Shock")], DeckListParser.Parse("Commander\n1 Shock\n\n1 Opt\n").Lines
            .Where(l => l.Cells!.Board == "commander").Select(l => (l.Cells!.Quantity, l.Cells!.Name)));
        Assert.Null(DeckListParser.Parse("\n4 Shock\n").CommanderName);
    }

    [Fact]
    public void About_ends_at_the_blank_line_and_only_its_Name_line_names_the_deck()
    {
        var parsed = DeckListParser.Parse("About\nFormat Brawl\nName Mono Red\n\n4 Shock\n");

        Assert.Equal("Mono Red", parsed.DeckName);
        Assert.Equal([(4, "Shock")], parsed.Cards);
    }

    [Fact]
    public void A_commander_row_with_no_copies_writes_no_commander()
    {
        var deck = new DeckDetailDto { CommanderOracleId = AtraxaId, Cards = [Row("Atraxa, Praetors' Voice", 0, oracleId: AtraxaId)] };

        Assert.Equal("", Export(deck, "text"));
    }

    [Fact]
    public void Two_printings_of_the_commander_give_one_commander_copy_and_keep_the_rest_in_the_deck()
    {
        var deck = new DeckDetailDto
        {
            CommanderOracleId = AtraxaId,
            Cards =
            [
                Row("Atraxa, Praetors' Voice", 1, oracleId: AtraxaId, scryfallId: "p1", set: "2x2", number: "190"),
                Row("Atraxa, Praetors' Voice", 1, oracleId: AtraxaId, scryfallId: "p2", set: "cm2", number: "10"),
            ],
        };

        var lines = Export(deck, "moxfield").Split('\n');

        Assert.Equal("Commander", lines[0]);
        Assert.StartsWith("1 Atraxa, Praetors' Voice (", lines[1]);
        Assert.Equal("", lines[2]);
        Assert.Equal("Deck", lines[3]);
        Assert.StartsWith("1 Atraxa, Praetors' Voice (", lines[4]);
        Assert.NotEqual(lines[1], lines[4]);
    }

    [Fact]
    public void An_etched_only_row_keeps_its_copies()
    {
        var deck = new DeckDetailDto { Cards = [Row("Sol Ring", 0, etched: 2)] };

        Assert.Equal("Deck\n2 Sol Ring *E*\n", Export(deck, "moxfield"));
    }

    [Fact]
    public void Rows_with_the_same_name_keep_a_stable_order_by_row_id()
    {
        var first = Row("Forest", 1, scryfallId: "a", set: "one", number: "1") with { Id = new Guid("00000000-0000-0000-0000-000000000001") };
        var second = Row("Forest", 1, scryfallId: "b", set: "two", number: "2") with { Id = new Guid("00000000-0000-0000-0000-000000000002") };

        Assert.Equal("Deck\n1 Forest (ONE) 1\n1 Forest (TWO) 2\n", Export(new DeckDetailDto { Cards = [second, first] }, "moxfield"));
    }

    [Theory]
    [InlineData("1 Sol Ring (C21) 263 *F*")]
    [InlineData("1 Sol Ring (C21) 263 *E*")]
    [InlineData("1 Sol Ring (SLD) 123★")]
    [InlineData("1 Sol Ring (NEO) A-232")]
    [InlineData("1 Sol Ring (C21)")]
    [InlineData("1 Sol Ring *F*")]
    public void A_printing_and_finish_marker_are_not_part_of_the_name(string line)
    {
        Assert.Equal([(1, "Sol Ring")], DeckListParser.Parse(line).Cards);
    }

    [Theory]
    [InlineData("Atraxa & Friends", "text", "Atraxa-Friends.txt")]
    [InlineData("Atraxa & Friends", "arena", "Atraxa-Friends-arena.txt")]
    [InlineData("Atraxa & Friends", "moxfield", "Atraxa-Friends-moxfield.txt")]
    [InlineData("Atraxa & Friends", "mtgo", "Atraxa-Friends.dek")]
    [InlineData("Atraxa & Friends", "csv", "Atraxa-Friends.csv")]
    [InlineData(" ?! ", "text", "deck.txt")]
    [InlineData("Ünïcode Deck 2", "text", "Ünïcode-Deck-2.txt")]
    public void The_file_is_named_after_the_deck(string name, string format, string file)
    {
        Assert.Equal(file, DeckExportService.Format(new DeckDetailDto { Name = name }, format).FileName);
    }

    [Fact]
    public void A_long_deck_name_is_cut_to_sixty_characters_without_a_trailing_hyphen()
    {
        var name = new string('a', 59) + " b" + new string('c', 20);

        Assert.Equal(new string('a', 59) + ".txt", DeckExportService.Format(new DeckDetailDto { Name = name }, "text").FileName);
    }

    [Theory]
    [InlineData("text", "text/plain; charset=utf-8")]
    [InlineData("arena", "text/plain; charset=utf-8")]
    [InlineData("moxfield", "text/plain; charset=utf-8")]
    [InlineData("mtgo", "application/xml; charset=utf-8")]
    [InlineData("csv", "text/csv; charset=utf-8")]
    public void Each_format_has_its_content_type(string format, string type)
    {
        Assert.Equal(type, DeckExportService.Format(new DeckDetailDto(), format).ContentType);
    }

    /// <summary>Copies named in an export, read from its quantity fields whatever the format.</summary>
    private static int CopiesIn(string export)
    {
        if (export.StartsWith("<?xml", StringComparison.Ordinal))
            return XDocument.Parse(export).Root!.Elements("Cards").Sum(c => int.Parse(c.Attribute("Quantity")!.Value));
        if (export.StartsWith("quantity,", StringComparison.Ordinal))
            return export.Split("\r\n").Skip(1).Where(l => l.Length > 0).Sum(l => int.Parse(l.Split(',')[0].Trim('"')));
        return export.Split('\n').Where(l => l.Length > 0 && char.IsDigit(l[0])).Sum(l => int.Parse(l[..l.IndexOf(' ')]));
    }
}

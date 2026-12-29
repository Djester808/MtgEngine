using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// How each source's export is recognised and how its cells become a card row (#116). The header
/// rows are the ones the published sample exports carry (see <see cref="CollectionImportFormat"/>).
/// </summary>
public sealed class CollectionImportFormatTests
{
    private const string ManaBoxBinder = "Name,Set code,Set name,Collector number,Foil,Rarity,Quantity,ManaBox ID,Scryfall ID,Purchase price,Misprint,Altered,Condition,Language,Purchase price currency";
    private const string Moxfield = "Count,Tradelist Count,Name,Edition,Condition,Language,Foil,Tags,Last Modified,Collector Number,Alter,Proxy,Purchase Price";
    private const string Archidekt = "Quantity,Name,Finish,Condition,Date Added,Language,Purchase Price,Tags,Edition Name,Edition Code,Multiverse Id,Scryfall ID,Collector Number";
    private const string Tcgplayer = "Quantity,Name,Simple Name,Set,Card Number,Set Code,Printing,Condition,Language,Rarity,Product ID,SKU";

    private static string[] Split(string line) => line.Split(',');

    private static CollectionImportCells Cells(string header, string row, string? source = null)
    {
        var cells = CollectionImportFormat.For(Split(header), source).Read(Split(row), out var error);
        Assert.Null(error);
        return cells!;
    }

    private static string Error(string header, string row) =>
        CollectionImportFormat.For(Split(header), null).Read(Split(row), out var error) is null ? error! : "read";

    [Theory]
    [InlineData(ManaBoxBinder, "manabox")]
    [InlineData("Binder Name,Binder Type," + ManaBoxBinder, "manabox")]
    [InlineData("Name,Set code,Foil,Quantity", "manabox")]
    [InlineData(Moxfield, "moxfield")]
    [InlineData("Count,Name,Edition", "moxfield")]
    [InlineData(Archidekt, "archidekt")]
    [InlineData("Quantity,Name,Finish", "archidekt")]
    [InlineData(Tcgplayer, "tcgplayer")]
    [InlineData("Quantity,Name,Set Code,Printing,Language", "tcgplayer")]
    [InlineData("quantity,name,card number", "tcgplayer")]
    public void Each_export_is_told_from_its_header(string header, string source)
    {
        Assert.Equal(source, CollectionImportFormat.For(Split(header), null).Source);
    }

    [Fact]
    public void A_header_from_no_known_export_is_refused_by_name()
    {
        var error = Assert.Throws<InvalidRequestException>(() => CollectionImportFormat.For(["Qty", "Card"], null));

        Assert.Equal("The file's columns do not match this app's CSV or a ManaBox, Moxfield, Archidekt or TCGplayer export.", error.Message);
    }

    // The full CSV export's header, as CollectionExportService writes it.
    private const string FullCsv = "scryfallId,oracleId,unpinned,name,setCode,collectorNumber,quantity,finish,language,board,condition,purchasePriceCents,currency,priceUsdAtAddCents,priceUsdFoilAtAddCents,notes,tags,purchasePrice,priceUsdAtAdd,priceUsdFoilAtAdd,addedAt,priceUsdEtchedAtAdd,priceUsdEtchedAtAddCents";

    private static string FullRow(string scryfallId, string finish, string language = "en", string condition = "NM") =>
        $"{scryfallId},o-1,False,Sol Ring,cmr,472,3,{finish},{language},main,{condition},,,,,,,,,,2026-01-01T00:00:00.0000000Z,,";

    [Theory]
    [InlineData(FullCsv)]
    [InlineData("oracleId,unpinned,quantity,name,finish")]
    public void The_full_csv_is_told_by_its_oracle_id_and_unpinned_columns_before_archidekts_finish(string header)
    {
        Assert.Equal("csv", CollectionImportFormat.For(Split(header), null).Source);
    }

    [Theory]
    [InlineData("oracleId,quantity,name,finish", "archidekt")]
    [InlineData("unpinned,quantity,name,finish", "archidekt")]
    public void One_of_the_full_csvs_own_columns_alone_does_not_make_a_full_csv(string header, string source)
    {
        Assert.Equal(source, CollectionImportFormat.For(Split(header), null).Source);
    }

    [Theory]
    [InlineData("nonfoil")]
    [InlineData("foil")]
    [InlineData("etched")]
    public void Full_csv_cells_read_its_own_columns_finish_language_and_grade(string finish)
    {
        var cells = Cells(FullCsv, FullRow("0e000000-0000-4000-8000-000000000091", finish, "zht", "DMG"));

        Assert.Equal(new CollectionImportCells("Sol Ring", "cmr", null, "472", "0e000000-0000-4000-8000-000000000091", finish, 3, "zht", "DMG"), cells);
    }

    // A full CSV row with the owner's own columns: board, currency, notes, tags and purchasePrice.
    private static string OwnedRow(string board = "main", string currency = "", string notes = "", string tags = "", string price = "") =>
        $"0e000000-0000-4000-8000-000000000091,o-1,False,Sol Ring,cmr,472,3,foil,en,{board},NM,,{currency},,,{notes},{tags},{price},,,2026-01-01T00:00:00.0000000Z,,";

    [Fact]
    public void Full_csv_cells_read_the_board_purchase_price_currency_tags_and_note_without_the_exports_formula_guard()
    {
        var cells = Cells(FullCsv, OwnedRow("side", "EUR", "'=SUM(1)", "'+1 deck; burn ;BURN;", "21474836.47"));

        Assert.Equal(("side", 21474836.47m, "EUR", "=SUM(1)"), (cells.Board, cells.PurchasePrice, cells.Currency, cells.Notes));
        Assert.Equal(["+1 deck", "burn"], cells.Tags!);
    }

    [Theory]
    [InlineData("'plain")]
    [InlineData("'")]
    [InlineData("' x")]
    public void A_leading_quote_the_export_did_not_add_stays_in_the_note(string notes)
    {
        Assert.Equal(notes, Cells(FullCsv, OwnedRow(notes: notes)).Notes);
    }

    // The edit path keeps a note as typed, so the full CSV reader does not trim its edges (#359).
    [Theory]
    [InlineData(" plain lead")]
    [InlineData("trail ")]
    [InlineData(" '=x")]
    public void A_notes_leading_and_trailing_spaces_are_read_as_written(string notes)
    {
        Assert.Equal(notes, Cells(FullCsv, OwnedRow(notes: notes)).Notes);
    }

    [Fact]
    public void A_note_of_only_spaces_is_read_as_no_note()
    {
        Assert.Null(Cells(FullCsv, OwnedRow(notes: "   ")).Notes);
    }

    [Fact]
    public void A_row_that_ends_before_the_notes_column_has_no_note()
    {
        var fields = Split(OwnedRow(notes: "x"))[..15];

        var cells = CollectionImportFormat.For(Split(FullCsv), null).Read(fields, out var error);

        Assert.Null(error);
        Assert.Null(cells!.Notes);
    }

    [Theory]
    [InlineData("'-a", "-a")]
    [InlineData("'@a", "@a")]
    [InlineData("' =a", " =a")]
    public void The_exports_formula_guard_comes_off_before_each_formula_character(string notes, string expected)
    {
        Assert.Equal(expected, Cells(FullCsv, OwnedRow(notes: notes)).Notes);
    }

    // The guard is reversible only if text that already starts with ' is guarded too: otherwise the
    // import cannot tell a real '-dash note from a guarded -dash one.
    [Theory]
    [InlineData("'-dash", "\"''-dash\"")]
    [InlineData("''x", "\"'''x\"")]
    [InlineData("'plain", "\"''plain\"")]
    [InlineData("=SUM(1)", "\"'=SUM(1)\"")]
    [InlineData("'=x", "\"''=x\"")]
    [InlineData(" 'x", "\"' 'x\"")]
    [InlineData("plain", "\"plain\"")]
    public void The_export_guards_a_leading_quote_as_well_as_a_formula(string text, string cell)
    {
        Assert.Equal(cell, CsvCell.Format(text));
    }

    [Theory]
    [InlineData("'-dash")]
    [InlineData("''x")]
    [InlineData("'plain")]
    [InlineData("=SUM(1)")]
    [InlineData("'=x")]
    [InlineData("'")]
    public void A_note_and_a_tag_come_back_from_the_export_exactly_as_written(string text)
    {
        var cell = CsvCell.Format(text);
        var fields = CsvFile.Read(new StringReader(OwnedRow(notes: cell, tags: cell)), 1, default).Single().Fields;

        var cells = CollectionImportFormat.For(Split(FullCsv), null).Read(fields, out var error);

        Assert.Null(error);
        Assert.Equal((text, text), (cells!.Notes, cells.Tags!.Single()));
    }

    [Fact]
    public void Empty_owner_cells_leave_every_owner_field_unset()
    {
        var cells = Cells(FullCsv, OwnedRow(board: "", tags: ";"));

        Assert.Equal(("main", null, null, null, null), (cells.Board, cells.PurchasePrice, cells.Currency, cells.Tags, cells.Notes));
    }

    [Theory]
    [InlineData("sideboard", "", "", "The board is not main, side or maybe.")]
    [InlineData("main", "-1", "", "The purchase price is not an amount from 0 to 21,474,836.47.")]
    [InlineData("main", "21474836.48", "", "The purchase price is not an amount from 0 to 21,474,836.47.")]
    [InlineData("main", "1.5e2", "", "The purchase price is not an amount from 0 to 21,474,836.47.")]
    [InlineData("main", "", "EU", "The currency is not a three-letter code.")]
    [InlineData("main", "", "EURO", "The currency is not a three-letter code.")]
    public void A_full_csv_board_price_or_currency_out_of_bounds_is_a_bad_row(string board, string price, string currency, string expected)
    {
        Assert.Equal(expected, Error(FullCsv, OwnedRow(board, currency, price: price)));
    }

    // A row with two bad cells reports the first one in column order, so the reason a user reads
    // does not depend on which later cell happens to be wrong too.
    [Theory]
    [InlineData("sideboard", "-1", "", 0, 0, "The board is not main, side or maybe.")]
    [InlineData("main", "-1", "EU", 0, 0, "The purchase price is not an amount from 0 to 21,474,836.47.")]
    [InlineData("main", "", "EU", 65, 0, "The currency is not a three-letter code.")]
    [InlineData("main", "", "", 65, 4001, "A card can have at most 20 tags of up to 64 characters.")]
    public void A_full_csv_row_with_two_bad_cells_reports_the_first(string board, string price, string currency, int tagLength, int noteLength, string expected)
    {
        Assert.Equal(expected, Error(FullCsv, OwnedRow(board, currency, new string('n', noteLength), new string('t', tagLength), price)));
    }

    [Fact]
    public void Twenty_tags_of_sixty_four_characters_and_a_four_thousand_character_note_are_read_and_one_more_is_a_bad_row()
    {
        var tags = Enumerable.Range(0, 20).Select(i => i.ToString("D2") + new string('t', 62)).ToArray();
        Assert.Equal(20, Cells(FullCsv, OwnedRow(tags: string.Join(";", tags), notes: new string('n', 4000))).Tags!.Length);

        const string tagError = "A card can have at most 20 tags of up to 64 characters.";
        Assert.Equal("The line has 21 tags, and a card takes at most 20. Remove 1 and import again.",
            Error(FullCsv, OwnedRow(tags: string.Join(";", tags.Append("extra")))));
        Assert.Equal(tagError, Error(FullCsv, OwnedRow(tags: new string('t', 65))));
        Assert.Equal("The note is longer than 4,000 characters.", Error(FullCsv, OwnedRow(notes: new string('n', 4001))));
    }

    [Fact]
    public void A_location_of_sixty_four_characters_is_read_and_one_more_is_a_bad_row()
    {
        var header = FullCsv + ",location";
        Assert.Equal(new string('l', 64), Cells(header, OwnedRow() + "," + new string('l', 64)).Location);
        Assert.Equal("The location is longer than 64 characters.", Error(header, OwnedRow() + "," + new string('l', 65)));
    }

    [Fact]
    public void A_row_with_an_earlier_bad_cell_and_a_long_location_reports_the_earlier_one()
    {
        var header = FullCsv + ",location";
        Assert.Equal("The currency is not a three-letter code.", Error(header, OwnedRow(currency: "EU") + "," + new string('l', 65)));
    }

    [Fact]
    public void A_location_cell_loses_the_exports_formula_guard_and_a_blank_one_names_no_location()
    {
        var header = FullCsv + ",location";
        Assert.Equal("-Shelf", Cells(header, OwnedRow() + ",'-Shelf").Location);
        Assert.Null(Cells(header, OwnedRow() + ",   ").Location);
    }

    [Fact]
    public void An_export_from_before_locations_has_no_location_column_and_still_reads()
    {
        Assert.Null(Cells(FullCsv, OwnedRow()).Location);
    }

    [Fact]
    public void Another_sources_tags_and_purchase_price_columns_are_not_read_as_the_full_csvs()
    {
        var cells = Cells(Moxfield, "1,0,Sol Ring,cmr,NM,English,,burn,,472,,,1.50");

        Assert.Equal(("main", null, null, null), (cells.Board, cells.PurchasePrice, cells.Tags, cells.Notes));
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("Foil")]
    [InlineData("")]
    public void A_full_csv_finish_that_is_not_the_apps_own_spelling_is_a_bad_row(string finish)
    {
        Assert.Equal("The finish is not normal, foil or etched.", Error(FullCsv, FullRow("", finish)));
    }

    [Fact]
    public void A_full_csv_with_only_a_scryfall_id_column_and_no_name_is_read()
    {
        Assert.Equal("csv", CollectionImportFormat.For(Split("scryfallId,oracleId,unpinned,quantity,finish"), null).Source);
    }

    [Theory]
    [InlineData("Name,Set code,Foil", "This file has no Quantity column.")]
    [InlineData("Tradelist Count,Name", "This file has no Count column.")]
    [InlineData("Quantity,Finish,Edition Code", "This file has no Name column.")]
    public void A_missing_quantity_or_name_column_is_named(string header, string message)
    {
        Assert.Equal(message, Assert.Throws<InvalidRequestException>(() => CollectionImportFormat.For(Split(header), null)).Message);
    }

    [Fact]
    public void A_named_source_wins_over_detection()
    {
        Assert.Equal("tcgplayer", CollectionImportFormat.For(Split("Quantity,Name,Finish"), "tcgplayer").Source);
    }

    [Fact]
    public void ManaBox_cells_map_finish_european_condition_and_language_code()
    {
        var cells = Cells(ManaBoxBinder, "Lightning Bolt,CLB,Commander Legends,187,etched,common,4,,ae5f9fb1-5a55-4db3-98a1-2628e3598c18,,false,false,light_played,zh_TW,");

        Assert.Equal(new CollectionImportCells("Lightning Bolt", "CLB", "Commander Legends", "187", "ae5f9fb1-5a55-4db3-98a1-2628e3598c18", "etched", 4, "zht", "MP"), cells);
    }

    // Each condition theory below lists every spelling the cited source (MtgCsvHelper's
    // appsettings.json) gives for that export, and the grade each one lands on.
    [Theory]
    [InlineData("mint", "NM")]
    [InlineData("near_mint", "NM")]
    [InlineData("excellent", "LP")]
    [InlineData("good", "MP")]
    [InlineData("light_played", "MP")]
    [InlineData("played", "HP")]
    [InlineData("poor", "DMG")]
    [InlineData("Near Mint", null)]
    public void ManaBox_grades_on_the_european_scale(string condition, string? expected)
    {
        Assert.Equal(expected, Cells(ManaBoxBinder, $"Bolt,CLB,,1,normal,,1,,,,,,{condition},en,").Condition);
    }

    [Fact]
    public void Moxfield_cells_read_count_edition_words_and_a_blank_foil()
    {
        var cells = Cells(Moxfield, "3,1,Abandon the Post,mid,Lightly Played,German,,,,127,False,False,0.25");

        Assert.Equal(new CollectionImportCells("Abandon the Post", "mid", null, "127", null, "nonfoil", 3, "de", "LP"), cells);
    }

    [Theory]
    [InlineData("Mint", "NM")]
    [InlineData("Near Mint", "NM")]
    [InlineData("Good (Lightly Played)", "LP")]
    [InlineData("good (lightly played)", "LP")]
    [InlineData("Played", "MP")]
    [InlineData("Heavily Played", "HP")]
    [InlineData("Damaged", "DMG")]
    [InlineData("Lightly Played", "LP")]
    [InlineData("Excellent", null)]
    public void Moxfield_conditions_are_its_own_words(string condition, string? expected)
    {
        Assert.Equal(expected, Cells(Moxfield, $"1,0,Bolt,clb,{condition},English,foil,,,187,,,").Condition);
    }

    [Theory]
    [InlineData("NM", "NM")]
    [InlineData("LP", "LP")]
    [InlineData("MP", "MP")]
    [InlineData("HP", "HP")]
    [InlineData("D", "DMG")]
    [InlineData("DMG", "DMG")]
    public void Archidekt_conditions_are_letters(string condition, string expected)
    {
        Assert.Equal(expected, Cells(Archidekt, $"1,Sol Ring,Normal,{condition},,EN,,,,cmr,,,472").Condition);
    }

    [Theory]
    [InlineData("Mint", "NM")]
    [InlineData("Near Mint", "NM")]
    [InlineData("Lightly Played", "LP")]
    [InlineData("Moderately Played", "MP")]
    [InlineData("Heavily Played", "HP")]
    [InlineData("Damaged", "DMG")]
    public void Tcgplayer_conditions_are_words(string condition, string expected)
    {
        Assert.Equal(expected, Cells(Tcgplayer, $"1,Sol Ring,Sol Ring,Commander Legends,472,,Normal,{condition},English,Uncommon,1,2").Condition);
    }

    [Fact]
    public void Archidekt_cells_read_finish_edition_code_and_short_language_codes()
    {
        var cells = Cells(Archidekt, "1,Sol Ring,Foil,LP,2026-01-04,JP,4.10,,Commander Legends,cmr,,,472");

        Assert.Equal(new CollectionImportCells("Sol Ring", "cmr", "Commander Legends", "472", null, "foil", 1, "ja", "LP"), cells);
    }

    [Theory]
    [InlineData("KR", "ko")]
    [InlineData("CS", "zhs")]
    [InlineData("CT", "zht")]
    [InlineData("", "en")]
    public void Archidekt_language_codes_become_scryfall_codes(string language, string expected)
    {
        Assert.Equal(expected, Cells(Archidekt, $"1,Sol Ring,Normal,NM,,{language},,,,cmr,,,472").Language);
    }

    // Every spelling an export uses for a language: Moxfield and TCGplayer write words, ManaBox
    // and Archidekt codes. Each must land on the code Scryfall uses for that language.
    [Theory]
    [InlineData("en", "en")]
    [InlineData("English", "en")]
    [InlineData("ja", "ja")]
    [InlineData("JP", "ja")]
    [InlineData("Japanese", "ja")]
    [InlineData("de", "de")]
    [InlineData("German", "de")]
    [InlineData("fr", "fr")]
    [InlineData("French", "fr")]
    [InlineData("it", "it")]
    [InlineData("Italian", "it")]
    [InlineData("es", "es")]
    [InlineData("Spanish", "es")]
    [InlineData("pt", "pt")]
    [InlineData("Portuguese", "pt")]
    [InlineData("Portuguese (Brazil)", "pt")]
    [InlineData("ko", "ko")]
    [InlineData("Korean", "ko")]
    [InlineData("ru", "ru")]
    [InlineData("Russian", "ru")]
    [InlineData("zhs", "zhs")]
    [InlineData("zh_CN", "zhs")]
    [InlineData("Simplified Chinese", "zhs")]
    [InlineData("Chinese Simplified", "zhs")]
    [InlineData("Chinese", "zhs")]
    [InlineData("zht", "zht")]
    [InlineData("zh_TW", "zht")]
    [InlineData("Traditional Chinese", "zht")]
    [InlineData("Chinese Traditional", "zht")]
    [InlineData("he", "he")]
    [InlineData("Hebrew", "he")]
    [InlineData("la", "la")]
    [InlineData("Latin", "la")]
    [InlineData("grc", "grc")]
    [InlineData("Ancient Greek", "grc")]
    [InlineData("ar", "ar")]
    [InlineData("Arabic", "ar")]
    [InlineData("sa", "sa")]
    [InlineData("Sanskrit", "sa")]
    [InlineData("ph", "ph")]
    [InlineData("Phyrexian", "ph")]
    public void Each_language_spelling_becomes_its_scryfall_code(string language, string expected)
    {
        Assert.Equal(expected, Cells(Moxfield, $"1,0,Bolt,clb,Near Mint,{language},,,,187,,,").Language);
    }

    [Theory]
    [InlineData("M", "NM")]
    [InlineData("NM", "NM")]
    [InlineData("LP", "LP")]
    [InlineData("MP", "MP")]
    [InlineData("HP", "HP")]
    [InlineData("DM", "DMG")]
    [InlineData("DMG", "DMG")]
    public void Archidekt_and_tcgplayer_condition_letters_are_read(string condition, string expected)
    {
        Assert.Equal(expected, Cells(Archidekt, $"1,Sol Ring,Normal,{condition},,en,,,,cmr,,,472").Condition);
    }

    [Theory]
    [InlineData("Quantity,Name,ManaBox ID", "manabox")]
    [InlineData("Quantity,Name,Edition Code", "archidekt")]
    [InlineData("Quantity,Name,Simple Name", "tcgplayer")]
    [InlineData("Quantity,Name,Printing", "tcgplayer")]
    public void One_column_of_its_own_is_enough_to_tell_an_export(string header, string source)
    {
        Assert.Equal(source, CollectionImportFormat.For(Split(header), null).Source);
    }

    [Theory]
    [InlineData("Quantity,Scryfall ID,Finish")]
    [InlineData("Quantity,Simple Name,Printing")]
    public void A_scryfall_id_or_a_simple_name_stands_in_for_the_name_column(string header)
    {
        Assert.Equal(Split(header).Length, CollectionImportFormat.For(Split(header), null).Width);
    }

    [Fact]
    public void Only_tcgplayer_names_drop_to_the_simple_name_and_only_its_set_codes_are_translated()
    {
        const string header = "Count,Name,Simple Name,Edition,Foil";

        var moxfield = Cells(header, "1,Lightning Bolt (Borderless),Lightning Bolt,LIST,");

        Assert.Equal(("Lightning Bolt (Borderless)", "LIST"), (moxfield.Name, moxfield.SetCode));
    }

    [Fact]
    public void A_tcgplayer_row_without_a_set_code_is_still_read()
    {
        var cells = Cells(Tcgplayer, "1,Sol Ring,Sol Ring,Commander Legends,472,,Normal,Near Mint,English,Uncommon,1,2");

        Assert.Equal(("Sol Ring", null, "Commander Legends"), (cells.Name, cells.SetCode, cells.SetName));
    }

    [Fact]
    public void Tcgplayer_reads_the_simple_name_card_number_and_printing_and_maps_the_list()
    {
        var cells = Cells(Tcgplayer, "2,Abzan Charm (Retro Frame),Abzan Charm,The List Reprints,C16-177,LIST,Foil,Moderately Played,Chinese,Uncommon,203116,4267948");

        Assert.Equal(new CollectionImportCells("Abzan Charm", "plst", "The List Reprints", "C16-177", null, "foil", 2, "zhs", "MP"), cells);
    }

    [Fact]
    public void Tcgplayer_falls_back_to_name_when_simple_name_is_blank()
    {
        Assert.Equal("Sol Ring", Cells(Tcgplayer, "1,Sol Ring,,Set,1,CMR,Normal,Near Mint,English,Rare,1,1").Name);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("10000")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("")]
    public void A_quantity_outside_1_to_9999_is_a_bad_row(string quantity)
    {
        Assert.Equal("The quantity must be a whole number from 1 to 9,999.", Error(Archidekt, $"{quantity},Sol Ring,Normal,NM,,EN,,,,cmr,,,472"));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("9999")]
    public void The_quantity_bounds_are_inclusive(string quantity)
    {
        Assert.Equal(int.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture), Cells(Archidekt, $"{quantity},Sol Ring,Normal,NM,,EN,,,,cmr,,,472").Quantity);
    }

    [Fact]
    public void An_unknown_finish_or_language_is_a_bad_row()
    {
        Assert.Equal("The finish is not normal, foil or etched.", Error(Archidekt, "1,Sol Ring,Galaxy,NM,,EN,,,,cmr,,,472"));
        // Esperanto is not one of Scryfall's 20 languages (Klingon, which this row used to carry, is).
        Assert.Equal("The language is not one this app knows.", Error(Archidekt, "1,Sol Ring,Normal,NM,,Esperanto,,,,cmr,,,472"));
    }

    [Fact]
    public void A_row_with_no_name_and_no_scryfall_id_is_a_bad_row()
    {
        Assert.Equal("The row has no card name.", Error(Archidekt, "1,,Normal,NM,,EN,,,,cmr,,,472"));
    }

    [Fact]
    public void A_row_with_only_a_scryfall_id_is_read()
    {
        var cells = Cells(Archidekt, "1,,Normal,NM,,EN,,,,,,89153e75-2333-42e8-bc28-1b3d1e4726dd,");

        Assert.Equal(("", "89153e75-2333-42e8-bc28-1b3d1e4726dd"), (cells.Name, cells.ScryfallId));
    }

    [Fact]
    public void Cells_are_trimmed_and_blank_cells_are_absent()
    {
        var cells = Cells(Moxfield, " 2 ,, Sol Ring ,  ,  ,  ,  ,,,  ,,,");

        Assert.Equal(new CollectionImportCells("Sol Ring", null, null, null, null, "nonfoil", 2, "en", null), cells);
    }
}

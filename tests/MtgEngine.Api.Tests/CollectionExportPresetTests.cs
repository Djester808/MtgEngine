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
/// Collection export presets for other apps (#117): each one is read back by the CSV import (#116)
/// to the same printing, finish, quantity, language and condition.
/// </summary>
public sealed class CollectionExportPresetTests : IAsyncLifetime, IDisposable
{
    private const string Owner = "owner";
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

    private const string Tutor = "77be13ed-5ef5-4452-a16f-ccd3599d8555";

    // One row per case a preset has to carry: two finishes of one row with their own conditions, a
    // printing in The List (TCGplayer's LIST), etched, every non-English language spelling the
    // layouts differ on, and an unpinned row that only the name can find.
    private static (CollectionDetailDto Collection, Dictionary<Guid, CollectionCard> Metadata) Sample()
    {
        var cards = new List<CollectionCardDto>();
        var metadata = new Dictionary<Guid, CollectionCard>();
        void Add(string? scryfallId, string name, string setCode, string number, string language, string? condition, int quantity = 0, int foil = 0, int etched = 0, string? foilCondition = null)
        {
            var row = new CollectionCard { ScryfallId = scryfallId, OracleId = "o-" + name, Quantity = quantity, QuantityFoil = foil, QuantityEtched = etched, Language = language, Condition = condition };
            if (foilCondition is not null)
                CollectionFinishData.Write(row, "foil", new CollectionFinishMetadata(foilCondition, null, null, [], null));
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
        Add(ImportCatalog.Bolt, "Lightning Bolt", "clb", "187", "en", "NM", quantity: 2, foil: 1, foilCondition: "LP");
        Add(Tutor, "Demonic Tutor", "plst", "DDC-49", "en", "MP", etched: 1);
        Add(ImportCatalog.Id(82), "Counterspell", "lea", "54", "ja", "HP", quantity: 3);
        Add(ImportCatalog.Id(91), "Sol Ring", "cmr", "472", "zhs", "DMG", foil: 4);
        Add("dba1cf83-e13d-401e-b76f-b12a51b307f9", "Viscera Seer", "sld", "VS", "zht", null, quantity: 1);
        Add(ImportCatalog.Id(121), "Abuelo's Awakening", "lci", "1", "ko", "NM", quantity: 1);
        Add(null, "Abandon the Post", "mid", "127", "de", "LP", quantity: 5);
        return (new CollectionDetailDto { Cards = [.. cards] }, metadata);
    }

    private async Task<CollectionImportPreviewDto> RoundTripAsync(string preset)
    {
        var (collection, metadata) = Sample();
        var file = CollectionExportService.Format(collection, metadata, preset);
        Assert.Equal($"collection-{preset}.csv", file.FileName);
        Assert.Equal("text/csv; charset=utf-8", file.ContentType);
        var bytes = Encoding.UTF8.GetBytes(file.Content);
        // No source named: the import has to recognise the preset from its header alone.
        return await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);
    }

    private static string[] Expected(string etchedAs) =>
    [
        $"{ImportCatalog.Id(61)} nonfoil x5 de LP",
        $"{ImportCatalog.Id(121)} nonfoil x1 ko NM",
        $"{ImportCatalog.Id(82)} nonfoil x3 ja HP",
        $"{Tutor} {etchedAs} x1 en MP",
        $"{ImportCatalog.Bolt} nonfoil x2 en NM",
        $"{ImportCatalog.Bolt} foil x1 en LP",
        $"{ImportCatalog.Id(91)} foil x4 zhs DMG",
        "dba1cf83-e13d-401e-b76f-b12a51b307f9 nonfoil x1 zht ",
    ];

    private static string[] Actual(CollectionImportPreviewDto preview) =>
        [.. preview.Rows.Select(r => $"{r.Match?.ScryfallId ?? r.Status} {r.Finish} x{r.Quantity} {r.Language} {r.Condition}")];

    [Theory]
    [InlineData(CollectionExportPresets.ManaBox)]
    [InlineData(CollectionExportPresets.Moxfield)]
    [InlineData(CollectionExportPresets.Archidekt)]
    public async Task Preset_imports_back_to_the_same_printing_finish_quantity_language_and_condition(string preset)
    {
        var preview = await RoundTripAsync(preset);
        Assert.Equal(preset, preview.Source);
        Assert.Equal(8, preview.Matched);
        Assert.Equal(Expected("etched"), Actual(preview));
    }

    [Fact]
    public async Task Tcgplayer_preset_imports_back_with_etched_as_foil_because_its_printing_has_no_etched()
    {
        var preview = await RoundTripAsync(CollectionExportPresets.Tcgplayer);
        Assert.Equal(CollectionExportPresets.Tcgplayer, preview.Source);
        Assert.Equal(8, preview.Matched);
        Assert.Equal(Expected("foil"), Actual(preview));
    }

    [Fact]
    public async Task Full_csv_export_imports_back_as_its_own_source_with_every_printing_finish_quantity_language_and_condition()
    {
        var (collection, metadata) = Sample();
        var bytes = Encoding.UTF8.GetBytes(CollectionExportService.Format(collection, metadata, "csv").Content);

        var preview = await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal("csv", preview.Source);
        Assert.Equal((8, 0), (preview.Matched, preview.Invalid));
        Assert.Equal(Expected("etched"), Actual(preview));
        // The unpinned row has no set or number in the full CSV, so only its name can find it.
        Assert.Equal(("Abandon the Post", null, null), (preview.Rows[0].Name, preview.Rows[0].SetCode, preview.Rows[0].CollectorNumber));
    }

    [Fact]
    public async Task Full_csv_export_commits_back_to_the_same_rows_with_board_purchase_price_currency_tags_and_one_note()
    {
        var (collection, metadata) = Sample();
        var rows = metadata.Values.ToDictionary(r => r.ScryfallId ?? ImportCatalog.Id(61));
        // Two finish lines carry Bolt's one note; it has to come back once, multi-line and quoted,
        // with the spreadsheet guard the export puts in front of "-" and "=" taken off again.
        var bolt = rows[ImportCatalog.Bolt];
        bolt.Board = "side";
        bolt.Notes = "-from a trade\nsecond line, \"quoted\"";
        CollectionFinishData.Write(bolt, "nonfoil", new CollectionFinishMetadata("NM", 1.25m, "USD", ["+1 deck", "burn"], null));
        CollectionFinishData.Write(bolt, "foil", new CollectionFinishMetadata("LP", 3.5m, "EUR", [], null));
        var tutor = rows[Tutor];
        tutor.Board = "maybe";
        tutor.Notes = "=SUM(1)";
        CollectionFinishData.Write(tutor, "etched", new CollectionFinishMetadata("MP", 10m, "GBP", ["staple"], null));
        var bytes = Encoding.UTF8.GetBytes(CollectionExportService.Format(collection, metadata, "csv").Content);

        var preview = await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);
        // What the import sheet sends for the rows it kept: every preview row, as the file read it.
        var request = new CollectionImportRequest([.. preview.Rows.Select(r => new CollectionImportLine(
            r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity, r.Condition, r.Board, r.PurchasePrice, r.Currency, r.Tags, r.Notes))]);
        var result = await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, request, default), Owner, default);

        Assert.Equal((7, 0, 0), (result.Created, result.Updated, result.Unchanged));
        Assert.Equal(Owned(rows.Values), Owned(await _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == _collection).ToListAsync()));
        // Committing the same file again changes nothing, the note included.
        var again = await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, request, default), Owner, default);
        Assert.Equal((0, 0, 7), (again.Created, again.Updated, again.Unchanged));
        Assert.Equal(bolt.Notes, (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.ScryfallId == ImportCatalog.Bolt)).Notes);
    }

    [Fact]
    public async Task Full_csv_export_commits_back_each_rows_storage_location_by_name_and_a_second_commit_changes_nothing()
    {
        var (collection, metadata) = Sample();
        var rows = metadata.Values.ToDictionary(r => r.ScryfallId ?? ImportCatalog.Id(61));
        // "bin, 3" already exists in another case: the import has to reuse it, not add a twin.
        var existing = new StorageLocation { UserId = Owner, Name = "bin, 3" };
        _db.StorageLocations.Add(existing);
        await _db.SaveChangesAsync();
        var shelf = new StorageLocation { UserId = Owner, Name = "-Shelf \"A\"" };
        var names = new Dictionary<Guid, string> { [shelf.Id] = shelf.Name, [Guid.NewGuid()] = "Bin, 3" };
        rows[ImportCatalog.Bolt].StorageLocationId = shelf.Id;
        rows[Tutor].StorageLocationId = names.Keys.Last();
        var csv = CollectionExportService.Format(collection, metadata, "csv", names).Content;
        var bytes = Encoding.UTF8.GetBytes(csv);

        var preview = await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);
        var request = new CollectionImportRequest([.. preview.Rows.Select(r => new CollectionImportLine(
            r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity, r.Condition, r.Board, r.PurchasePrice, r.Currency, r.Tags, r.Notes, r.Location))]);
        await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, request, default), Owner, default);

        var saved = await _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == _collection).ToListAsync();
        var shelfId = (await _db.StorageLocations.AsNoTracking().SingleAsync(l => l.Name == shelf.Name)).Id;
        Assert.Equal(shelfId, saved.Single(c => c.ScryfallId == ImportCatalog.Bolt).StorageLocationId);
        Assert.Equal(existing.Id, saved.Single(c => c.ScryfallId == Tutor).StorageLocationId);
        Assert.Equal(2, saved.Count(c => c.StorageLocationId is not null));
        Assert.Equal(["-Shelf \"A\"", "bin, 3"], [.. _db.StorageLocations.AsNoTracking().Select(l => l.Name).OrderBy(n => n)]);

        var again = await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, request, default), Owner, default);
        Assert.Equal((0, 0), (again.Created, again.Updated));
        Assert.Equal(2, await _db.StorageLocations.CountAsync());
    }

    [Fact]
    public async Task A_line_with_no_location_keeps_the_location_the_row_already_has()
    {
        var shelf = new StorageLocation { UserId = Owner, Name = "Shelf" };
        _db.StorageLocations.Add(shelf);
        await _db.SaveChangesAsync();
        CollectionImportLine Line(string? location) => new(ImportCatalog.Bolt, "en", "nonfoil", 1, Location: location);
        async Task Commit(string? location) => await _importer.ApplyAsync(
            await _importer.PlanAsync(_collection, Owner, new CollectionImportRequest([Line(location)]), default), Owner, default);

        await Commit("shelf");
        await Commit(null);

        Assert.Equal(shelf.Id, (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == _collection)).StorageLocationId);
    }

    [Fact]
    public async Task The_first_line_of_a_card_names_its_location_and_later_finish_lines_do_not_replace_it()
    {
        await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner, new CollectionImportRequest([
            new(ImportCatalog.Bolt, "en", "nonfoil", 1, Location: "First"),
            new(ImportCatalog.Bolt, "en", "foil", 1, Location: "Second")]), default), Owner, default);

        var row = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == _collection);
        Assert.Equal("First", (await _db.StorageLocations.SingleAsync(l => l.Id == row.StorageLocationId)).Name);
    }

    [Fact]
    public async Task Another_users_location_with_the_same_name_is_not_used_and_the_owner_gets_one_of_their_own()
    {
        var theirs = new StorageLocation { UserId = "someone-else", Name = "Shelf" };
        _db.StorageLocations.Add(theirs);
        await _db.SaveChangesAsync();

        await _importer.ApplyAsync(await _importer.PlanAsync(_collection, Owner,
            new CollectionImportRequest([new(ImportCatalog.Bolt, "en", "nonfoil", 1, Location: "Shelf")]), default), Owner, default);

        var row = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == _collection);
        Assert.NotEqual(theirs.Id, row.StorageLocationId);
        Assert.Equal(Owner, (await _db.StorageLocations.SingleAsync(l => l.Id == row.StorageLocationId)).UserId);
    }

    // What the owner recorded on a row, finish by finish. The unpinned row comes back pinned to the
    // printing its name and set found, so it is keyed by that printing.
    private static string[] Owned(IEnumerable<CollectionCard> rows) =>
    [
        .. rows.Select(r => $"{r.ScryfallId ?? ImportCatalog.Id(61)} {r.Language} {r.Board} {r.Quantity}/{r.QuantityFoil}/{r.QuantityEtched} note=[{r.Notes}] "
            + string.Join(" ", CollectionFinishData.Finishes.Where(f => CollectionFinishData.Quantity(r, f) > 0).Select(f =>
            {
                var m = CollectionFinishData.Read(r, f);
                return $"{f}:{m.Condition}:{m.PurchasePrice}:{m.Currency}:[{string.Join(";", m.Tags ?? [])}]";
            }))).Order(StringComparer.Ordinal),
    ];

    [Theory]
    [InlineData(CollectionExportPresets.ManaBox,
        "Name,Set code,Collector number,Foil,Quantity,Scryfall ID,Condition,Language",
        "\"Demonic Tutor\",\"plst\",\"DDC-49\",\"etched\",\"1\",\"" + Tutor + "\",\"good\",\"en\"",
        "\"Sol Ring\",\"cmr\",\"472\",\"foil\",\"4\",\"0e000000-0000-4000-8000-000000000091\",\"poor\",\"zh_CN\"",
        "\"Counterspell\",\"lea\",\"54\",\"normal\",\"3\",\"0e000000-0000-4000-8000-000000000082\",\"played\",\"ja\"")]
    [InlineData(CollectionExportPresets.Moxfield,
        "Count,Name,Edition,Condition,Language,Foil,Collector Number",
        "\"2\",\"Lightning Bolt\",\"clb\",\"Near Mint\",\"English\",\"\",\"187\"",
        "\"1\",\"Viscera Seer\",\"sld\",\"\",\"Traditional Chinese\",\"\",\"VS\"")]
    [InlineData(CollectionExportPresets.Archidekt,
        "Quantity,Name,Finish,Condition,Language,Edition Code,Collector Number,Scryfall ID",
        "\"3\",\"Counterspell\",\"Normal\",\"HP\",\"JP\",\"lea\",\"54\",\"0e000000-0000-4000-8000-000000000082\"",
        "\"1\",\"Abuelo's Awakening\",\"Normal\",\"NM\",\"KR\",\"lci\",\"1\",\"0e000000-0000-4000-8000-000000000121\"")]
    [InlineData(CollectionExportPresets.Tcgplayer,
        "Quantity,Name,Set Code,Card Number,Printing,Condition,Language",
        "\"1\",\"Demonic Tutor\",\"LIST\",\"DDC-49\",\"Foil\",\"Moderately Played\",\"English\"",
        "\"5\",\"Abandon the Post\",\"\",\"\",\"Normal\",\"Lightly Played\",\"German\"")]
    public void Preset_writes_the_apps_own_header_and_spellings(string preset, string header, params string[] rows)
    {
        var (collection, metadata) = Sample();
        var lines = CollectionExportService.Format(collection, metadata, preset).Content.Split("\r\n");
        Assert.Equal(header, lines[0]);
        foreach (var row in rows)
            Assert.Contains(row, lines);
        Assert.Equal("", lines[^1]);
        Assert.Equal(10, lines.Length);
    }

    // Scryfall's 20 language codes (scryfall.com/docs/api/languages, read 2026-12-14). The first eleven
    // have each app's spelling from a source; the other nine do not.
    private static readonly string[] s_sourcedLanguages = ["en", "es", "fr", "de", "it", "pt", "ja", "ko", "ru", "zhs", "zht"];
    private static readonly string[] s_undocumentedLanguages = ["he", "la", "grc", "ar", "sa", "ph", "qya", "dw", "tlh"];

    [Theory]
    [InlineData(CollectionExportPresets.ManaBox)]
    [InlineData(CollectionExportPresets.Moxfield)]
    [InlineData(CollectionExportPresets.Archidekt)]
    [InlineData(CollectionExportPresets.Tcgplayer)]
    public async Task Preset_imports_every_sourced_language_back_as_itself(string preset) =>
        await AssertLanguagesRoundTripAsync(preset, s_sourcedLanguages);

    // Whether the other apps accept these nine spellings is undocumented (#329 warns the user). This only
    // proves the export writes them in a spelling our own import reads back, never as another language.
    [Theory]
    [InlineData(CollectionExportPresets.ManaBox)]
    [InlineData(CollectionExportPresets.Moxfield)]
    [InlineData(CollectionExportPresets.Archidekt)]
    [InlineData(CollectionExportPresets.Tcgplayer)]
    public async Task Preset_writes_undocumented_languages_so_our_own_import_reads_them_back_as_themselves(string preset) =>
        await AssertLanguagesRoundTripAsync(preset, s_undocumentedLanguages);

    // For the nine undocumented languages the word layouts write Scryfall's own name for the language,
    // copied from scryfall.com/docs/api/languages (read 2026-12-14). This is our choice, not a spelling
    // Moxfield or TCGplayer documents; it keeps the file readable instead of carrying a bare code.
    [Theory]
    [InlineData("he", "Hebrew")]
    [InlineData("la", "Latin")]
    [InlineData("grc", "Ancient Greek")]
    [InlineData("ar", "Arabic")]
    [InlineData("sa", "Sanskrit")]
    [InlineData("ph", "Phyrexian")]
    [InlineData("qya", "Quenya")]
    [InlineData("dw", "Dwarvish")]
    [InlineData("tlh", "Klingon")]
    public void Word_layouts_write_an_undocumented_language_as_scryfalls_name_for_it(string code, string scryfallName)
    {
        Assert.Equal(scryfallName, LanguageCell(CollectionExportPresets.Moxfield, code));
        Assert.Equal(scryfallName, LanguageCell(CollectionExportPresets.Tcgplayer, code));
    }

    private async Task AssertLanguagesRoundTripAsync(string preset, string[] languages)
    {
        var metadata = new Dictionary<Guid, CollectionCard>();
        var cards = new List<CollectionCardDto>();
        foreach (var language in languages)
        {
            var row = new CollectionCard { ScryfallId = ImportCatalog.Id(91), OracleId = "o", Quantity = 1, Language = language };
            metadata[row.Id] = row;
            cards.Add(new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = "o", Quantity = 1, CardDetails = new CardDto { Name = "Sol Ring", SetCode = "cmr", CollectorNumber = "472" } });
        }
        var content = CollectionExportService.Format(new CollectionDetailDto { Cards = [.. cards] }, metadata, preset).Content;
        var bytes = Encoding.UTF8.GetBytes(content);
        var preview = await _importer.PreviewAsync(_collection, Owner, new MemoryStream(bytes), bytes.Length, null, default);
        Assert.Equal(languages.Length, preview.Matched);
        // Rows of one card are ordered by row id, so compare the languages as a set.
        Assert.Equal(languages.Order(), preview.Rows.Select(r => r.Language).Order());
    }

    // Spellings are each app's own, not the code under test's: Moxfield and TCGplayer use the language word,
    // Archidekt the two-letter code with JP/KR/CS/CT, ManaBox the Scryfall code with zh_CN/zh_TW. All eleven
    // rows are copied from the Language maps of MtgCsvHelper's per-site configuration (raw.githubusercontent.com/
    // StepKie/MtgCsvHelper/develop/MtgCsvHelper/appsettings.json: MOXFIELD, MANABOX, ARCHIDEKT, TCGPLAYER).
    // Its configuration stops at these eleven, so the other nine languages have no sourced spelling and this
    // test asserts none of them; they are covered by the round-trip test and the word-layout test.
    [Theory]
    [InlineData("en", "English", "EN", "en")]
    [InlineData("es", "Spanish", "ES", "es")]
    [InlineData("fr", "French", "FR", "fr")]
    [InlineData("de", "German", "DE", "de")]
    [InlineData("it", "Italian", "IT", "it")]
    [InlineData("pt", "Portuguese", "PT", "pt")]
    [InlineData("ja", "Japanese", "JP", "ja")]
    [InlineData("ko", "Korean", "KR", "ko")]
    [InlineData("ru", "Russian", "RU", "ru")]
    [InlineData("zhs", "Chinese", "CS", "zh_CN")]
    [InlineData("zht", "Traditional Chinese", "CT", "zh_TW")]
    public void Every_language_is_written_in_each_apps_own_spelling(string code, string word, string archidekt, string manaBox)
    {
        Assert.Equal(manaBox, LanguageCell(CollectionExportPresets.ManaBox, code));
        Assert.Equal(word, LanguageCell(CollectionExportPresets.Moxfield, code));
        Assert.Equal(archidekt, LanguageCell(CollectionExportPresets.Archidekt, code));
        Assert.Equal(word, LanguageCell(CollectionExportPresets.Tcgplayer, code));
    }

    private static string LanguageCell(string preset, string language)
    {
        var row = new CollectionCard { ScryfallId = ImportCatalog.Id(91), OracleId = "o", Quantity = 1, Language = language };
        var card = new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = "o", Quantity = 1, CardDetails = new CardDto { Name = "Sol Ring", SetCode = "cmr", CollectorNumber = "472" } };
        var lines = CollectionExportService.Format(new CollectionDetailDto { Cards = [card] }, new Dictionary<Guid, CollectionCard> { [row.Id] = row }, preset).Content.Split("\r\n");
        var column = Array.IndexOf(lines[0].Split(','), "Language");
        return lines[1].Split(',')[column].Trim('"');
    }

    // The order is part of the file the user opens: by card name, an unnamed row by its oracle id, and the
    // rows of one card by row id.
    [Fact]
    public void Rows_are_written_by_name_with_an_unnamed_row_by_oracle_id_and_one_cards_rows_by_row_id()
    {
        var metadata = new Dictionary<Guid, CollectionCard>();
        CollectionCardDto Add(string? name, string oracleId, string language)
        {
            var row = new CollectionCard { ScryfallId = null, OracleId = oracleId, Quantity = 1, Language = language };
            metadata[row.Id] = row;
            return new CollectionCardDto { Id = row.Id, OracleId = oracleId, Quantity = 1, CardDetails = name is null ? null : new CardDto { Name = name } };
        }
        var twinA = Add("Banana", "o-banana", "en");
        var twinB = Add("Banana", "o-banana", "fr");
        var cards = new[] { Add(null, "Cherry", "de"), twinB, Add("apple", "o-apple", "es"), twinA };
        var lines = CollectionExportService.Format(new CollectionDetailDto { Cards = [.. cards] }, metadata, CollectionExportPresets.Moxfield).Content.Split("\r\n");
        var twins = new[] { twinA, twinB }.OrderBy(c => c.Id).Select(c => metadata[c.Id].Language == "en" ? "English" : "French").ToArray();
        Assert.Equal(
            ["\"1\",\"apple\",\"\",\"\",\"Spanish\",\"\",\"\"", $"\"1\",\"Banana\",\"\",\"\",\"{twins[0]}\",\"\",\"\"", $"\"1\",\"Banana\",\"\",\"\",\"{twins[1]}\",\"\",\"\"", "\"1\",\"Cherry\",\"\",\"\",\"German\",\"\",\"\""],
            lines[1..5]);
    }

    [Fact]
    public void Unpinned_row_leaves_set_number_and_scryfall_id_blank_so_no_default_printing_is_claimed()
    {
        var (collection, metadata) = Sample();
        var lines = CollectionExportService.Format(collection, metadata, CollectionExportPresets.Archidekt).Content.Split("\r\n");
        Assert.Contains("\"5\",\"Abandon the Post\",\"Normal\",\"LP\",\"DE\",\"\",\"\",\"\"", lines);
    }

    [Fact]
    public async Task Export_endpoint_service_accepts_each_preset_and_still_refuses_an_unknown_format()
    {
        var service = new CollectionExportService(new CollectionService(_db, new Lookup(), new CardHistoryService(_db)), _db);
        foreach (var preset in CollectionExportPresets.Names)
            Assert.Equal($"collection-{preset}.csv", (await service.ExportAsync(_collection, Owner, preset, default)).FileName);
        Assert.Equal("collection-tcgplayer-mass-entry.txt", (await service.ExportAsync(_collection, Owner, CollectionExportPresets.MassEntry, default)).FileName);
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => service.ExportAsync(_collection, Owner, "deckbox", default));
        Assert.Equal("Choose CSV, plain text, ManaBox, Moxfield, Archidekt, TCGplayer or TCGplayer Mass Entry.", refused.Message);
    }

    private sealed class Lookup : StubScryfallService;
}

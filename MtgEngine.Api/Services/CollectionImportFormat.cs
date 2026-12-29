using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// One file row read through a source's column layout, before any card is looked up. Board,
/// purchase price, currency, tags and notes are read from this app's own full CSV only.
/// </summary>
public sealed record CollectionImportCells(
    string Name, string? SetCode, string? SetName, string? CollectorNumber, string? ScryfallId,
    string Finish, int Quantity, string Language, string? Condition,
    string Board = "main", decimal? PurchasePrice = null, string? Currency = null, string[]? Tags = null, string? Notes = null, string? Location = null);

/// <summary>
/// The CSV collection exports this app reads, and how each one's columns map to a card row. Only
/// the file the user exported is read; no source's service is ever called.
/// </summary>
/// <remarks>
/// Header layouts, with the samples they were checked against (the PR for #116 cites them):
/// <list type="bullet">
/// <item>ManaBox: <c>Name,Set code,Set name,Collector number,Foil,Rarity,Quantity,ManaBox ID,Scryfall ID,Purchase price,
/// Misprint,Altered,Condition,Language,Purchase price currency</c>, with <c>Binder Name,Binder Type</c> in front for a
/// whole-collection export and, since 2026, <c>Signed</c>, <c>Proxy</c> and <c>Added</c>. Foil is
/// <c>normal|foil|etched</c>; condition is <c>mint|near_mint|excellent|good|light_played|played|poor</c>;
/// language is a code, with <c>zh_CN</c>/<c>zh_TW</c> for Chinese.</item>
/// <item>Moxfield: <c>Count,Tradelist Count,Name,Edition,Condition,Language,Foil,Tags,Last Modified,Collector Number,
/// Alter,Proxy,Purchase Price</c>. Edition is the set code; Foil is empty, <c>foil</c> or <c>etched</c>; condition
/// and language are words (<c>Near Mint</c>, <c>German</c>).</item>
/// <item>Archidekt: the user picks the columns, from <c>Quantity,Name,Finish,Condition,Date Added,Language,Purchase Price,
/// Tags,Edition Name,Edition Code,Multiverse Id,Scryfall ID,Collector Number</c>. Finish is
/// <c>Normal|Foil|Etched</c>, condition <c>NM|LP|MP|HP|D</c>, language a code with <c>JP</c>, <c>KR</c>,
/// <c>CS</c>, <c>CT</c>.</item>
/// <item>TCGplayer (app collection export): <c>Quantity,Name,Simple Name,Set,Card Number,Set Code,Printing,Condition,
/// Language,Rarity,Product ID,SKU</c>, columns configurable. Printing is <c>Normal|Foil</c>; the name can carry a
/// variant tag (<c>(Borderless)</c>) that Simple Name drops; The List's set code is <c>LIST</c>.</item>
/// </list>
/// Columns are found by header name, never position, and case is ignored, because every source
/// has added or reordered columns over time.
/// </remarks>
public sealed class CollectionImportFormat
{
    /// <summary>This app's own full CSV export (<see cref="CollectionExportService"/>, format <c>csv</c>).</summary>
    public const string FullCsv = "csv";
    public const string ManaBox = "manabox";
    public const string Moxfield = "moxfield";
    public const string Archidekt = "archidekt";
    public const string Tcgplayer = "tcgplayer";

    public static readonly string[] Sources = [FullCsv, ManaBox, Moxfield, Archidekt, Tcgplayer];

    // Header detection, in order: the first source whose test passes reads the file. The full CSV
    // comes first because its lower-case "finish" column also passes Archidekt's test, header names
    // being compared without case (#338). Only the full CSV has "oracleId" and "unpinned".
    private static readonly (string Source, Func<Func<string, bool>, bool> Matches)[] s_detection =
    [
        (FullCsv, has => has("oracleId") && has("unpinned")),
        (ManaBox, has => has("ManaBox ID") || (has("Set code") && has("Foil"))),
        (Moxfield, has => has("Count") || has("Tradelist Count")),
        (Archidekt, has => has("Edition Code") || has("Finish")),
        (Tcgplayer, has => has("Simple Name") || has("Card Number") || has("Printing")),
    ];

    private static readonly Dictionary<string, string> s_languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "en",
        ["english"] = "en",
        ["ja"] = "ja",
        ["jp"] = "ja",
        ["japanese"] = "ja",
        ["de"] = "de",
        ["german"] = "de",
        ["fr"] = "fr",
        ["french"] = "fr",
        ["it"] = "it",
        ["italian"] = "it",
        ["es"] = "es",
        ["spanish"] = "es",
        ["pt"] = "pt",
        ["portuguese"] = "pt",
        ["portuguese (brazil)"] = "pt",
        ["ko"] = "ko",
        ["kr"] = "ko",
        ["korean"] = "ko",
        ["ru"] = "ru",
        ["russian"] = "ru",
        ["zhs"] = "zhs",
        ["zh_cn"] = "zhs",
        ["cs"] = "zhs",
        ["simplified chinese"] = "zhs",
        ["chinese simplified"] = "zhs",
        // TCGplayer writes Simplified Chinese as plain "Chinese".
        ["chinese"] = "zhs",
        ["zht"] = "zht",
        ["zh_tw"] = "zht",
        ["ct"] = "zht",
        ["traditional chinese"] = "zht",
        ["chinese traditional"] = "zht",
        ["he"] = "he",
        ["hebrew"] = "he",
        ["la"] = "la",
        ["latin"] = "la",
        ["grc"] = "grc",
        ["ancient greek"] = "grc",
        ["ar"] = "ar",
        ["arabic"] = "ar",
        ["sa"] = "sa",
        ["sanskrit"] = "sa",
        ["ph"] = "ph",
        ["phyrexian"] = "ph",
        // Scryfall's three fictional languages (scryfall.com/docs/api/languages), so an export of them round-trips.
        ["qya"] = "qya",
        ["quenya"] = "qya",
        ["dw"] = "dw",
        ["dwarvish"] = "dw",
        ["tlh"] = "tlh",
        ["klingon"] = "tlh",
    };

    /// <summary>Scryfall's language codes, the only values a card row stores (#121), in the table's order.</summary>
    internal static IEnumerable<string> LanguageCodes => s_languages.Values.Distinct(StringComparer.Ordinal);

    /// <summary>The code a language code or alias stands for, ignoring case and outer spaces; null when it is not on the list.</summary>
    internal static string? CanonicalLanguage(string value) => s_languages.GetValueOrDefault(value.Trim());

    // ManaBox grades on the European scale (mint, near mint, excellent, good, light played,
    // played, poor); one step of it is not one step of the US scale the app keeps.
    private static readonly Dictionary<string, string> s_manaBoxConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mint"] = "NM",
        ["near_mint"] = "NM",
        ["excellent"] = "LP",
        ["good"] = "MP",
        ["light_played"] = "MP",
        ["played"] = "HP",
        ["poor"] = "DMG",
    };

    private static readonly Dictionary<string, string> s_conditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["m"] = "NM",
        ["mint"] = "NM",
        ["nm"] = "NM",
        ["near mint"] = "NM",
        ["lp"] = "LP",
        ["lightly played"] = "LP",
        // Moxfield's own word for LP (MtgCsvHelper's MOXFIELD map). Its "Played" is MP below.
        ["good (lightly played)"] = "LP",
        ["mp"] = "MP",
        ["moderately played"] = "MP",
        ["played"] = "MP",
        ["hp"] = "HP",
        ["heavily played"] = "HP",
        ["d"] = "DMG",
        ["dm"] = "DMG",
        ["dmg"] = "DMG",
        ["damaged"] = "DMG",
    };

    // TCGplayer's own set codes that differ from Scryfall's.
    private static readonly Dictionary<string, string> s_tcgplayerSets = new(StringComparer.OrdinalIgnoreCase) { ["LIST"] = "plst" };

    private readonly Dictionary<string, int> _columns;

    private CollectionImportFormat(string source, Dictionary<string, int> columns)
    {
        Source = source;
        _columns = columns;
    }

    public string Source { get; }

    /// <summary>
    /// The format of a file with this header row: <paramref name="source"/> when the caller named
    /// one, otherwise the source whose own column names appear in it.
    /// </summary>
    /// <exception cref="InvalidRequestException">No known layout, or a required column is missing.</exception>
    public static CollectionImportFormat For(string[] header, string? source, bool deck = false)
    {
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Length; i++)
            columns.TryAdd(header[i].Trim(), i);
        bool Has(string name) => columns.ContainsKey(name);

        // Deck CSV shares the full export's camel-case printing columns, without "unpinned".
        if (deck && (Has("setCode") || Has("scryfallId") || Has("collectorNumber") || Has("oracleId")
            || (Has("board") && !Has("Count") && !Has("Edition Code") && !Has("Foil") && !Has("Printing"))))
            source = FullCsv;
        source ??= s_detection.FirstOrDefault(rule => rule.Matches(Has)) is { Source: { } found } ? found
            : throw new InvalidRequestException("The file's columns do not match this app's CSV or a ManaBox, Moxfield, Archidekt or TCGplayer export.");

        var quantity = source == Moxfield ? "Count" : "Quantity";
        if (!Has(quantity))
            throw new InvalidRequestException($"This file has no {quantity} column.");
        if (!Has("Name") && !Has(ScryfallIdColumn(source)) && !Has("Simple Name"))
            throw new InvalidRequestException("This file has no Name column.");
        return new CollectionImportFormat(source, columns) { Width = header.Length };
    }

    /// <summary>How many fields a row of this file has: one per header column.</summary>
    public int Width { get; private init; }

    /// <summary>False when the file has no finish column at all, so no row of it states a finish.</summary>
    public bool HasFinishColumn => _columns.ContainsKey(FinishColumn);

    private string FinishColumn => Source switch
    {
        FullCsv => "finish",
        Archidekt => "Finish",
        Tcgplayer => "Printing",
        _ => "Foil",
    };

    /// <summary>The row's card name, or "" — what a bad row is listed under in the preview.</summary>
    public string Name(string[] fields) =>
        (Source == Tcgplayer ? Cell(fields, "Simple Name") ?? Cell(fields, "Name") : Cell(fields, "Name")) ?? "";

    private string? Cell(string[] fields, string name)
    {
        var value = _columns.TryGetValue(name, out var i) && i < fields.Length ? fields[i].Trim() : null;
        return string.IsNullOrEmpty(value) ? null : value;
    }

    // A cell as written, edge spaces kept; blank when it holds only whitespace.
    private string? RawCell(string[] fields, string name) =>
        _columns.TryGetValue(name, out var i) && i < fields.Length && !string.IsNullOrWhiteSpace(fields[i]) ? fields[i] : null;

    internal const string QuantityError = "The quantity must be a whole number from 1 to 9,999.";
    internal const string FinishError = "The finish is not normal, foil or etched.";

    /// <summary>
    /// Reads one row's cells. Returns the reason in <paramref name="error"/> when the row cannot be
    /// used: no name, a quantity that is not 1 to 9,999, a finish or language this app does not know.
    /// </summary>
    public CollectionImportCells? Read(string[] fields, out string? error, bool deck = false)
    {
        string? Cell(string name) => this.Cell(fields, name);

        error = null;
        var name = Name(fields);
        var scryfallId = Cell(ScryfallIdColumn(Source));
        if (name.Length == 0 && scryfallId is null)
        {
            error = "The row has no card name.";
            return null;
        }
        if (!int.TryParse(Cell(Source == Moxfield ? "Count" : "Quantity"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var quantity) || quantity is < 1 or > 9999)
        {
            error = QuantityError;
            return null;
        }
        // The full CSV spells the app's own finishes, one row per finish, and the export always writes
        // one, so a blank cell there is refused. A file without the column states none (the default).
        var finishCell = Cell(FinishColumn);
        var finish = Source != FullCsv || !HasFinishColumn ? Finish(finishCell)
            : finishCell is "nonfoil" or "foil" or "etched" ? finishCell : null;
        if (finish is null)
        {
            error = FinishError;
            return null;
        }
        var languageCell = Cell("Language");
        string? language = "en";
        if (languageCell is not null && !s_languages.TryGetValue(languageCell, out language))
        {
            error = "The language is not one this app knows.";
            return null;
        }
        var conditionCell = Cell("Condition");
        var condition = conditionCell is null ? null
            : (Source == ManaBox ? s_manaBoxConditions : s_conditions).GetValueOrDefault(conditionCell);
        var setCode = Source switch
        {
            FullCsv => Cell("setCode"),
            Moxfield => Cell("Edition"),
            Archidekt => Cell("Edition Code"),
            _ => Cell("Set code"),
        };
        if (Source == Tcgplayer && setCode is not null)
            setCode = s_tcgplayerSets.GetValueOrDefault(setCode, setCode);
        var setName = Source switch
        {
            Archidekt => Cell("Edition Name"),
            Tcgplayer => Cell("Set"),
            Moxfield or FullCsv => null,
            _ => Cell("Set name"),
        };
        var collector = Source switch
        {
            FullCsv => Cell("collectorNumber"),
            Tcgplayer => Cell("Card Number"),
            _ => Cell("Collector number"),
        };
        var cells = new CollectionImportCells(name, setCode, setName, collector, scryfallId, finish, quantity, language!, condition);
        if (deck)
            return cells with { Name = Source == FullCsv ? Unquote(name)! : name, Board = Cell("board") ?? "main" };
        return Source == FullCsv ? Owned(cells, Cell, RawCell(fields, "notes"), out error) : cells;
    }

    // The full CSV's own columns for what the owner recorded: board, purchase price and currency,
    // tags (joined with ";") and the card's note. An empty cell leaves the field unset.
    private static CollectionImportCells? Owned(CollectionImportCells cells, Func<string, string?> cell, string? rawNotes, out string? error)
    {
        error = null;
        var board = cell("board") ?? "main";
        if (board is not ("main" or "side" or "maybe"))
            error = "The board is not main, side or maybe.";
        decimal? price = null;
        if (cell("purchasePrice") is { } priceCell)
        {
            if (decimal.TryParse(priceCell, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                && parsed <= MaxPurchasePrice)
                price = parsed;
            else
                error ??= "The purchase price is not an amount from 0 to 21,474,836.47.";
        }
        var currency = cell("currency");
        if (currency is { Length: not 3 })
            error ??= "The currency is not a three-letter code.";
        var tags = Unquote(cell("tags"))?.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // The export of a list past 20 lands here, so the reason says what to take out (#1057).
        if (tags is { Length: > 20 })
            error ??= $"The line has {tags.Length} tags, and a card takes at most 20. Remove {tags.Length - 20} and import again.";
        if (tags?.Any(t => t.Length > 64) == true)
            error ??= "A card can have at most 20 tags of up to 64 characters.";
        var notes = Unquote(rawNotes);
        if (notes is { Length: > CardRowLimits.Notes })
            error ??= "The note is longer than 4,000 characters.";
        var location = Unquote(cell("location"));
        if (location is { Length: > StorageLocation.NameMaxLength })
            error ??= $"The location is longer than {StorageLocation.NameMaxLength} characters.";
        return error is null ? cells with { Board = board, PurchasePrice = price, Currency = currency, Tags = tags is { Length: > 0 } ? tags : null, Notes = notes, Location = location } : null;
    }

    private const decimal MaxPurchasePrice = 21474836.47m;

    // The export puts a ' in front of text that starts with =, +, -, @ or ' (CsvCell); reading our
    // own file back takes exactly that one ' off again.
    private static string? Unquote(string? value) =>
        value is ['\'', .. var rest] && rest.TrimStart() is ['=' or '+' or '-' or '@' or '\'', ..] ? rest : value;

    private static string ScryfallIdColumn(string source) => source == FullCsv ? "scryfallId" : "Scryfall ID";

    private static string? Finish(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "normal" => "nonfoil",
        "foil" => "foil",
        "etched" => "etched",
        _ => null,
    };
}

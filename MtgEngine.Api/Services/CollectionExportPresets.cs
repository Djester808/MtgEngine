using System.Globalization;
using System.Text;

namespace MtgEngine.Api.Services;

/// <summary>One finish of one collection row, as a preset writes it.</summary>
public sealed record CollectionExportLine(
    string Name, string? SetCode, string? CollectorNumber, string? ScryfallId, int Quantity, string Finish, string Language, string? Condition);

/// <summary>
/// Export presets in the CSV layouts of other collection apps (#117), so a collection can leave
/// for ManaBox, Moxfield, Archidekt or TCGplayer. Each layout is the one
/// <see cref="CollectionImportFormat"/> reads, so every preset round-trips through the import (#116).
/// Only a file is written; no other app's service is called.
/// </summary>
/// <remarks>
/// Column names and value spellings, with their sources:
/// <list type="bullet">
/// <item>ManaBox — column names from ManaBox's own guide, https://manabox.app/guides/collection/import-export/
/// (<c>Name</c>, <c>Set code</c>, <c>Collector number</c>, <c>Foil</c>, <c>Quantity</c>, <c>Scryfall ID</c>,
/// <c>Condition</c>, <c>Language</c>). The guide does not list values; the spellings are ManaBox's own export's,
/// as the #116 importer documents them.</item>
/// <item>Moxfield, Archidekt, TCGplayer — moxfield.com/help and help.tcgplayer.com refuse automated
/// fetches (403), and Archidekt's post (https://archidekt.com/news/5891613) lets the user map columns
/// without naming value spellings. Their headers and value maps are from MtgCsvHelper's per-site
/// configuration, https://raw.githubusercontent.com/StepKie/MtgCsvHelper/develop/MtgCsvHelper/appsettings.json,
/// which reads and writes real exports of each.</item>
/// </list>
/// Language spellings are sourced for eleven languages only (en, es, fr, de, it, pt, ja, ko, ru, zhs,
/// zht). The other nine Scryfall languages (he, la, grc, ar, sa, ph, qya, dw, tlh) are written in the
/// spelling this app's import reads; whether ManaBox, Moxfield, Archidekt or TCGplayer accepts them
/// is undocumented.
/// TCGplayer's card name goes in <c>Name</c>. TCGplayer's own export also has <c>Simple Name</c>,
/// which MtgCsvHelper reads; which of the two TCGplayer's import requires is unverified, because
/// help.tcgplayer.com refuses automated fetches (403).
/// What a layout cannot carry is left out rather than guessed: TCGplayer's Printing has no etched
/// value, so an etched copy is written as Foil; Moxfield's export has no Scryfall ID column, so it
/// carries the printing by set code and collector number. Board, purchase price, tags and notes stay
/// in the full CSV export, which is the one that keeps everything.
/// </remarks>
public static class CollectionExportPresets
{
    public const string ManaBox = CollectionImportFormat.ManaBox;
    public const string Moxfield = CollectionImportFormat.Moxfield;
    public const string Archidekt = CollectionImportFormat.Archidekt;
    public const string Tcgplayer = CollectionImportFormat.Tcgplayer;

    public static readonly string[] Names = [ManaBox, Moxfield, Archidekt, Tcgplayer];

    private sealed record Layout(string[] Header, Func<CollectionExportLine, object?[]> Cells);

    // Scryfall's language codes, as the app stores them, to the word the word-based layouts use.
    // The first eleven, and the Archidekt and ManaBox maps below, are MtgCsvHelper's per-site maps.
    // UNDOCUMENTED: no source gives any of the four apps' spelling for the last nine (he, la, grc, ar,
    // sa, ph, qya, dw, tlh); MtgCsvHelper stops at eleven and the apps publish no value lists. Their
    // words are Scryfall's own names (scryfall.com/docs/api/languages), Archidekt gets the code in
    // capitals and ManaBox the code as it is: the spellings our own import reads, so they round-trip
    // here, but whether the other app accepts them is unknown. They are kept as honest codes rather
    // than written as English, because a wrong language that imports cleanly is worse than a rejected one.
    private static readonly Dictionary<string, string> s_languageWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English",
        ["es"] = "Spanish",
        ["fr"] = "French",
        ["de"] = "German",
        ["it"] = "Italian",
        ["pt"] = "Portuguese",
        ["ja"] = "Japanese",
        ["ko"] = "Korean",
        ["ru"] = "Russian",
        ["zhs"] = "Chinese",
        ["zht"] = "Traditional Chinese",
        ["he"] = "Hebrew",
        ["la"] = "Latin",
        ["grc"] = "Ancient Greek",
        ["ar"] = "Arabic",
        ["sa"] = "Sanskrit",
        ["ph"] = "Phyrexian",
        ["qya"] = "Quenya",
        ["dw"] = "Dwarvish",
        ["tlh"] = "Klingon",
    };

    private static readonly Dictionary<string, string> s_archidektLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ja"] = "JP",
        ["ko"] = "KR",
        ["zhs"] = "CS",
        ["zht"] = "CT",
    };

    private static readonly Dictionary<string, string> s_manaBoxLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zhs"] = "zh_CN",
        ["zht"] = "zh_TW",
    };

    // The app's US grades to each layout's spelling. ManaBox grades on the European scale.
    private static readonly Dictionary<string, string> s_manaBoxConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NM"] = "near_mint",
        ["LP"] = "excellent",
        ["MP"] = "good",
        ["HP"] = "played",
        ["DMG"] = "poor",
    };

    private static readonly Dictionary<string, string> s_moxfieldConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NM"] = "Near Mint",
        ["LP"] = "Good (Lightly Played)",
        ["MP"] = "Played",
        ["HP"] = "Heavily Played",
        ["DMG"] = "Damaged",
    };

    private static readonly Dictionary<string, string> s_archidektConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NM"] = "NM",
        ["LP"] = "LP",
        ["MP"] = "MP",
        ["HP"] = "HP",
        ["DMG"] = "D",
    };

    private static readonly Dictionary<string, string> s_tcgplayerConditions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NM"] = "Near Mint",
        ["LP"] = "Lightly Played",
        ["MP"] = "Moderately Played",
        ["HP"] = "Heavily Played",
        ["DMG"] = "Damaged",
    };

    // Scryfall set codes TCGplayer spells its own way: the reverse of the importer's map.
    private static readonly Dictionary<string, string> s_tcgplayerSets = new(StringComparer.OrdinalIgnoreCase) { ["plst"] = "LIST" };

    private static readonly Dictionary<string, Layout> s_layouts = new()
    {
        [ManaBox] = new(
            ["Name", "Set code", "Collector number", "Foil", "Quantity", "Scryfall ID", "Condition", "Language"],
            l => [l.Name, l.SetCode, l.CollectorNumber, l.Finish == "nonfoil" ? "normal" : l.Finish, l.Quantity, l.ScryfallId,
                Map(s_manaBoxConditions, l.Condition), s_manaBoxLanguages.GetValueOrDefault(l.Language, l.Language)]),
        [Moxfield] = new(
            ["Count", "Name", "Edition", "Condition", "Language", "Foil", "Collector Number"],
            l => [l.Quantity, l.Name, l.SetCode, Map(s_moxfieldConditions, l.Condition), Word(l.Language),
                l.Finish == "nonfoil" ? null : l.Finish, l.CollectorNumber]),
        [Archidekt] = new(
            ["Quantity", "Name", "Finish", "Condition", "Language", "Edition Code", "Collector Number", "Scryfall ID"],
            l => [l.Quantity, l.Name, l.Finish == "nonfoil" ? "Normal" : Capital(l.Finish), Map(s_archidektConditions, l.Condition),
                s_archidektLanguages.GetValueOrDefault(l.Language, l.Language.ToUpperInvariant()), l.SetCode, l.CollectorNumber, l.ScryfallId]),
        // "Name", not "Simple Name": unverified which one TCGplayer's import needs (see the remarks).
        [Tcgplayer] = new(
            ["Quantity", "Name", "Set Code", "Card Number", "Printing", "Condition", "Language"],
            l => [l.Quantity, l.Name, l.SetCode is { } set ? s_tcgplayerSets.GetValueOrDefault(set, set.ToUpperInvariant()) : null,
                l.CollectorNumber, l.Finish == "nonfoil" ? "Normal" : "Foil", Map(s_tcgplayerConditions, l.Condition), Word(l.Language)]),
    };

    /// <summary>Writes <paramref name="lines"/> as a CSV file in <paramref name="preset"/>'s layout.</summary>
    public static string Write(string preset, IEnumerable<CollectionExportLine> lines)
    {
        var layout = s_layouts[preset];
        var csv = new StringBuilder(string.Join(",", layout.Header)).Append("\r\n");
        foreach (var line in lines)
            csv.Append(string.Join(",", layout.Cells(line).Select(CsvCell.Format))).Append("\r\n");
        return csv.ToString();
    }

    private static string? Map(Dictionary<string, string> map, string? condition) =>
        condition is null ? null : map.GetValueOrDefault(condition);

    private static string Word(string language) => s_languageWords.GetValueOrDefault(language, language);

    private static string Capital(string value) => char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}

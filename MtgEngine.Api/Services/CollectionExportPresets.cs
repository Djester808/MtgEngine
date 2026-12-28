using System.Globalization;
using System.Text;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>One finish of one collection row, as a preset writes it.</summary>
public sealed record CollectionExportLine(
    string Name, string? SetCode, string? CollectorNumber, string? ScryfallId, int Quantity, string Finish, string Language, string? Condition);

/// <summary>One finish of one row, with the board and details only the full CSV keeps (#329).</summary>
public sealed record CollectionExportLimitLine(CollectionExportLine Line, string Board, string? Notes, CollectionFinishMetadata Detail, bool HasLocation = false);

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

    /// <summary>
    /// A preset's column map and, beside it, what the map cannot carry (#329): <paramref name="KeepsEtched"/>
    /// is false when etched has no value of its own, <paramref name="KeepsScryfallId"/> when there is no
    /// Scryfall ID column, and <paramref name="NameNote"/> names an unverified name column.
    /// </summary>
    private sealed record Layout(string App, string[] Header, Func<CollectionExportLine, object?[]> Cells,
        bool KeepsEtched = true, bool KeepsScryfallId = true, string? NameNote = null);

    // The eleven languages with a sourced spelling in every layout (MtgCsvHelper's per-site maps).
    private static readonly HashSet<string> s_sourcedLanguages = new(["en", "es", "fr", "de", "it", "pt", "ja", "ko", "ru", "zhs", "zht"], StringComparer.OrdinalIgnoreCase);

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
        [ManaBox] = new("ManaBox",
            ["Name", "Set code", "Collector number", "Foil", "Quantity", "Scryfall ID", "Condition", "Language"],
            l => [l.Name, l.SetCode, l.CollectorNumber, l.Finish == "nonfoil" ? "normal" : l.Finish, l.Quantity, l.ScryfallId,
                Map(s_manaBoxConditions, l.Condition), s_manaBoxLanguages.GetValueOrDefault(l.Language, l.Language)]),
        [Moxfield] = new("Moxfield",
            ["Count", "Name", "Edition", "Condition", "Language", "Foil", "Collector Number"],
            l => [l.Quantity, l.Name, l.SetCode, Map(s_moxfieldConditions, l.Condition), Word(l.Language),
                l.Finish == "nonfoil" ? null : l.Finish, l.CollectorNumber],
            KeepsScryfallId: false),
        [Archidekt] = new("Archidekt",
            ["Quantity", "Name", "Finish", "Condition", "Language", "Edition Code", "Collector Number", "Scryfall ID"],
            l => [l.Quantity, l.Name, l.Finish == "nonfoil" ? "Normal" : Capital(l.Finish), Map(s_archidektConditions, l.Condition),
                s_archidektLanguages.GetValueOrDefault(l.Language, l.Language.ToUpperInvariant()), l.SetCode, l.CollectorNumber, l.ScryfallId]),
        // "Name", not "Simple Name": unverified which one TCGplayer's import needs (see the remarks).
        [Tcgplayer] = new("TCGplayer",
            ["Quantity", "Name", "Set Code", "Card Number", "Printing", "Condition", "Language"],
            l => [l.Quantity, l.Name, l.SetCode is { } set ? s_tcgplayerSets.GetValueOrDefault(set, set.ToUpperInvariant()) : null,
                l.CollectorNumber, l.Finish == "nonfoil" ? "Normal" : "Foil", Map(s_tcgplayerConditions, l.Condition), Word(l.Language)],
            KeepsEtched: false, KeepsScryfallId: false,
            NameNote: "The card name is written in Name. Whether TCGplayer's import reads it there is unverified."),
    };

    /// <summary>
    /// What <paramref name="preset"/> changes or leaves out of <paramref name="lines"/> (#329), counted in
    /// copies: the warnings the export dialog shows before the file is made, and the limits that hold
    /// for every collection. Every limit here is one the layout above declares or one its remarks cite.
    /// </summary>
    public static CollectionExportPresetLimitsDto Limits(string preset, IReadOnlyCollection<CollectionExportLimitLine> lines)
    {
        var layout = s_layouts[preset];
        var warnings = new List<string>();
        if (!layout.KeepsEtched)
            Warn(warnings, lines, l => l.Line.Finish == "etched", n => $"{n} etched cards will be marked Foil.", "1 etched card will be marked Foil.");
        Warn(warnings, lines, l => !s_sourcedLanguages.Contains(l.Line.Language), n => $"{n} cards are in languages {layout.App} may not accept.",
            $"1 card is in a language {layout.App} may not accept.");
        WarnOwned(warnings, lines);
        Warn(warnings, lines, l => l.Board != "main", n => $"{n} cards not on the main board will lose their board.", "1 card not on the main board will lose its board.");

        List<string> fixedLimits = [AddedLimit];
        if (!layout.KeepsScryfallId)
            fixedLimits.Add(NoScryfallIdLimit);
        if (layout.NameNote is { } nameNote)
            fixedLimits.Add(nameNote);
        return new(preset, warnings, fixedLimits);
    }

    /// <summary>
    /// What the Mass Entry export (#322) changes or leaves out: a line holds a count and a printing only,
    /// so foil and etched copies lose their finish, which the warning counts per finish, and language,
    /// condition and board are never written.
    /// </summary>
    public static CollectionExportPresetLimitsDto MassEntryLimits(IReadOnlyCollection<CollectionExportLimitLine> lines)
    {
        var warnings = new List<string>();
        var lost = LostFinishes(lines);
        Warn(warnings, lines, l => l.Line.Finish != "nonfoil",
            _ => $"{lost} cards will be written without their finish. Imported back here, they count as nonfoil when the printing has it.",
            $"{lost} card will be written without its finish. Imported back here, it counts as nonfoil when the printing has it.");
        WarnOwned(warnings, lines);
        return new(MassEntry, warnings, [AddedLimit, NoScryfallIdLimit, "Language, condition and board are not included."]);
    }

    // "2 foil", "1 etched" or "2 foil and 1 etched": only the finishes the collection holds (#412).
    private static string LostFinishes(IReadOnlyCollection<CollectionExportLimitLine> lines) =>
        string.Join(" and ", new[] { "foil", "etched" }
            .Select(finish => (finish, copies: lines.Where(l => l.Line.Finish == finish).Sum(l => l.Line.Quantity)))
            .Where(f => f.copies > 0)
            .Select(f => f.copies.ToString(CultureInfo.InvariantCulture) + " " + f.finish));

    private const string AddedLimit = "Added dates and prices at the time of adding are not included.";
    private const string NoScryfallIdLimit = "No Scryfall ID: each printing is matched by set code and collector number.";

    // Adds a warning counted in copies of the lines it affects, or nothing when none are.
    private static void Warn(List<string> warnings, IReadOnlyCollection<CollectionExportLimitLine> lines,
        Func<CollectionExportLimitLine, bool> affected, Func<string, string> many, string one)
    {
        var copies = lines.Where(affected).Sum(l => l.Line.Quantity);
        if (copies > 0)
            warnings.Add(copies == 1 ? one : many(copies.ToString(CultureInfo.InvariantCulture)));
    }

    // The warnings every layout shares: copies with no printing, and the owner's notes, tags and prices.
    private static void WarnOwned(List<string> warnings, IReadOnlyCollection<CollectionExportLimitLine> lines)
    {
        Warn(warnings, lines, l => l.Line.ScryfallId is null, n => $"{n} cards have no chosen printing and will be matched by name only.",
            "1 card has no chosen printing and will be matched by name only.");
        Warn(warnings, lines, l => !string.IsNullOrWhiteSpace(l.Notes), n => $"Notes on {n} cards will not be included.", "Notes on 1 card will not be included.");
        Warn(warnings, lines, l => l.Detail.Tags is { Length: > 0 }, n => $"Tags on {n} cards will not be included.", "Tags on 1 card will not be included.");
        Warn(warnings, lines, l => l.Detail.PurchasePrice is not null, n => $"Purchase prices on {n} cards will not be included.", "Purchase price on 1 card will not be included.");
        Warn(warnings, lines, l => l.HasLocation, n => $"Storage locations on {n} cards will not be included.", "Storage location on 1 card will not be included.");
    }

    /// <summary>Writes <paramref name="lines"/> as a CSV file in <paramref name="preset"/>'s layout.</summary>
    public static string Write(string preset, IEnumerable<CollectionExportLine> lines)
    {
        var layout = s_layouts[preset];
        var csv = new StringBuilder(string.Join(",", layout.Header)).Append("\r\n");
        foreach (var line in lines)
            csv.Append(string.Join(",", layout.Cells(line).Select(CsvCell.Format))).Append("\r\n");
        return csv.ToString();
    }

    /// <summary>TCGplayer Mass Entry (#322): a text list of <c>N Name [SET] number</c> lines.</summary>
    public const string MassEntry = "tcgplayer-mass-entry";

    /// <summary>
    /// Writes <paramref name="lines"/> as TCGplayer Mass Entry. A line carries the count and the printing
    /// only. Mass Entry picks the finish in its own menu. Our import assumes the first available
    /// finish in collection order. Language and condition are left out. The finishes and boards of
    /// one printing are summed into one line, so a reader never sees the same printing twice. A row
    /// with no printing is written by name alone, summed by name.
    /// </summary>
    public static string WriteMassEntry(IEnumerable<CollectionExportLine> lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var line in lines)
        {
            var entry = line.Name.ReplaceLineEndings(" ");
            if (line.SetCode is { Length: > 0 } set)
            {
                entry += " [" + set.ToUpperInvariant() + "]";
                if (line.CollectorNumber is { Length: > 0 } number)
                    entry += " " + number;
            }
            if (counts.TryAdd(entry, line.Quantity))
                order.Add(entry);
            else
                counts[entry] += line.Quantity;
        }
        var text = new StringBuilder();
        foreach (var entry in order)
            text.Append(counts[entry].ToString(CultureInfo.InvariantCulture)).Append(' ').Append(entry).Append("\r\n");
        return text.ToString();
    }

    private static string? Map(Dictionary<string, string> map, string? condition) =>
        condition is null ? null : map.GetValueOrDefault(condition);

    /// <summary>The name of a language code (English for <c>en</c>), or the code itself when it has none.</summary>
    internal static string Word(string language) => s_languageWords.GetValueOrDefault(language, language);

    private static string Capital(string value) => char.ToUpper(value[0], CultureInfo.InvariantCulture) + value[1..];
}

using System.Globalization;

namespace MtgEngine.Api.Services;

/// <summary>
/// Reads a text list into import rows (#322): TCGplayer Mass Entry lines (<c>1 Lightning Bolt [SLD] 84</c>),
/// deck text lines (<c>1 Lightning Bolt (M21) 148 *F*</c>), bare <c>N Name</c> lines, and this app's own
/// <c>text</c> export, whose lines add <c> | key=value</c> fields after the card.
/// </summary>
/// <remarks>
/// The card part goes through <see cref="DeckListLine"/>, the grammar the deck import uses. Each line is
/// then laid out as a row of the full CSV and read by <see cref="CollectionImportFormat"/>, so a text
/// line is checked by exactly the rules a CSV row is: quantity, finish, language, board, price, tags, note.
/// </remarks>
public static class CollectionTextList
{
    /// <summary>The import source a text list is read as.</summary>
    public const string Source = "text";

    /// <summary>One line: its cells, or why it cannot be imported.</summary>
    public sealed record Row(int Line, CollectionImportCells? Cells, string? Error, string Name);

    // The full CSV's columns a text line can fill. The export's purchasePriceCents is read into purchasePrice.
    private static readonly string[] s_header =
        ["name", "setCode", "collectorNumber", "quantity", "finish", "language", "board", "condition", "purchasePrice", "currency", "notes", "tags", "scryfallId"];

    private static readonly CollectionImportFormat s_format = CollectionImportFormat.For(s_header, CollectionImportFormat.FullCsv);

    // Fields the text export writes that the import does not need: unpinned follows from an empty scryfallId.
    private static readonly HashSet<string> s_ignored = new(StringComparer.OrdinalIgnoreCase) { "unpinned" };

    /// <summary>
    /// True when the text's first card-bearing line starts with a count, as every text list this app
    /// writes or TCGplayer's Mass Entry takes does. A CSV header never does.
    /// </summary>
    public static bool LooksLikeText(string text)
    {
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty || Skipped(line.ToString()))
                continue;
            var digits = 0;
            while (digits < line.Length && char.IsAsciiDigit(line[digits]))
                digits++;
            if (digits < line.Length && line[digits] is 'x' or 'X')
                digits++;
            return digits > 0 && digits < line.Length && char.IsWhiteSpace(line[digits]);
        }
        return false;
    }

    /// <summary>
    /// Reads at most <paramref name="maxRows"/> + 1 card lines, so the caller can tell a list that is
    /// too long. Blank lines, <c>//</c> and <c>#</c> comments and section headers are skipped.
    /// </summary>
    public static List<Row> Read(string text, int maxRows, CancellationToken ct)
    {
        var rows = new List<Row>();
        var number = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            number++;
            var line = raw.Trim().ToString();
            if (line.Length == 0 || Skipped(line))
                continue;
            ct.ThrowIfCancellationRequested();
            rows.Add(ReadLine(number, line));
            if (rows.Count > maxRows)
                break;
        }
        return rows;
    }

    private static bool Skipped(string line) =>
        line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#') || DeckListParser.IsSectionHeader(line);

    private static Row ReadLine(int number, string line)
    {
        var parts = line.Split(" | ");
        if (DeckListLine.Parse(parts[0].Trim()) is not { } card)
            return new Row(number, null, "The line names no card.", parts[0]);

        var fields = Enumerable.Repeat("", s_header.Length).ToArray();
        void Set(string column, string? value) => fields[Array.IndexOf(s_header, column)] = value ?? "";
        Set("name", card.Name);
        Set("setCode", card.SetCode);
        Set("collectorNumber", card.CollectorNumber);
        Set("quantity", (card.Quantity ?? 1).ToString(CultureInfo.InvariantCulture));
        Set("finish", card.Finish);

        string? key = null;
        foreach (var part in parts.Skip(1))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var candidate = equals > 0 ? part[..equals].Trim() : null;
            if (candidate is not null && (s_ignored.Contains(candidate) || candidate == "purchasePriceCents" || Column(candidate) >= 0))
            {
                key = candidate;
                var value = part[(equals + 1)..];
                if (key == "purchasePriceCents")
                    Set("purchasePrice", Cents(value));
                else if (!s_ignored.Contains(key))
                    fields[Column(key)] = value;
            }
            // A note or tag that holds " | " was split with it: the piece joins the field before it.
            else if (key is "notes" or "tags")
                fields[Column(key)] += " | " + part;
            else
                return new Row(number, null, "The line has a field this app does not read.", card.Name);
        }

        var cells = s_format.Read(fields, out var error);
        return new Row(number, cells, error, card.Name);
    }

    private static int Column(string key) => Array.FindIndex(s_header, c => c.Equals(key, StringComparison.OrdinalIgnoreCase) && c != "name" && c != "quantity" && c != "setCode" && c != "collectorNumber" && c != "purchasePrice");

    // Whole cents become the decimal amount the full CSV holds; anything else is passed on for the CSV rules to refuse.
    private static string Cents(string value) =>
        long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var cents)
            ? (cents / 100m).ToString(CultureInfo.InvariantCulture)
            : value;
}

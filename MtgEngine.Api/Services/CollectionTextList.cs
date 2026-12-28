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

    /// <summary>
    /// One line: its cells, or why it cannot be imported. <paramref name="FinishGiven"/> is false when the
    /// line has no finish marker or field. Preview can then choose a finish the printing supports.
    /// </summary>
    public sealed record Row(int Line, CollectionImportCells? Cells, string? Error, string Name, bool FinishGiven = true);

    /// <summary>
    /// The preview's note when a line names no finish and the preview assumes nonfoil.
    /// "Regular" is the client's word for the nonfoil finish since #634 (#633).
    /// </summary>
    public const string NoFinish = "Finish not given; counted as regular.";

    // The full CSV's columns a text line can fill. The export's purchasePriceCents is read into purchasePrice.
    private static readonly string[] s_header =
        ["name", "setCode", "collectorNumber", "quantity", "finish", "language", "board", "condition", "purchasePrice", "currency", "notes", "tags", "scryfallId", "location"];

    private static readonly CollectionImportFormat s_format = CollectionImportFormat.For(s_header, CollectionImportFormat.FullCsv);

    // The text export's fields that are full-CSV columns of the same name. Two more are read: unpinned,
    // which follows from an empty scryfallId and is skipped, and purchasePriceCents, read into purchasePrice.
    // Notes and tags are read apart (SplitOwnText), since their text can hold " | "; the location is read apart too (SplitLocation).
    private static readonly HashSet<string> s_exportFields = new(StringComparer.Ordinal)
        { "scryfallId", "finish", "language", "board", "condition", "currency" };

    private const string Unpinned = "unpinned";
    private const string PurchasePriceCents = "purchasePriceCents";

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
            if (digits > 0 && digits < line.Length && line[digits] is 'x' or 'X')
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
        // The export writes notes and then tags last, and either can hold " | key=" text of its own. So
        // the note runs from the first " | notes=" to the last " | tags=", and only the part before the
        // note is split into fields.
        var (body, location) = SplitLocation(line);
        var (head, notes, tags) = SplitOwnText(body);
        var parts = head.Split(" | ");
        if (DeckListLine.Parse(parts[0].Trim()) is not { } card)
            return new Row(number, null, "The line names no card.", parts[0]);

        var fields = Enumerable.Repeat("", s_header.Length).ToArray();
        void Set(string column, string? value) => fields[Array.IndexOf(s_header, column)] = value ?? "";
        Set("name", card.Name);
        Set("setCode", card.SetCode);
        Set("collectorNumber", card.CollectorNumber);
        Set("quantity", (card.Quantity ?? 1).ToString(CultureInfo.InvariantCulture));
        Set("finish", card.Finish);

        var finishGiven = card.Finish != "nonfoil";
        foreach (var part in parts.Skip(1))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !(s_exportFields.Contains(pair[0]) || pair[0] is Unpinned or PurchasePriceCents))
                return new Row(number, null, "The line has a field this app does not read.", card.Name);
            finishGiven |= pair[0] == "finish";
            if (pair[0] == PurchasePriceCents)
                Set("purchasePrice", Cents(pair[1]));
            else if (pair[0] != Unpinned)
                Set(pair[0], pair[1]);
        }
        if (notes is not null)
            Set("notes", notes);
        if (tags is not null)
            Set("tags", tags);
        if (location is not null)
            Set("location", location);

        var cells = s_format.Read(fields, out var error);
        return new Row(number, cells, error, card.Name, finishGiven);
    }

    private const string LocationField = " | location=";

    // The export writes the location last. It runs from the last " | location=", so a note or tag that
    // holds the marker stays with its own field; a location name that holds it is read short.
    private static (string Body, string? Location) SplitLocation(string line)
    {
        var at = line.LastIndexOf(LocationField, StringComparison.Ordinal);
        return at < 0 ? (line, null) : (line[..at], line[(at + LocationField.Length)..]);
    }

    private const string NotesField = " | notes=";
    private const string TagsField = " | tags=";

    // The line before its note and tags, then the note and the tags, each null when the line has none.
    private static (string Head, string? Notes, string? Tags) SplitOwnText(string line)
    {
        var notesAt = line.IndexOf(NotesField, StringComparison.Ordinal);
        var tagsAt = line.LastIndexOf(TagsField, StringComparison.Ordinal);
        if (notesAt < 0)
            return tagsAt < 0 ? (line, null, null) : (line[..tagsAt], null, line[(tagsAt + TagsField.Length)..]);
        var notesEnd = tagsAt > notesAt ? tagsAt : line.Length;
        return (line[..notesAt], line[(notesAt + NotesField.Length)..notesEnd], tagsAt > notesAt ? line[(tagsAt + TagsField.Length)..] : null);
    }

    // Whole cents become the decimal amount the full CSV holds; anything else is passed on for the CSV rules to refuse.
    private static string Cents(string value) =>
        long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var cents)
            ? (cents / 100m).ToString(CultureInfo.InvariantCulture)
            : value;
}

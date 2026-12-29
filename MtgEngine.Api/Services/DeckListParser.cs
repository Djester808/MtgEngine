using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

public static class DeckListParser
{
    /// <summary>A higher quantity is a line error, never a partial add.</summary>
    internal const int MaxQuantityPerLine = 99;

    private const int MaxSideboard = 15;

    private static readonly Regex HeaderCount = new(
        @"\s*:?\s*(?:\(\s*\d+\s*\)|\d+)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        Regex.InfiniteMatchTimeout);

    private static string? Section(string key) => key.ToLowerInvariant() switch
    {
        "main" or "mainboard" or "deck" => "main",
        "side" or "sideboard" => "side",
        "maybe" or "maybeboard" or "considering" => "maybe",
        "commander" or "commanders" => "commander",
        "companion" => "companion",
        _ => null,
    };

    private static string? Header(string line)
    {
        var key = HeaderCount.Replace(line.TrimEnd(':').TrimEnd(), "").TrimEnd();
        return Section(key) ?? (key.ToLowerInvariant() switch
        {
            "about" => "about",
            "land" or "lands" or "creature" or "creatures" or "instant" or "instants"
                or "sorcery" or "sorceries" or "enchantment" or "enchantments" or "battle" or "battles"
                or "artifact" or "artifacts" or "planeswalker" or "planeswalkers"
                or "other spells" or "mtga format" or "arena deck" => "type",
            _ => null,
        });
    }

    /// <summary>True for a section header ("Sideboard", "Creatures: (12)"), which names no card.</summary>
    public static bool IsSectionHeader(string line) => Header(line) is not null;

    /// <param name="Guessed">The board is the parser's reading of the layout; no line states it.</param>
    internal sealed record Line(int Number, string Text, CollectionImportCells? Cells, bool FinishGiven, int? CatId, string? Error, bool Guessed = false);

    public sealed class ParseResult
    {
        internal List<Line> Lines { get; } = [];
        public string? DeckName { get; internal set; }
        public string? CommanderName => Lines.FirstOrDefault(l => l.Cells?.Board == "commander" && l.Error is null)?.Cells?.Name;
        internal bool HasCommanderHeading { get; set; }
        public string? DetectedFormat => HasCommanderHeading || CommanderName is not null ? "commander" : null;
        public IReadOnlyList<(int Qty, string Name)> Cards =>
            [.. Lines.Where(l => l.Error is null).Select(l => (l.Cells!.Quantity, l.Cells!.Name))];

        internal void Add(int number, string raw, CollectionImportCells? cells, bool finishGiven, int? catId = null, string? error = null)
        {
            ImportFile.CheckRows(Lines.Count + 1);
            error ??= cells switch
            {
                null => "invalid",
                { Quantity: < 1 or > MaxQuantityPerLine } => "quantity",
                { Board: "companion" } => "companion",
                _ => null,
            };
            Lines.Add(new Line(number, DeckHistory.Label(raw)!, cells, finishGiven, catId, error));
        }
    }

    public static ParseResult Parse(string text, CancellationToken ct = default) => Parse(text, true, ct);

    /// <param name="guessSideboard">False for a format whose decks have no sideboard.</param>
    internal static ParseResult Parse(string text, bool guessSideboard, CancellationToken ct)
    {
        var result = new ParseResult();
        var section = "main";
        var number = 0;
        var arena = true;
        var gap = false;
        var held = false;
        var sideStart = -1;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            number++;
            var line = raw.Trim().ToString();
            if (line.Length == 0)
            {
                // A blank straight after "Commander" or "Companion" is layout, not the end of the section.
                if (section == "about" || (held && section is "commander" or "companion"))
                    section = "main";
                gap = result.Lines.Count > 0;
                continue;
            }
            // "//Sideboard" is a heading some sites write; any other "//" line is a comment.
            var comment = line.StartsWith("//", StringComparison.Ordinal);
            if (line.StartsWith('#'))
                continue;

            if (Header(comment ? line.TrimStart('/').TrimStart() : line) is { } header)
            {
                arena = false;
                if (header != "type")
                {
                    section = header;
                    held = false;
                    result.HasCommanderHeading |= header == "commander";
                }
                continue;
            }
            if (comment)
                continue;

            // MTG Arena's About section holds the deck's name ("Name Mono-Red Aggro"), not cards.
            if (section == "about")
            {
                if (line.StartsWith("Name ", StringComparison.OrdinalIgnoreCase))
                    result.DeckName ??= DeckHistory.Label(line[5..].Trim());
                continue;
            }

            held = true;
            var side = line.StartsWith("SB:", StringComparison.OrdinalIgnoreCase);
            var card = DeckListLine.Parse(side ? line[3..].Trim() : line);
            if (gap)
            {
                arena &= sideStart < 0;
                sideStart = result.Lines.Count;
                gap = false;
            }
            arena &= !side && card is { Quantity: not null, SetCode: not null, CollectorNumber: not null, Finish: "nonfoil", IsCommander: false }
                && line.Contains(" (", StringComparison.Ordinal);
            var board = side ? "side" : card?.IsCommander == true && section != "companion" ? "commander" : section;
            var cells = card is null ? null : new CollectionImportCells(
                card.Name,
                card.SetCode,
                null,
                card.CollectorNumber,
                null,
                card.Finish,
                Math.Max(1, card.Quantity ?? 1),
                "en",
                null,
                board);
            result.Add(number, raw.ToString(), cells, card?.Finish is "foil" or "etched");
        }

        // Only two headerless blocks of counted Arena printing lines imply a sideboard, and only
        // while the second is small enough to be one (CR 100.4a): a deck pasted in two groups,
        // the commander before the other 99, must not move to the sideboard.
        // A line with an unreadable count is not a card: it is left out, and the sum cannot overflow.
        if (guessSideboard && arena && sideStart >= 0
            && result.Lines.Skip(sideStart).Where(l => l.Error is null).Sum(l => (long)l.Cells!.Quantity) <= MaxSideboard)
        {
            for (var i = sideStart; i < result.Lines.Count; i++)
            {
                var row = result.Lines[i];
                result.Lines[i] = row with { Cells = row.Cells! with { Board = "side" }, Guessed = true };
            }
        }
        return result;
    }

    // Both file readers report physical line numbers. Keep the source text before decoding
    // quotes/entities, even for multiline CSV records and several XML elements on one line.
    private sealed class SourceLines(StringReader source)
    {
        private int _number;
        private string _line = "";

        public string At(int number)
        {
            while (_number < number)
            {
                _line = source.ReadLine() ?? "";
                _number++;
            }
            return _line;
        }
    }

    internal static ParseResult Csv(string text, CancellationToken ct)
    {
        var (format, records) = ImportFile.ReadCsv(text, null, true, ct);
        var result = new ParseResult();
        using var source = new StringReader(text);
        var lines = new SourceLines(source);
        foreach (var record in records.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            var (number, cells, error, _, finishGiven) = ImportFile.ReadRow(format, record, true);
            var reason = error switch
            {
                CollectionImportFormat.QuantityError => "quantity",
                CollectionImportFormat.FinishError => RefusedImportReasons.Finish,
                _ => null,
            };
            if (cells is not null)
            {
                if (Section(cells.Board) is { } board)
                    cells = cells with { Board = board };
                else
                    reason = "board";
            }
            result.Add(number, lines.At(number), cells, finishGiven, error: reason);
        }
        return result;
    }

    internal static ParseResult Mtgo(string text, CancellationToken ct)
    {
        const string invalid = "The file is not a valid MTGO deck.";
        var result = new ParseResult();
        using var source = new StringReader(text);
        var lines = new SourceLines(source);
        using var input = new StringReader(text);
        try
        {
            using var xml = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = CollectionImportLimits.MaxFileBytes,
            });
            while (xml.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (xml.Depth > 8)
                    throw new InvalidRequestException(invalid);
                if (xml.NodeType != XmlNodeType.Element)
                    continue;
                if (xml.Depth == 0 && xml.LocalName != "Deck")
                    throw new InvalidRequestException(invalid);
                if (xml.Depth != 1 || xml.LocalName != "Cards")
                    continue;

                int Number(string key) => int.TryParse(xml.GetAttribute(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
                var number = ((IXmlLineInfo)xml).LineNumber;
                var name = xml.GetAttribute("Name")?.Trim();
                var side = xml.GetAttribute("Sideboard")?.ToLowerInvariant() ?? "false";
                var id = xml.GetAttribute("CatID") is null ? 0 : Number("CatID");
                var cells = string.IsNullOrEmpty(name) || id < 0 || side is not ("true" or "false" or "0" or "1")
                    ? null
                    : new CollectionImportCells(
                        name.Contains("//", StringComparison.Ordinal) ? name : name.Replace("/", " // ", StringComparison.Ordinal),
                        null,
                        null,
                        null,
                        null,
                        "nonfoil",
                        Number("Quantity"),
                        "en",
                        null,
                        side is "true" or "1" ? "side" : "main");
                result.Add(number, lines.At(number), cells, false, id > 0 ? id : null);
            }
        }
        catch (XmlException)
        {
            throw new InvalidRequestException(invalid);
        }
        return result;
    }
}

using System.Text.RegularExpressions;

namespace MtgEngine.Api.Services;

/// <summary>
/// The one line grammar for pasted card lists, shared by the deck import (<see cref="DeckListParser"/>)
/// and the collection text import (<see cref="CollectionTextList"/>): an optional count, the name, an
/// optional printing (<c>(SET) number</c> from a deck text line, <c>[SET] number</c> from TCGplayer
/// Mass Entry) and an optional finish marker (<c>*F*</c> foil, <c>*E*</c> etched).
/// </summary>
/// <remarks>
/// The grammar is fixed. Linear-time matching keeps even hostile lines bounded by their length,
/// without rejecting a card when the server pauses in the middle of a match.
/// </remarks>
public static class DeckListLine
{
    /// <summary>
    /// One card line. <paramref name="Quantity"/> is null when the line gives no count, and
    /// <see cref="int.MaxValue"/> when the count is too large for an int, so each caller applies its own cap.
    /// </summary>
    public sealed record Parsed(int? Quantity, string Name, string? SetCode, string? CollectorNumber, string Finish, bool IsCommander);

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex FinishMarker = new(@"\s+\*([FE])\*$", Options, Regex.InfiniteMatchTimeout);
    // " (M21) 148a", " (NEO) A-232", " (SLD) 123★" or " (M21)"
    private static readonly Regex ParenPrinting = new(@"\s+\(([A-Za-z0-9]+)\)(?:\s+(\S+))?$", Options, Regex.InfiniteMatchTimeout);
    // Mass Entry's " [SLD] 84" or " [SLD]". Two to six characters, so "[Commander]" stays a marker.
    private static readonly Regex BracketPrinting = new(@"\s+\[([A-Za-z0-9]{2,6})\](?:\s+(\S+))?$", Options, Regex.InfiniteMatchTimeout);
    private static readonly Regex CommanderMarker = new(@"\s*(\*CMDR\*|\[Commander\])\s*", Options | RegexOptions.IgnoreCase, Regex.InfiniteMatchTimeout);
    private static readonly Regex Count = new(@"^(\d+)[xX]?\s+(.+)$", Options, Regex.InfiniteMatchTimeout);

    /// <summary>Reads one trimmed, non-empty line; null when it names no card.</summary>
    public static Parsed? Parse(string line)
    {
        var isCommander = CommanderMarker.IsMatch(line);
        if (isCommander)
            line = CommanderMarker.Replace(line, " ").Trim();
        var f = FinishMarker.Match(line);
        var finish = f.Success
            ? f.Groups[1].Value == "F" ? "foil" : "etched"
            : "nonfoil";
        var cleaned = f.Success ? line[..f.Index] : line;

        string? setCode = null, number = null;
        if (ParenPrinting.Match(cleaned) is { Success: true } paren)
            (setCode, number, cleaned) = Printing(paren, cleaned);
        else if (BracketPrinting.Match(cleaned) is { Success: true } bracket)
            (setCode, number, cleaned) = Printing(bracket, cleaned);

        int? quantity = null;
        var name = cleaned;
        if (Count.Match(cleaned) is { Success: true } m)
        {
            // A count too large for int still names a real card: report it as the largest
            // count rather than mistaking the whole line for a card name.
            quantity = int.TryParse(m.Groups[1].Value, out var parsed) ? parsed : int.MaxValue;
            name = m.Groups[2].Value.Trim();
        }
        return string.IsNullOrWhiteSpace(name) ? null : new Parsed(quantity, name, setCode, number, finish, isCommander);
    }

    private static (string SetCode, string? Number, string Remainder) Printing(Match match, string line) =>
        (match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : null, line[..match.Index].Trim());
}

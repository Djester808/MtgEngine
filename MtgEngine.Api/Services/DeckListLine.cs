using System.Text.RegularExpressions;

namespace MtgEngine.Api.Services;

/// <summary>
/// The one line grammar for pasted card lists, shared by the deck import (<see cref="DeckListParser"/>)
/// and the collection text import (<see cref="CollectionTextList"/>): an optional count, the name, an
/// optional printing (<c>(SET) number</c> from a deck text line, <c>[SET] number</c> from TCGplayer
/// Mass Entry) and an optional finish marker (<c>*F*</c> foil, <c>*E*</c> etched).
/// </summary>
/// <remarks>
/// Every pattern runs over pasted text, so each carries a match timeout; a line that times out reads
/// as no card rather than stalling the request.
/// </remarks>
public static class DeckListLine
{
    /// <summary>
    /// One card line. <paramref name="Quantity"/> is null when the line gives no count, and
    /// <see cref="int.MaxValue"/> when the count is too large for an int, so each caller applies its own cap.
    /// </summary>
    public sealed record Parsed(int? Quantity, string Name, string? SetCode, string? CollectorNumber, string Finish, bool IsCommander);

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(50);
    private static readonly Regex FinishMarker = new(@"\s+\*([FE])\*$", RegexOptions.CultureInvariant, Timeout);
    // " (M21) 148a", " (NEO) A-232", " (SLD) 123★" or " (M21)"
    private static readonly Regex ParenPrinting = new(@"\s+\(([A-Za-z0-9]+)\)(?:\s+(\S+))?$", RegexOptions.CultureInvariant, Timeout);
    // Mass Entry's " [SLD] 84" or " [SLD]". Two to six characters, so "[Commander]" stays a marker.
    private static readonly Regex BracketPrinting = new(@"\s+\[([A-Za-z0-9]{2,6})\](?:\s+(\S+))?$", RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex CommanderMarker = new(@"\s*(\*CMDR\*|\[Commander\])\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
    private static readonly Regex Count = new(@"^(\d+)[xX]?\s+(.+)$", RegexOptions.CultureInvariant, Timeout);

    /// <summary>Reads one trimmed, non-empty line; null when it names no card.</summary>
    public static Parsed? Parse(string line)
    {
        try
        {
            var finish = FinishMarker.Match(line) is { Success: true } f
                ? f.Groups[1].Value == "F" ? "foil" : "etched"
                : "nonfoil";
            var cleaned = FinishMarker.Replace(line, "");

            string? setCode = null, number = null;
            if (ParenPrinting.Match(cleaned) is { Success: true } paren)
                (setCode, number, cleaned) = Printing(paren, cleaned);
            else if (BracketPrinting.Match(cleaned) is { Success: true } bracket)
                (setCode, number, cleaned) = Printing(bracket, cleaned);

            var isCommander = CommanderMarker.IsMatch(cleaned);
            cleaned = CommanderMarker.Replace(cleaned, " ").Trim();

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
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static (string SetCode, string? Number, string Remainder) Printing(Match match, string line) =>
        (match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : null, line[..match.Index].Trim());
}

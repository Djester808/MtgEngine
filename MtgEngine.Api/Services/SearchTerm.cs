namespace MtgEngine.Api.Services;

/// <summary>
/// The spellings of a search text to look for in a column lowered by SQLite. Its <c>lower()</c>
/// only knows ASCII, so a stored capital such as "É" stays a capital. The other letters are in
/// lower case, in upper case, and as typed, so a text typed as it is stored is always found.
/// </summary>
internal sealed record SearchTerm(string Lower, string Upper, string Typed)
{
    /// <summary>Null when <paramref name="text"/> is blank: nothing to search for.</summary>
    public static SearchTerm? From(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        return new(
            trimmed.ToLowerInvariant(),
            LowerAscii(trimmed.ToUpperInvariant()),
            LowerAscii(trimmed));
    }

    private static string LowerAscii(string text) =>
        string.Concat(text.Select(c => char.IsAscii(c) ? char.ToLowerInvariant(c) : c));
}

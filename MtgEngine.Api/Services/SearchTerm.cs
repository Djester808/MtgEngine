namespace MtgEngine.Api.Services;

/// <summary>
/// The two spellings of a search text to look for in a column lowered by SQLite. Its
/// <c>lower()</c> only knows ASCII, so a stored capital such as "É" stays a capital. One spelling
/// has the other letters in lower case and one has them in upper case.
/// </summary>
internal sealed record SearchTerm(string Lower, string Upper)
{
    /// <summary>Null when <paramref name="text"/> is blank: nothing to search for.</summary>
    public static SearchTerm? From(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        return new(
            trimmed.ToLowerInvariant(),
            string.Concat(trimmed.ToUpperInvariant().Select(c => char.IsAscii(c) ? char.ToLowerInvariant(c) : c)));
    }
}

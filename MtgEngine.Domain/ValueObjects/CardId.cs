namespace MtgEngine.Domain.ValueObjects;

/// <summary>
/// Scryfall oracle and printing ids are Guids. They arrive as strings (routes, request
/// bodies, upstream JSON) and some of them name files in the disk cache, so anything that
/// is not a Guid is refused before it can become part of a path or an upstream URL.
/// </summary>
public static class CardId
{
    /// <summary>
    /// Accepts only the canonical spelling (lower-case, hyphenated: what Scryfall sends), so
    /// the string stored, used as a lookup key and used to name a file is always the same one.
    /// Other Guid spellings would pass a looser parse yet miss the ordinal-keyed bulk catalog
    /// and fail to match stored rows.
    /// </summary>
    public static bool TryParse(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && string.Equals(value, Canonical(id), StringComparison.Ordinal);

    /// <summary>Lower-case, hyphenated: the form Scryfall itself uses.</summary>
    public static string Canonical(Guid id) => id.ToString("D");
}

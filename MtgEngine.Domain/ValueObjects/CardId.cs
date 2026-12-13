namespace MtgEngine.Domain.ValueObjects;

/// <summary>
/// Scryfall oracle and printing ids are Guids. They arrive as strings (routes, request
/// bodies, upstream JSON) and some of them name files in the disk cache, so anything that
/// is not a Guid is refused before it can become part of a path or an upstream URL.
/// </summary>
public static class CardId
{
    /// <summary>Parses any Guid spelling; <see cref="Canonical"/> gives the one form used for files and URLs.</summary>
    public static bool TryParse(string? value, out Guid id) => Guid.TryParse(value, out id);

    /// <summary>Lower-case, hyphenated: the form Scryfall itself uses.</summary>
    public static string Canonical(Guid id) => id.ToString("D");
}

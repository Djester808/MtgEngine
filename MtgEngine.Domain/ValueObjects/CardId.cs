using System.Diagnostics.CodeAnalysis;

namespace MtgEngine.Domain.ValueObjects;

/// <summary>
/// Scryfall oracle and printing ids are Guids. They arrive as strings (routes, request
/// bodies, upstream JSON) and some of them name files in the disk cache, so anything that
/// is not a Guid is refused before it can become part of a path or an upstream URL (#30).
/// Any Guid spelling is accepted; <see cref="Canonical"/> is the one form used for files,
/// URLs, lookup keys and stored rows, so an upper-case or braced id finds the same card.
/// </summary>
public static class CardId
{
    public static bool TryParse(string? value, out Guid id) => Guid.TryParse(value, out id);

    /// <summary>Lower-case, hyphenated: the form Scryfall itself uses.</summary>
    public static string Canonical(Guid id) => id.ToString("D");

    /// <summary>The canonical spelling of a Guid id; anything else comes back unchanged.</summary>
    [return: NotNullIfNotNull(nameof(value))]
    public static string? Normalize(string? value) => TryParse(value, out var id) ? Canonical(id) : value;
}

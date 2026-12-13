using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>Descriptive characteristics of one face, using current Oracle wording.</summary>
public sealed class CardFace
{
    public required string Name { get; init; }

    /// <summary>Exact mana symbols, such as {2}{W}. Null means no mana cost; {0} is a cost.</summary>
    public string? ManaCost { get; init; }

    /// <summary>The face's colors. An empty collection means colorless.</summary>
    public ImmutableArray<CardColor> Colors { get; init; } = [];

    /// <summary>Colors of an explicit color indicator. Empty when no indicator is present.</summary>
    public ImmutableArray<CardColor> ColorIndicator { get; init; } = [];

    public ImmutableArray<string> Supertypes { get; init; } = [];
    public ImmutableArray<string> CardTypes { get; init; } = [];
    public ImmutableArray<string> Subtypes { get; init; } = [];

    /// <summary>Oracle rules text retained as text, without interpretation or execution.</summary>
    public string RulesText { get; init; } = string.Empty;

    /// <summary>Value as written, including expressions such as * or 1+*. Null when absent.</summary>
    public string? Power { get; init; }

    /// <summary>Value as written, including expressions such as * or 1+*. Null when absent.</summary>
    public string? Toughness { get; init; }

    /// <summary>Loyalty as written on this face, not a count of counters during a game.</summary>
    public string? Loyalty { get; init; }

    /// <summary>Defense as written on this face, not a count of counters during a game.</summary>
    public string? Defense { get; init; }
}

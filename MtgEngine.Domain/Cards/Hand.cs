using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>A player's hand of individual card copies.</summary>
public sealed class Hand
{
    public required string PlayerId { get; init; }

    /// <summary>Cards in display order, with no top or bottom. Empty means an empty hand.</summary>
    public ImmutableArray<CardCopy> Cards { get; init; } = [];
}

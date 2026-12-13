using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>A player's ordered graveyard of individual card copies.</summary>
public sealed class Graveyard
{
    public required string PlayerId { get; init; }

    /// <summary>Top card first, bottom card last. Empty means an empty graveyard.</summary>
    public ImmutableArray<CardCopy> Cards { get; init; } = [];
}

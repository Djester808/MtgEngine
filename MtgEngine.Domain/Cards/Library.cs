using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>A player's ordered library of individual card copies.</summary>
public sealed class Library
{
    public required string PlayerId { get; init; }

    /// <summary>Top card first, bottom card last. Empty means an empty library.</summary>
    public ImmutableArray<CardCopy> Cards { get; init; } = [];
}

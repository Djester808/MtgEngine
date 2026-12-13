using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>The exile zone shared by all players.</summary>
public sealed class Exile
{
    /// <summary>Cards in display order, with no top or bottom. Empty means an empty exile zone.</summary>
    public ImmutableArray<CardCopy> Cards { get; init; } = [];
}

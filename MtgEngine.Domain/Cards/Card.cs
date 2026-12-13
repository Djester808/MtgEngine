using System.Collections.Immutable;

namespace MtgEngine.Domain.Cards;

/// <summary>A card's descriptive identity and ordered faces, independent of a printing or game.</summary>
public sealed class Card
{
    /// <summary>Stable definition identifier shared by printings of the same card.</summary>
    public required string Id { get; init; }

    /// <summary>One face for an ordinary card; separate entries retain each face's characteristics.</summary>
    public required ImmutableArray<CardFace> Faces { get; init; }
}

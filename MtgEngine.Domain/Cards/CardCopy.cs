namespace MtgEngine.Domain.Cards;

/// <summary>An individual copy of a card, distinct from its shared definition.</summary>
public sealed class CardCopy
{
    /// <summary>Unique identity of this individual copy.</summary>
    public required string CopyId { get; init; }

    /// <summary>The Id of the shared Card definition.</summary>
    public required string CardId { get; init; }

    /// <summary>The Player.Id of this copy's owner, independent of its container.</summary>
    public required string OwnerId { get; init; }
}

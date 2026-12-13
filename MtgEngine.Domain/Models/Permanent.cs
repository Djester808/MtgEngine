namespace MtgEngine.Domain.Models;

/// <summary>An individually identified object on the battlefield.</summary>
public sealed class Permanent
{
    public required string Id { get; init; }

    /// <summary>References CardCopy.CopyId in Game.CardCopies; null means no reference supplied.</summary>
    public string? CardCopyId { get; init; }

    /// <summary>The owning Player.Id; intended to match the referenced copy's OwnerId. Not enforced here.</summary>
    public required string OwnerId { get; init; }

    /// <summary>The Player.Id of the player controlling this permanent.</summary>
    public required string ControllerId { get; init; }
}

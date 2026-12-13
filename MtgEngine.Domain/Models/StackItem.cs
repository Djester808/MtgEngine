using MtgEngine.Domain.Enums;

namespace MtgEngine.Domain.Models;

/// <summary>An individually identified spell or ability on the stack.</summary>
public sealed class StackItem
{
    public required string Id { get; init; }

    /// <summary>The card represented by a spell: references CardCopy.CopyId in Game.CardCopies.
    /// Null means no reference supplied. AbilitySource records an ability's source separately.</summary>
    public string? CardCopyId { get; init; }

    /// <summary>The typed source identity for an ability; null means no source identity supplied.</summary>
    public AbilitySource? AbilitySource { get; init; }

    /// <summary>The Player.Id of the player controlling this entry.</summary>
    public required string ControllerId { get; init; }

    public required StackItemType Type { get; init; }
}

namespace MtgEngine.Domain.Models;

/// <summary>An individually identified entry in the command zone.</summary>
public sealed class CommandZoneItem
{
    public required string Id { get; init; }

    /// <summary>References CardCopy.CopyId in Game.CardCopies; null means no reference supplied.</summary>
    public string? CardCopyId { get; init; }
}

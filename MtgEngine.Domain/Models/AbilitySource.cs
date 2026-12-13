using MtgEngine.Domain.Enums;

namespace MtgEngine.Domain.Models;

/// <summary>The typed identity of an ability's source, which may be absent from the current board.</summary>
public sealed class AbilitySource
{
    public required AbilitySourceType Type { get; init; }

    /// <summary>The source's CardCopy.CopyId or object Id, as selected by Type.
    /// Records identity only; resolution and source history are not supplied.</summary>
    public required string Id { get; init; }
}

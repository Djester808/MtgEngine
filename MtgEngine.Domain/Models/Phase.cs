using System.Collections.Immutable;
using MtgEngine.Domain.Enums;

namespace MtgEngine.Domain.Models;

/// <summary>A descriptive phase structure, independent of turn progression.</summary>
public sealed class Phase
{
    public required PhaseType Type { get; init; }

    /// <summary>Steps in their described order. Main phases have no steps.</summary>
    public ImmutableArray<StepType> Steps { get; init; } = [];
}

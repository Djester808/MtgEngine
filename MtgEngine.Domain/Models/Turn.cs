using MtgEngine.Domain.Enums;

namespace MtgEngine.Domain.Models;

/// <summary>A turn's number, active player, and current position, without progression behavior.</summary>
public sealed class Turn
{
    public required int Number { get; init; }

    /// <summary>The Player.Id of the player whose turn this is.</summary>
    public required string ActivePlayerId { get; init; }

    public required Phase CurrentPhase { get; init; }

    /// <summary>The current step, or null during a main phase. Not validated here.</summary>
    public StepType? CurrentStep { get; init; }
}

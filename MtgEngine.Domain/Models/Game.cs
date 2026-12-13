using System.Collections.Immutable;
using MtgEngine.Domain.Cards;
using MtgEngine.Domain.Enums;

namespace MtgEngine.Domain.Models;

/// <summary>A game identified by its players and board.</summary>
public sealed class Game
{
    public required string Id { get; init; }

    public required GameType Type { get; init; }

    public required ImmutableArray<Player> Players { get; init; }

    /// <summary>All card copies in this game, including copies represented by permanents.</summary>
    public ImmutableArray<CardCopy> CardCopies { get; init; } = [];

    /// <summary>Designated commanders, referencing CardCopy.CopyId in CardCopies regardless of zone.
    /// Empty for other game types by convention; no legality or consistency checks are performed.</summary>
    public ImmutableArray<string> CommanderCardCopyIds { get; init; } = [];

    public required Board Board { get; init; }

    /// <summary>Null before a turn has been established.</summary>
    public Turn? CurrentTurn { get; init; }
}

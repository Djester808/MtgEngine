using System.Collections.Immutable;
using MtgEngine.Domain.Cards;

namespace MtgEngine.Domain.Models;

/// <summary>The table's zone container, distinct from the battlefield zone.</summary>
public sealed class Board
{
    public ImmutableArray<Library> Libraries { get; init; } = [];

    public ImmutableArray<Hand> Hands { get; init; } = [];

    public ImmutableArray<Graveyard> Graveyards { get; init; } = [];

    public required Exile Exile { get; init; }

    public required Stack Stack { get; init; }

    public required Battlefield Battlefield { get; init; }

    /// <summary>Present for Commander games in the current app scope; otherwise null. Not enforced here.</summary>
    public CommandZone? CommandZone { get; init; }
}

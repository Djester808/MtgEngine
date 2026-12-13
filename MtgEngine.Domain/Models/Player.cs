namespace MtgEngine.Domain.Models;

/// <summary>A participant in one game, with an identity separate from an app account.</summary>
public sealed class Player
{
    /// <summary>The player identity referenced by Library.PlayerId.</summary>
    public required string Id { get; init; }

    /// <summary>The player's display name.</summary>
    public required string Name { get; init; }

    /// <summary>The supplied life total; no starting total is assumed.</summary>
    public required int Life { get; init; }
}

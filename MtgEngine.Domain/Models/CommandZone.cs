using System.Collections.Immutable;

namespace MtgEngine.Domain.Models;

/// <summary>The command zone shared by all players.</summary>
public sealed class CommandZone
{
    /// <summary>Entries in display order, with no top or bottom. Empty means an empty command zone.</summary>
    public ImmutableArray<CommandZoneItem> Items { get; init; } = [];
}

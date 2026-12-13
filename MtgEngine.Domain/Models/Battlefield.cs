using System.Collections.Immutable;

namespace MtgEngine.Domain.Models;

/// <summary>The battlefield shared by all players.</summary>
public sealed class Battlefield
{
    /// <summary>Permanents in display order, with no top or bottom. Empty means an empty battlefield.</summary>
    public ImmutableArray<Permanent> Permanents { get; init; } = [];
}

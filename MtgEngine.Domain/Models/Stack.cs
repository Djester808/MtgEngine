using System.Collections.Immutable;

namespace MtgEngine.Domain.Models;

/// <summary>The stack shared by all players.</summary>
public sealed class Stack
{
    /// <summary>Top entry first, bottom entry last. Empty means an empty stack.</summary>
    public ImmutableArray<StackItem> Items { get; init; } = [];
}

using System.Runtime.CompilerServices;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>One index per owner-checked read snapshot. A new revision or catalog gets a new
/// snapshot. Expiring the snapshot also releases the index, without storing typed prefixes.</summary>
internal sealed class CollectionFilterIndex
{
    private static readonly ConditionalWeakTable<CollectionDetailDto, CollectionFilterIndex> Indexes = new();

    public static CollectionFilterIndex For(CollectionDetailDto snapshot, CancellationToken ct) =>
        Indexes.GetValue(snapshot, collection => new CollectionFilterIndex(collection, ct));

    private const int MaxMatches = 8;
    private readonly string[] _types;
    private readonly string[] _tags;

    private CollectionFilterIndex(CollectionDetailDto collection, CancellationToken ct)
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in collection.Cards)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var type in row.CardDetails?.CardTypes ?? [])
                types.Add(type.ToString());
            foreach (var finish in CollectionFinishData.Finishes)
            {
                if (CollectionReadService.Quantity(row, finish) <= 0)
                    continue;
                row.FinishData.TryGetValue(finish, out var metadata);
                tags.UnionWith(metadata?.Tags ?? row.Tags);
            }
        }
        _types = [.. types];
        _tags = tags.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public CollectionFilterChoices Match(string? prefix)
    {
        prefix ??= string.Empty;
        // An exact tag sorts before all its longer matches. Otherwise start at its insertion point.
        var position = Array.BinarySearch(_tags, prefix, StringComparer.OrdinalIgnoreCase);
        // mutation-gate equivalent `position <= 0`: only 0 differs, and Skip(~0) and Skip(0) both start at the first tag.
        var matches = _tags.Skip(position < 0 ? ~position : position)
            .TakeWhile(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(MaxMatches);
        return new(_types, [.. matches]);
    }
}

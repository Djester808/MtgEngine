using System.Collections.Concurrent;

namespace MtgEngine.Api.Services;

/// <summary>
/// Cards the model was asked to score and left out of its answer. A card it leaves out once it
/// can leave out every time, and each asking is paid for, so it waits before it is asked again.
/// Kept in memory: a restart costs one more asking.
/// </summary>
public sealed class UnansweredCards(TimeProvider clock)
{
    /// <summary>The same time a suggestions list that lacks a score is served for.</summary>
    internal static readonly TimeSpan Wait = TimeSpan.FromHours(1);

    /// <summary>A score's version holds the caller's focus, so the keys need a ceiling.</summary>
    internal const int Capacity = 10_000;

    private readonly ConcurrentDictionary<(string Commander, string Card, string Version), DateTimeOffset> _until = new();

    public bool Contains(string commander, string card, string version) =>
        _until.TryGetValue((commander, card, version), out var until) && clock.GetUtcNow() < until;

    public void Add(string commander, string card, string version)
    {
        var now = clock.GetUtcNow();
        if (_until.Count >= Capacity)
        {
            foreach (var (key, until) in _until)
                if (until <= now)
                    _until.TryRemove(key, out _);
        }

        // Full of cards still waiting: this one is asked again next time.
        if (_until.Count < Capacity)
            _until[(commander, card, version)] = now + Wait;
    }
}

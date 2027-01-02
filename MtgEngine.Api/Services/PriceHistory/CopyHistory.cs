using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>Copies of one printing, by finish.</summary>
internal readonly record struct Copies(int Regular, int Foil, int Etched)
{
    public bool IsNone => this == default;
    public bool IsNegative => Regular < 0 || Foil < 0 || Etched < 0;

    public static Copies operator +(Copies a, Copies b) => new(a.Regular + b.Regular, a.Foil + b.Foil, a.Etched + b.Etched);
    public static Copies operator -(Copies a, Copies b) => new(a.Regular - b.Regular, a.Foil - b.Foil, a.Etched - b.Etched);
}

/// <summary>A printing as a collection row names it; a null <paramref name="ScryfallId"/> is an unpinned row.</summary>
internal readonly record struct HeldPrinting(string OracleId, string? ScryfallId);

/// <param name="Days">The days the copies are known for, ascending.</param>
/// <param name="Copies">Each printing held on any of them, with its copies at the end of each day in <paramref name="Days"/>.</param>
internal sealed record HeldCopies(DateTime[] Days, Dictionary<HeldPrinting, Copies[]> Copies);

/// <summary>
/// How many copies a collection held at the end of each past day, worked out from its card events
/// (#765). A day the events cannot account for is left out.
/// </summary>
/// <remarks>
/// The events of a card are replayed forward and must end at exactly the copies the collection holds
/// now. When they do not, something happened that was never recorded and no earlier day can be
/// trusted. Then only the days since the collection last changed are known: they held what it holds now.
/// </remarks>
internal static class CopyHistory
{
    /// <param name="collection">The collection, for when it was made and last changed.</param>
    /// <param name="rows">Its rows as they are now.</param>
    /// <param name="events">Every card event of the collection, in any order.</param>
    /// <param name="recordingSince">When the app recorded its first card event for anyone; null when it has none.</param>
    /// <param name="days">The days asked for, as UTC midnights in ascending order.</param>
    public static HeldCopies Replay(
        Collection collection, IReadOnlyCollection<CollectionCard> rows, IReadOnlyCollection<CollectionCardEvent> events,
        DateTime? recordingSince, IEnumerable<DateTime> days)
    {
        var known = days.Where(d => End(d) > collection.CreatedAt).ToArray();
        var rowsByCard = rows.ToLookup(r => r.OracleId);
        var eventsByCard = events.ToLookup(e => e.OracleId);
        var held = new Dictionary<HeldPrinting, Copies[]>();
        var since = DateTime.MinValue;
        foreach (var card in rowsByCard.Select(g => g.Key).Union(eventsByCard.Select(g => g.Key)))
        {
            if (ReplayCard(card, rowsByCard[card], eventsByCard[card], known, held) is not { } unrecorded)
                return SinceLastChange(collection, rows, events, known);
            if (unrecorded.Count == 0)
                continue;
            // Copies without an event can only be older than the recording itself. They were there when
            // it began, but nobody knows since when. Anything else is a gap in the history.
            if (!(collection.CreatedAt < recordingSince) || !rowsByCard[card].Where(r => unrecorded.Contains(Place(r))).All(r => r.AddedAt < recordingSince))
                return SinceLastChange(collection, rows, events, known);
            since = recordingSince.Value;
        }
        return Known(known, held, since);
    }

    /// <summary>The copies held now, for the days that ended after the last change of any kind.</summary>
    private static HeldCopies SinceLastChange(
        Collection collection, IReadOnlyCollection<CollectionCard> rows, IReadOnlyCollection<CollectionCardEvent> events, DateTime[] days)
    {
        var held = rows.GroupBy(r => new HeldPrinting(r.OracleId, r.ScryfallId))
            .ToDictionary(g => g.Key, g => Enumerable.Repeat(g.Select(Held).Aggregate((a, b) => a + b), days.Length).ToArray());
        // mutation-gate equivalent `events.Select(e => e.CreatedAt).Prepend`: Max does not depend on the order
        return Known(days, held, events.Select(e => e.CreatedAt).Append(collection.UpdatedAt).Max());
    }

    private static HeldCopies Known(DateTime[] days, Dictionary<HeldPrinting, Copies[]> held, DateTime since)
    {
        var skip = days.TakeWhile(d => End(d) <= since).Count();
        return new(days[skip..], held.ToDictionary(h => h.Key, h => h.Value[skip..]));
    }

    /// <summary>
    /// Adds one card's copies at the end of each day to <paramref name="held"/>. Returns the places that
    /// held copies no event brought in, or null when the events do not add up to the rows.
    /// </summary>
    private static HashSet<(string? Printing, string Board)>? ReplayCard(
        string oracleId, IEnumerable<CollectionCard> rows, IEnumerable<CollectionCardEvent> events, DateTime[] days, Dictionary<HeldPrinting, Copies[]> held)
    {
        var now = rows.GroupBy(Place).ToDictionary(g => g.Key, g => g.Select(Held).Aggregate((a, b) => a + b));
        // A re-pin and a new count saved by one edit are two events; the re-pin comes first.
        var ordered = events.OrderBy(e => e.CreatedAt).ThenByDescending(e => e.EventType == CollectionCardEventType.PrintingChanged).ToList();
        var copies = new Dictionary<(string? Printing, string Board), Copies>();
        // An old re-pin does not say which printing the row had, so with any in the history the events
        // must account for every copy themselves. Without one, what they leave over was there first.
        if (ordered.TrueForAll(e => e.EventType != CollectionCardEventType.PrintingChanged))
        {
            foreach (var (place, count) in now)
                copies[place] = count;
            foreach (var change in ordered)
                copies[Place(change)] = copies.GetValueOrDefault(Place(change)) - Delta(change);
        }
        if (copies.Values.Any(c => c.IsNegative))
            return null;
        var unrecorded = copies.Where(c => !c.Value.IsNone).Select(c => c.Key).ToHashSet();

        var next = 0;
        for (var i = 0; i < days.Length; i++)
        {
            for (; next < ordered.Count && ordered[next].CreatedAt < End(days[i]); next++)
            {
                if (!Apply(ordered, next, copies))
                    return null;
            }
            foreach (var ((printing, _), count) in copies)
            {
                var key = new HeldPrinting(oracleId, printing);
                if (!held.TryGetValue(key, out var byDay))
                    held[key] = byDay = new Copies[days.Length];
                byDay[i] += count;
            }
        }
        for (; next < ordered.Count; next++)
        {
            if (!Apply(ordered, next, copies))
                return null;
        }
        return copies.Keys.Union(now.Keys).All(p => copies.GetValueOrDefault(p) == now.GetValueOrDefault(p)) ? unrecorded : null;
    }

    /// <returns>False when the event cannot be right for the copies held at that moment.</returns>
    private static bool Apply(List<CollectionCardEvent> ordered, int index, Dictionary<(string? Printing, string Board), Copies> copies)
    {
        var change = ordered[index];
        var place = Place(change);
        if (change.PreviousScryfallId is { } previous)
        {
            var old = (previous, change.Board);
            if (!IsMerge(ordered, index, old))
            {
                // Only this row's copies: a row in another language can share the old printing.
                var moved = new Copies(change.QuantityAfter, change.QuantityFoilAfter, change.QuantityEtchedAfter);
                copies[old] = copies.GetValueOrDefault(old) - moved;
                copies[place] = copies.GetValueOrDefault(place) + moved;
                if (copies[old].IsNegative)
                    return false;
            }
        }
        else if (change.EventType == CollectionCardEventType.PrintingChanged)
        {
            // The event names only the new printing. The old one is certain when the board held one other.
            var from = copies.Where(c => c.Key.Board == place.Board && c.Key != place && !c.Value.IsNone).Select(c => c.Key).ToList();
            if (from.Count != 1)
                return false;
            copies[place] = copies.GetValueOrDefault(place) + copies[from[0]];
            copies.Remove(from[0]);
        }
        copies[place] = copies.GetValueOrDefault(place) + Delta(change);
        return !copies[place].IsNegative;
    }

    /// <summary>
    /// Whether the re-pin put its copies on a row that already had the new printing. The two events before
    /// it then took the old row away and added its copies, so there is nothing left to move.
    /// </summary>
    private static bool IsMerge(List<CollectionCardEvent> ordered, int index, (string? Printing, string Board) old) =>
        // mutation-gate equivalent `index > 2`: a removal as the first event takes more than was held, and the replay stops there
        index >= 2 && ordered[index - 2].EventType == CollectionCardEventType.Removed
        && Place(ordered[index - 2]) == old && Place(ordered[index - 1]) == Place(ordered[index]);

    private static DateTime End(DateTime day) => day.AddDays(1);
    private static (string? Printing, string Board) Place(CollectionCardEvent e) => (e.ScryfallId, e.Board);
    private static (string? Printing, string Board) Place(CollectionCard row) => (row.ScryfallId, row.Board);
    private static Copies Delta(CollectionCardEvent e) => new(e.QuantityDelta, e.QuantityFoilDelta, e.QuantityEtchedDelta);
    private static Copies Held(CollectionCard row) => new(row.Quantity, row.QuantityFoil, row.QuantityEtched);
}

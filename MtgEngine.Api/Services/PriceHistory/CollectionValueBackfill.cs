using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>
/// Works out what each collection was worth on past days that have no value yet (#765): the copies
/// held when the day ended, each at its own finish's USD price of that day, as the daily recorder
/// does it. Copies without a price are left out of the value and of the priced count, and a day on
/// which that would hide a real part of the value is left out altogether.
/// </summary>
public sealed class CollectionValueBackfill(MtgEngineDbContext db, ICardLookup cards, ILogger<CollectionValueBackfill> logger)
{
    // The source has days with prices missing: none at all for 2026-10-14, one in seven foils gone on
    // 2026-11-26. Past this share of the value, the day would show a drop that never happened.
    private const decimal LargestGap = 0.02m;

    // How far before the first day a price is looked for, to notice that the first day lacks one.
    private const int LookBackDays = 7;

    /// <summary>Fills missing values for the supplied UTC days in ascending order. Returns how many it added.</summary>
    /// <exception cref="InvalidOperationException">Some collections failed; the others were filled.</exception>
    internal async Task<int> FillAsync(DateTime[] days, CancellationToken ct)
    {
        var recordingSince = await db.CollectionCardEvents.MinAsync(e => (DateTime?)e.CreatedAt, ct).ConfigureAwait(false);
        var collections = await db.Collections.AsNoTracking()
            .Where(c => !c.IsDeck && c.Kind != CollectionKinds.Wishlist)
            .Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        var added = 0;
        var failed = 0;
        foreach (var id in collections)
        {
            try
            {
                added += await FillAsync(id, days, recordingSince, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // One bad collection must not cost the others their days.
                db.ChangeTracker.Clear();
                failed++;
                logger.LogWarning(exception, "Collection value backfill: skipped collection {CollectionId}", id);
            }
        }
        return failed == 0 ? added : throw new InvalidOperationException($"The value of {failed} collections could not be filled.");
    }

    private async Task<int> FillAsync(Guid collectionId, IEnumerable<DateTime> days, DateTime? recordingSince, CancellationToken ct)
    {
        var recorded = await db.CollectionValueSnapshots.Where(s => s.CollectionId == collectionId)
            .Select(s => s.CapturedAt).ToListAsync(ct).ConfigureAwait(false);
        var missing = days.Except(recorded).ToArray();
        if (missing.Length == 0 || await HeldAsync(collectionId, missing, recordingSince, ct).ConfigureAwait(false) is not { Days.Length: > 0 } held)
            return 0;

        var copiesByPrinting = new Dictionary<string, List<Copies[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (card, copies) in held.Copies.Where(h => Array.Exists(h.Value, c => !c.IsNone)))
        {
            var printing = card.ScryfallId
                ?? await cards.ShownPrintingAsync(card.OracleId, await cards.TryGetPrintingsAsync(card.OracleId, ct).ConfigureAwait(false) ?? [], ct).ConfigureAwait(false);
            // Without the printing there is no telling what these copies were worth.
            if (printing is null)
                return 0;
            if (!copiesByPrinting.TryGetValue(printing, out var list))
                copiesByPrinting[printing] = list = [];
            list.Add(copies);
        }

        var totals = new DayTotal[held.Days.Length];
        var first = held.Days[0].AddDays(-LookBackDays);
        foreach (var ids in copiesByPrinting.Keys.Chunk(PriceGaps.QueryChunk))
        {
            var prices = await db.CardPriceSnapshots.AsNoTracking()
                .Where(s => ids.Contains(s.ScryfallId) && s.CapturedAt >= first)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var printing in prices.GroupBy(s => s.ScryfallId))
                AddPrinting(totals, held.Days, copiesByPrinting[printing.Key], printing.ToDictionary(s => s.CapturedAt));
        }

        for (var i = 0; i < totals.Length; i++)
        {
            var total = totals[i];
            if (total.Gap > total.Value * LargestGap)
                continue;
            db.CollectionValueSnapshots.Add(new CollectionValueSnapshot
            {
                CollectionId = collectionId,
                CapturedAt = held.Days[i],
                ValueUsd = Math.Round(total.Value, 2, MidpointRounding.AwayFromZero),
                PricedCopies = total.PricedCopies,
            });
        }
        var added = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // mutation-gate equivalent `;`: saved rows stay tracked as unchanged and are never read back; clearing only frees memory
        db.ChangeTracker.Clear();
        return added;
    }

    /// <summary>Adds one printing's copies to each day and estimates the gap for finishes missing a price.</summary>
    private static void AddPrinting(DayTotal[] totals, DateTime[] days, List<Copies[]> held, Dictionary<DateTime, CardPriceSnapshot> prices)
    {
        var ordered = prices.Values.OrderBy(p => p.CapturedAt).ToArray();
        AddFinish(c => c.Regular, p => p.Usd);
        AddFinish(c => c.Foil, p => p.UsdFoil);
        AddFinish(c => c.Etched, p => p.UsdEtched);

        void AddFinish(Func<Copies, int> count, Func<CardPriceSnapshot, decimal?> priceOf)
        {
            // Until the first quote, use it only to weigh the gap. A later quote never adds priced copies.
            var estimate = ordered.Select(priceOf).FirstOrDefault(p => p.HasValue);
            var i = 0;
            foreach (var day in PriceGaps.Days(days[0].AddDays(-LookBackDays), days[^1]))
            {
                var price = prices.TryGetValue(day, out var row) ? priceOf(row) : null;
                estimate = price ?? estimate;
                if (day != days[i])
                    continue;
                var copies = held.Sum(h => count(h[i]));
                if (price is { } each)
                {
                    totals[i].Value += copies * each;
                    totals[i].PricedCopies += copies;
                }
                else
                {
                    totals[i].Gap += copies * (estimate ?? 0);
                }
                i++;
            }
        }
    }

    /// <summary>One day's sum. Gap weighs missing copies at the latest earlier price or, failing that, the first later one.</summary>
    private record struct DayTotal(decimal Value, int PricedCopies, decimal Gap);

    /// <summary>The copies held on each day; null when the collection was deleted meanwhile.</summary>
    private async Task<HeldCopies?> HeldAsync(Guid collectionId, DateTime[] days, DateTime? recordingSince, CancellationToken ct)
    {
        // One transaction, so a change made between the reads cannot look like a gap in the history.
        Collection? collection;
        List<CollectionCard> rows;
        List<CollectionCardEvent> events;
        await using (await db.Database.BeginReadSnapshotAsync(ct).ConfigureAwait(false))
        {
            collection = await db.Collections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == collectionId, ct).ConfigureAwait(false);
            if (collection is null)
                return null;
            rows = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == collectionId).ToListAsync(ct).ConfigureAwait(false);
            events = await db.CollectionCardEvents.AsNoTracking()
                .Where(e => e.UserId == collection.UserId && e.CollectionId == collectionId).ToListAsync(ct).ConfigureAwait(false);
        }
        return CopyHistory.Replay(collection, rows, events, recordingSince, days);
    }
}

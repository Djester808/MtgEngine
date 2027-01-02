using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>Finds which owned printings have days without a price that the history file could fill (#765).</summary>
public sealed class PriceGaps(MtgEngineDbContext db, ICardLookup cards)
{
    // Printings per query: well inside SQLite's limit on parameters.
    internal const int QueryChunk = 500;

    /// <summary>Coverage from before a database restore must not hide gaps in the restored history.</summary>
    internal async Task<BackfillProgress> LoadProgressAsync(string folder, CancellationToken ct)
    {
        var progress = BackfillProgress.Load(folder);
        if (progress.ImportedSnapshotId is { } id && !await db.CardPriceSnapshots.AnyAsync(s => s.Id == id, ct).ConfigureAwait(false))
            return new();
        if (progress.LatestSnapshotId is { } latest && !await db.CardPriceSnapshots.AnyAsync(s => s.Id == latest, ct).ConfigureAwait(false))
            return new();
        return progress;
    }

    internal async Task SaveProgressAsync(BackfillProgress progress, string folder, CancellationToken ct)
    {
        progress.LatestSnapshotId = await db.CardPriceSnapshots.OrderByDescending(s => s.CapturedAt)
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        progress.Save(folder);
    }

    /// <summary>
    /// Every printing owned now or on any day since <paramref name="since"/>. One that was sold is still
    /// in the value of the days before. An unpinned row counts as the usual printing, which the daily
    /// recorder prices, and as the printing the app shows for it, which its value is made of.
    /// </summary>
    internal async Task<HashSet<string>> OwnedPrintingsAsync(DateTime since, CancellationToken ct)
    {
        var rows = await db.CollectionCards.AsNoTracking()
            .Select(c => new { c.OracleId, c.ScryfallId }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var past = await db.CollectionCardEvents.AsNoTracking().Where(e => e.CreatedAt >= since)
            .Select(e => new { e.OracleId, e.ScryfallId }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        // The event that brought a re-pinned copy in can be older than the window.
        var replaced = await db.CollectionCardEvents.AsNoTracking().Where(e => e.CreatedAt >= since)
            .Select(e => e.PreviousScryfallId).Distinct().ToListAsync(ct).ConfigureAwait(false);

        var owned = rows.Concat(past).Select(c => c.ScryfallId).Concat(replaced).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var oracleId in rows.Concat(past).Where(c => c.ScryfallId is null).Select(c => c.OracleId).Distinct())
        {
            var printings = await cards.TryGetPrintingsAsync(oracleId, ct).ConfigureAwait(false) ?? [];
            if (printings.Length > 0)
                owned.Add(printings[0].ScryfallId);
            if (await cards.ShownPrintingAsync(oracleId, printings, ct).ConfigureAwait(false) is { } shown)
                owned.Add(shown);
        }
        return owned;
    }

    /// <summary>
    /// The printings of <paramref name="owned"/> with a day to fill between <paramref name="from"/> and
    /// <paramref name="yesterday"/>. Moves <see cref="BackfillProgress.CoveredThrough"/> on for the rest.
    /// </summary>
    /// <remarks>
    /// A missing day is not always a gap: a card nobody sells has no price. So a day is only wanted for a
    /// printing the backfill has never looked up, on a day the recorder did not run, or before the
    /// recorder's first row for that printing (a card added after the day's last recording).
    /// </remarks>
    internal async Task<HashSet<string>> FindAsync(HashSet<string> owned, BackfillProgress progress, DateTime from, DateTime yesterday, CancellationToken ct)
    {
        var due = owned.Where(id => !progress.CoveredThrough.ContainsKey(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // mutation-gate equivalent `progress.CoveredThrough[id] <= yesterday`: one covered through yesterday has no day left to miss and keeps its cover
        var open = owned.Where(id => !due.Contains(id) && progress.CoveredThrough[id] < yesterday).ToList();
        if (open.Count == 0)
            return due;

        DateTime FirstOpen(string id) => progress.CoveredThrough[id] < from ? from : progress.CoveredThrough[id].AddDays(1);
        var floor = open.Min(FirstOpen);
        var recorderRan = await RecordedDaysAsync(floor, yesterday, ct).ConfigureAwait(false);

        foreach (var ids in open.Chunk(QueryChunk))
        {
            var rows = (await db.CardPriceSnapshots.AsNoTracking()
                .Where(s => ids.Contains(s.ScryfallId) && s.CapturedAt >= from)
                .Select(s => new { s.ScryfallId, s.CapturedAt, s.Source }).ToListAsync(ct).ConfigureAwait(false))
                .ToLookup(s => s.ScryfallId, StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                var stored = rows[id].Select(r => r.CapturedAt).ToHashSet();
                var recorded = rows[id].Where(r => r.Source == PriceSource.Scryfall).Select(r => (DateTime?)r.CapturedAt).Min();
                var missing = Days(FirstOpen(id), yesterday).Where(d => !stored.Contains(d)).ToList();
                // mutation-gate equivalent `d <= recorded`: the recorder's first day for the printing is stored, so it is never missing
                if (missing.Exists(d => !recorderRan.Contains(d) || d < recorded))
                    due.Add(id);
                else if (missing.Count == 0 || recorded is not null)
                    progress.CoveredThrough[id] = yesterday;
            }
        }
        return due;
    }

    /// <summary>After the file's build date only a day the recorder ran is ready to value.</summary>
    internal async Task<DateTime[]> ValueDaysAsync(DateTime from, DateTime yesterday, DateTime built, CancellationToken ct)
    {
        var days = Days(from, yesterday);
        if (built >= yesterday)
            return days.ToArray();
        var recorded = await RecordedDaysAsync(built < from ? from : built.AddDays(1), yesterday, ct).ConfigureAwait(false);
        return days.Where(d => d <= built || recorded.Contains(d)).ToArray();
    }

    internal async Task<HashSet<DateTime>> RecordedDaysAsync(DateTime floor, DateTime through, CancellationToken ct) =>
        (await db.CardPriceSnapshots
            .Where(s => s.CapturedAt >= floor && s.CapturedAt <= through && s.Source == PriceSource.Scryfall)
            .Select(s => s.CapturedAt).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

    internal static IEnumerable<DateTime> Days(DateTime from, DateTime through)
    {
        for (var day = from; day <= through; day = day.AddDays(1))
            yield return day;
    }
}

internal static class ShownPrinting
{
    /// <summary>
    /// The Scryfall id of the printing the app shows, and values, for a card with no chosen printing.
    /// The definition does not carry the id, so it is found by set and collector number.
    /// </summary>
    public static async Task<string?> ShownPrintingAsync(this ICardLookup cards, string oracleId, PrintingDto[] printings, CancellationToken ct)
    {
        var shown = await cards.GetByOracleIdAsync(oracleId, ct).ConfigureAwait(false);
        return Array.Find(printings, p => p.SetCode == shown?.SetCode && p.CollectorNumber == shown?.CollectorNumber)?.ScryfallId;
    }
}

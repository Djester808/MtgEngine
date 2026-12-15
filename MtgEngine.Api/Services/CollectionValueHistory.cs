using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public interface ICollectionValueHistoryService
{
    /// <summary>
    /// The owner's daily value series for one collection, oldest first, covering the last
    /// <paramref name="days"/> days including today. Throws <see cref="ResourceNotFoundException"/>
    /// for a collection the caller does not own, a deck, or a deleted collection.
    /// </summary>
    Task<CollectionValuePointDto[]> GetHistoryAsync(Guid collectionId, string userId, int days, CancellationToken ct);
}

/// <summary>
/// Reads the daily snapshots that <see cref="CollectionValueSnapshotWorker"/> records. A day the
/// worker did not run has no point; the chart draws the line across the gap.
/// </summary>
public sealed class CollectionValueHistoryService(MtgEngineDbContext db, TimeProvider clock) : ICollectionValueHistoryService
{
    /// <summary>The longest window served, and how long snapshots are kept.</summary>
    public const int MaxDays = 365;

    public async Task<CollectionValuePointDto[]> GetHistoryAsync(Guid collectionId, string userId, int days, CancellationToken ct)
    {
        // A wishlist is wanted, not owned, so it has no value (#119), the same as a deck.
        if (!await db.Collections.AsNoTracking().AnyAsync(c => c.Id == collectionId && c.UserId == userId && !c.IsDeck
            && c.Kind != CollectionKinds.Wishlist, ct))
            throw new ResourceNotFoundException("Collection not found");

        var from = clock.GetUtcNow().UtcDateTime.Date.AddDays(1 - Math.Clamp(days, 1, MaxDays));
        return await db.CollectionValueSnapshots
            .AsNoTracking()
            .Where(s => s.CollectionId == collectionId && s.CapturedAt >= from)
            .OrderBy(s => s.CapturedAt)
            .Select(s => new CollectionValuePointDto(s.CapturedAt, s.ValueUsd, s.PricedCopies))
            .ToArrayAsync(ct);
    }
}

/// <summary>
/// Records once a day what every collection is worth, so the owner can chart its value over
/// time (#118). The value is the one the collection header shows: each copy at its own
/// finish's USD price (<see cref="CollectionReadSummary"/>), unpriced copies left out. Decks
/// are not valued. Snapshots older than <see cref="CollectionValueHistoryService.MaxDays"/>
/// are deleted in the same pass.
/// </summary>
public sealed class CollectionValueSnapshotWorker(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<CollectionValueSnapshotWorker> logger) : BackgroundService
{
    /// <summary>Bulk prices refresh daily; checking more often only fills a missed day sooner after a restart.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>Lets the bulk catalog finish its startup load, so the first pass values cards from it.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, clock, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var added = await SnapshotAsync(stoppingToken).ConfigureAwait(false);
                    if (added > 0)
                        logger.LogInformation("Collection value snapshot: recorded {Count} collections", added);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "CollectionValueSnapshotWorker: snapshot pass failed");
                }
                await Task.Delay(Interval, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // App shutting down.
        }
    }

    /// <summary>
    /// One idempotent pass: today's row is added only for collections that have none yet, so a
    /// restart or the six-hour cadence never records a day twice. Each collection is saved on its
    /// own and a failure skips only that one (logged, retried next pass). Returns the rows added.
    /// </summary>
    internal async Task<int> SnapshotAsync(CancellationToken ct)
    {
        var today = clock.GetUtcNow().UtcDateTime.Date;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<ICollectionReader>();

        var captured = (await db.CollectionValueSnapshots
                .Where(s => s.CapturedAt == today)
                .Select(s => s.CollectionId)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var due = await db.Collections
            .AsNoTracking()
            .Where(c => !c.IsDeck && c.Kind != CollectionKinds.Wishlist)
            .Select(c => new { c.Id, c.UserId })
            .ToListAsync(ct).ConfigureAwait(false);

        var pending = due.Where(c => !captured.Contains(c.Id)).ToList();
        var added = 0;
        var failed = 0;
        var gone = 0;
        foreach (var collection in pending)
        {
            try
            {
                var detail = await reader.GetCollectionAsync(collection.Id, collection.UserId, ct).ConfigureAwait(false);
                if (detail is null)
                {
                    gone++;
                    continue;
                }
                var (valuation, _) = CollectionReadSummary.Build(detail.Cards);
                db.CollectionValueSnapshots.Add(new CollectionValueSnapshot
                {
                    CollectionId = collection.Id,
                    CapturedAt = today,
                    ValueUsd = Math.Round(valuation.Value, 2, MidpointRounding.AwayFromZero),
                    PricedCopies = valuation.Priced,
                });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                added++;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // One collection (deleted mid-pass, or a failed read) must not cost the others their
                // day. It has no row, so the next pass retries it, and it is not counted as recorded.
                db.ChangeTracker.Clear();
                failed++;
                logger.LogWarning(exception, "Collection value snapshot: skipped collection {CollectionId}", collection.Id);
            }
        }

        // Every per-collection Warning alone would hide a total outage from an alert keyed on Error.
        // A collection deleted mid-pass reads as gone and is not a failure, so it is left out of the comparison.
        if (failed > 0 && failed == pending.Count - gone)
            logger.LogError("Collection value snapshot: all {Count} due collections failed", failed);

        await db.CollectionValueSnapshots
            .IgnoreQueryFilters()
            .Where(s => s.CapturedAt <= today.AddDays(-CollectionValueHistoryService.MaxDays))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return added;
    }
}

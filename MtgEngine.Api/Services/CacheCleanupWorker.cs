using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Services;

/// <summary>
/// Periodically prunes the persistent AI caches so they don't grow without bound.
/// </summary>
/// <remarks>
/// <see cref="AiCacheService"/> treats entries past its read TTL (14 days) as misses but
/// never deletes them, and every <c>ModelVersion</c> bump orphans the whole previous
/// generation. <see cref="ISynergyService"/> only ever inserts scored rows. Left alone,
/// both tables grow monotonically on SQLite with no reclamation. This sweep deletes rows
/// old enough that they can no longer be served.
/// </remarks>
public sealed class CacheCleanupWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<CacheCleanupWorker> _logger;

    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    /// <summary>Well past the 14-day read TTL — anything older is expired or version-orphaned.</summary>
    private static readonly TimeSpan AiCacheRetention = TimeSpan.FromDays(30);

    /// <summary>Synergy scores are pricier to regenerate, so they are kept longer.</summary>
    private static readonly TimeSpan SynergyRetention = TimeSpan.FromDays(60);

    /// <summary>
    /// Price history is the product, not a cache — keep five years (the largest window
    /// the history endpoint serves), then let it go.
    /// </summary>
    private static readonly TimeSpan PriceSnapshotRetention = TimeSpan.FromDays(PriceHistoryService.MaxDays);

    public CacheCleanupWorker(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<CacheCleanupWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = await SweepAsync(stoppingToken);
            try
            {
                await Task.Delay(delay, _clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<TimeSpan> SweepAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();

            var now = _clock.GetUtcNow().UtcDateTime;
            await PruneAccountsAsync(db, now, ct);
            await PruneDeckHistoryAsync(db, now, ct);
            var aiCutoff = now - AiCacheRetention;
            var synergyCutoff = now - SynergyRetention;

            var aiRemoved = await db.AiResponseCache
                .Where(c => c.CreatedAt < aiCutoff)
                .ExecuteDeleteAsync(ct);
            var synergyRemoved = await db.CardSynergyScores
                .Where(c => c.CreatedAt < synergyCutoff)
                .ExecuteDeleteAsync(ct);
            var snapshotCutoff = now - PriceSnapshotRetention;
            var snapshotsRemoved = await db.CardPriceSnapshots
                .Where(s => s.CapturedAt < snapshotCutoff)
                .ExecuteDeleteAsync(ct);

            if (aiRemoved > 0 || synergyRemoved > 0 || snapshotsRemoved > 0)
                _logger.LogInformation(
                    "Cache cleanup: removed {Ai} AI cache rows, {Synergy} synergy rows and {Snapshots} price snapshots",
                    aiRemoved, synergyRemoved, snapshotsRemoved);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // App shutting down — expected.
        }
        catch (Exception ex)
        {
            try
            { _logger.LogError(ex, "CacheCleanupWorker: sweep failed"); }
            catch { /* logger may be disposed during shutdown */ }
            return RetryInterval;
        }
        return Interval;
    }
    internal static Task<int> PruneDeckHistoryAsync(MtgEngineDbContext db, DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM DeckHistory WHERE CreatedAt < {now.AddDays(-90)} OR Id IN (
                SELECT Id FROM (SELECT Id, row_number() OVER (PARTITION BY DeckId ORDER BY Id DESC) AS rank FROM DeckHistory)
                WHERE rank > {DeckHistory.EntryLimit})
            """, ct);

    internal static async Task PruneAccountsAsync(MtgEngineDbContext db, DateTime now, CancellationToken ct)
    {
        // Revoked refresh hashes remain until expiry so reuse still revokes the family.
        await db.AccountSessions.Where(session => session.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.AccountCodes.Where(code => code.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        // A seat token past its twelve hours can neither file nor be revoked into meaning
        // anything, spent or not.
        await db.LifeSeatTokens.Where(seat => seat.ExpiresAt <= now).ExecuteDeleteAsync(ct);
    }
}

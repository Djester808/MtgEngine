using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>
/// Fills the days <see cref="PriceSnapshotWorker"/> could not record (#765): the 90 days before a
/// printing was first owned, and days the server was off. Past prices come from MTGJSON; a day that
/// is already stored is never changed. Then it fills the collection values those days were missing.
/// </summary>
/// <remarks>
/// A pass with nothing to fill reads the database and stops. One file holds every printing, so new
/// cards are read from the copy on disk, however many there are, and the source is asked for a newer
/// one at most every <see cref="RecheckAfter"/>. Any failure is logged and tried again later.
/// </remarks>
public sealed class PriceBackfillWorker(
    IServiceScopeFactory scopes, TimeProvider clock, IOptions<PriceBackfillOptions> options,
    ILogger<PriceBackfillWorker> logger) : BackgroundService
{
    /// <summary>How soon after a card is added its past prices are looked up, at most.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>Lets the card catalogue load first, and the daily recorder have its turn.</summary>
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);

    /// <summary>The source rebuilds its files once a day and lets caches keep them for 16 hours.</summary>
    internal static readonly TimeSpan RecheckAfter = TimeSpan.FromHours(16);

    internal static readonly TimeSpan WaitAfterFailure = TimeSpan.FromHours(1);

    /// <summary>A pass that takes longer (a stalled download) is given up.</summary>
    internal static readonly TimeSpan PassTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The source goes back this many days from the day it was built.</summary>
    internal const int HistoryDays = 90;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
            return;
        try
        {
            await Task.Delay(StartupDelay, clock, stoppingToken).ConfigureAwait(false);
            while (true)
            {
                var wait = Interval;
                try
                {
                    using var timeout = new CancellationTokenSource(PassTimeout, clock);
                    using var pass = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timeout.Token);
                    await BackfillAsync(pass.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Price backfill failed; trying again in {Wait}", WaitAfterFailure);
                    wait = WaitAfterFailure;
                }
                await Task.Delay(wait, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // App shutting down.
        }
    }

    /// <summary>One pass; running it again adds nothing. Returns how many printing-days it filled.</summary>
    internal async Task<int> BackfillAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // Today belongs to the daily recorder.
        var yesterday = now.Date.AddDays(-1);
        var from = now.Date.AddDays(-HistoryDays);
        using var scope = scopes.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<MtgjsonFiles>();
        var gaps = scope.ServiceProvider.GetRequiredService<PriceGaps>();

        var progress = await gaps.LoadProgressAsync(files.Folder, ct).ConfigureAwait(false);
        var owned = await gaps.OwnedPrintingsAsync(from, ct).ConfigureAwait(false);
        var due = await gaps.FindAsync(owned, progress, from, yesterday, ct).ConfigureAwait(false);
        if (due.Count > 0 && (now - progress.CheckedAt >= RecheckAfter || files.PricesTag is null))
        {
            await files.RefreshAsync(ct).ConfigureAwait(false);
            progress.CheckedAt = now;
        }
        // The copy on disk was already read for a printing covered through the day it was built.
        // Reading it again adds nothing, since a stored day is never written twice; this saves the read.
        if (files.PricesTag == progress.ReadTag)
            due.RemoveWhere(id => progress.CoveredThrough.TryGetValue(id, out var covered) && covered >= Earlier(progress.ReadBuilt, yesterday));

        var added = 0;
        if (due.Count > 0)
        {
            var tag = files.PricesTag;
            (var built, added, var addedId) = await scope.ServiceProvider.GetRequiredService<PriceHistoryImport>()
                .FillAsync(due, from, yesterday, ct).ConfigureAwait(false);
            progress.ImportedSnapshotId = addedId ?? progress.ImportedSnapshotId;
            foreach (var id in due)
                progress.CoveredThrough[id] = Earlier(built, yesterday);
            (progress.ReadTag, progress.ReadBuilt, progress.ValuesDue) = (tag, built, true);
            logger.LogInformation("Price backfill: {Days} days of prices added for {Printings} printings", added, due.Count);
        }
        progress.CoveredThrough = progress.CoveredThrough.Where(c => owned.Contains(c.Key)).ToDictionary();
        await gaps.SaveProgressAsync(progress, files.Folder, ct).ConfigureAwait(false);

        // Saved in between, so a collection that fails is tried again without reading the file again.
        // Today's first price for a card missing from the file can rule out an understated value.
        if ((progress.ValuesDue || progress.LastValueRun != now.Date)
            && (await gaps.RecordedDaysAsync(now.Date, now.Date, ct).ConfigureAwait(false)).Count > 0)
        {
            var days = await gaps.ValueDaysAsync(from, yesterday, progress.ReadBuilt, ct).ConfigureAwait(false);
            var values = await scope.ServiceProvider.GetRequiredService<CollectionValueBackfill>()
                .FillAsync(days, ct).ConfigureAwait(false);
            progress.ValuesDue = false;
            progress.LastValueRun = now.Date;
            await gaps.SaveProgressAsync(progress, files.Folder, ct).ConfigureAwait(false);
            logger.LogInformation("Price backfill: {Values} days of collection values added", values);
        }
        return added;
    }

    // mutation-gate equivalent `a <= b`: equal days give the same day either way
    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;
}

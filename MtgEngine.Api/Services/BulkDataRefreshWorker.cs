namespace MtgEngine.Api.Services;

/// <summary>
/// Hosted service that keeps Scryfall bulk-data files fresh.
/// On startup: downloads files if missing or stale, then builds in-memory indexes.
/// Daily: re-checks Scryfall for updated files (they publish daily around 09:00 UTC).
/// After a load that did not read both files in full, Scryfall is checked again after 1, 2, 4, 8, 16 and then every 30 minutes.
/// </summary>
public sealed class BulkDataRefreshWorker : BackgroundService
{
    private readonly BulkDataService _bulkData;
    private readonly ILogger<BulkDataRefreshWorker> _logger;
    private readonly TimeProvider _clock;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    public BulkDataRefreshWorker(BulkDataService bulkData, ILogger<BulkDataRefreshWorker> logger, TimeProvider clock)
    {
        _bulkData = bulkData;
        _logger = logger;
        _clock = clock;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial load/download on startup — runs in background so app starts immediately
        await RunRefresh(isStartup: true, stoppingToken);

        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            failures = _bulkData.NeedsRetry ? failures + 1 : 0;
            try
            {
                await Task.Delay(failures == 0 ? CheckInterval : RetryDelay(failures), _clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await RunRefresh(isStartup: false, stoppingToken);
        }
    }

    /// <summary>One minute, doubling with each failure in a row, up to half an hour.</summary>
    private static TimeSpan RetryDelay(int failures) =>
        TimeSpan.FromMinutes(Math.Min(30, 1 << Math.Min(failures - 1, 5)));

    private async Task RunRefresh(bool isStartup, CancellationToken ct)
    {
        try
        {
            if (isStartup)
                _logger.LogInformation("BulkDataRefreshWorker: startup refresh");
            else
                _logger.LogInformation("BulkDataRefreshWorker: scheduled refresh");

            await _bulkData.RefreshAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // App shutting down — expected
        }
        catch (Exception ex)
        {
            try
            { _logger.LogError(ex, "BulkDataRefreshWorker: refresh failed"); }
            catch { /* EventLog may be disposed during host shutdown; swallow to keep worker alive */ }
        }
    }
}

using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// Records one price snapshot per day for every printing that appears in a collection,
/// building the history behind the modal's price chart. Scryfall publishes only current
/// prices, so this records today; <see cref="PriceBackfillWorker"/> fills the days before.
/// Scope is deliberately collection-only: snapshotting the whole 250k-printing corpus
/// would add ~90M rows a year; owned printings keep the table bounded by what users
/// actually track.
/// </summary>
public sealed class PriceSnapshotWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICardLookup _cards;
    private readonly ILogger<PriceSnapshotWorker> _logger;

    /// <summary>Bulk prices refresh daily; checking more often only fills gaps sooner after restarts.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>Lets BulkDataService finish its startup load so snapshots read bulk prices, not API fallbacks.</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    public PriceSnapshotWorker(
        IServiceScopeFactory scopeFactory,
        ICardLookup cards,
        ILogger<PriceSnapshotWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _cards = cards;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var added = await SnapshotAsync(stoppingToken);
                    if (added > 0)
                        _logger.LogInformation("Price snapshot: recorded {Count} printings", added);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "PriceSnapshotWorker: snapshot pass failed");
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // App shutting down — expected.
        }
    }

    /// <summary>
    /// One idempotent pass: today's row is inserted only for printings that don't have
    /// one yet, so restarts and the 6h cadence never duplicate a day.
    /// </summary>
    internal async Task<int> SnapshotAsync(CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();

        var pinned = await db.CollectionCards
            .Where(c => c.ScryfallId != null)
            .Select(c => c.ScryfallId!)
            .Distinct()
            .ToListAsync(ct);
        var unpinnedOracles = await db.CollectionCards
            .Where(c => c.ScryfallId == null)
            .Select(c => c.OracleId)
            .Distinct()
            .ToListAsync(ct);

        // A row with no pin is shown and valued on one printing, and a card window may chart the
        // first (usual) one, so both keep a line.
        var ids = new HashSet<string>(pinned, StringComparer.OrdinalIgnoreCase);
        foreach (var oracleId in unpinnedOracles)
        {
            ct.ThrowIfCancellationRequested();
            var printings = await _cards.TryGetPrintingsAsync(oracleId, ct);
            if (printings is { Length: > 0 })
                ids.Add(printings[0].ScryfallId);
            if (await _cards.ShownPrintingAsync(oracleId, printings ?? [], ct) is { } shown)
                ids.Add(shown);
        }

        var alreadyCaptured = (await db.CardPriceSnapshots
                .Where(s => s.CapturedAt == today)
                .Select(s => s.ScryfallId)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = new List<CardPriceSnapshot>();
        foreach (var scryfallId in ids)
        {
            if (alreadyCaptured.Contains(scryfallId))
                continue;
            ct.ThrowIfCancellationRequested();

            var def = await _cards.GetByScryfallIdAsync(scryfallId, ct);
            var prices = def?.Prices;
            if (prices is null || prices == CardPrices.None)
                continue;

            rows.Add(new CardPriceSnapshot
            {
                ScryfallId = scryfallId,
                CapturedAt = today,
                Usd = prices.Usd,
                UsdFoil = prices.UsdFoil,
                UsdEtched = prices.UsdEtched,
                Eur = prices.Eur,
                EurFoil = prices.EurFoil,
                Tix = prices.Tix,
            });
        }

        if (rows.Count == 0)
            return 0;

        // A pass that runs past midnight can meet the backfill on what is by then yesterday;
        // the day keeps the row that got there first.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var added = await PriceSnapshotStore.InsertMissingAsync(db, rows, ct);
        await transaction.CommitAsync(ct);
        return added;
    }
}

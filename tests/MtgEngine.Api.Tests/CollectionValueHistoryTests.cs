using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The daily collection value series (#118): the worker values each collection the way its
/// header does, once a day, and keeps a year; the read serves the owner a capped window. Real
/// in-memory SQLite, so the unique index, the query filter and the cascade behave as in production.
/// </summary>
public sealed class CollectionValueHistoryTests : IDisposable
{
    private const string Owner = "owner-1";
    private const string Priced = "00000000-0000-0000-0000-00000000000a";
    private const string Unpriced = "00000000-0000-0000-0000-00000000000b";

    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly ServiceProvider _provider;
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 14, 18, 30, 0, TimeSpan.Zero));

    public CollectionValueHistoryTests()
    {
        _conn.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();

        // The worker opens its own scope per pass; give it the services the collection reader needs.
        var services = new ServiceCollection();
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(_conn));
        services.AddSingleton<ICardLookup>(new Catalog());
        services.AddScoped<ICardHistoryService, CardHistoryService>();
        services.AddScoped<ICollectionReader, CollectionService>();
        _provider = services.BuildServiceProvider();
    }

    private static DateTime Today => new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>One priced printing (every finish has a USD price) and one with no prices at all.</summary>
    private sealed class Catalog : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition
            {
                OracleId = oracleId,
                Name = oracleId == Priced ? "Weather the Storm" : "Unpriced",
                Prices = oracleId == Priced ? new CardPrices { Usd = 1.27m, UsdFoil = 2.48m, UsdEtched = 2.72m } : CardPrices.None,
            });
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private CollectionValueSnapshotWorker Worker() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<CollectionValueSnapshotWorker>.Instance);

    private CollectionValueHistoryService History() => new(_db, _clock);

    private async Task<Collection> SeedAsync(string owner = Owner, bool isDeck = false, DateTime? deletedAt = null)
    {
        var collection = new Collection(owner, "Binder", isDeck: isDeck) { DeletedAt = deletedAt };
        _db.Collections.Add(collection);
        _db.CollectionCards.Add(new CollectionCard(collection.Id, Priced, null) { Quantity = 2, QuantityFoil = 1, QuantityEtched = 3 });
        _db.CollectionCards.Add(new CollectionCard(collection.Id, Unpriced, null) { Quantity = 4 });
        await _db.SaveChangesAsync();
        return collection;
    }

    private async Task<List<CollectionValueSnapshot>> SnapshotsAsync() =>
        await _db.CollectionValueSnapshots.IgnoreQueryFilters().AsNoTracking().OrderBy(s => s.CapturedAt).ToListAsync();

    private async Task SeedSnapshotsAsync(Guid collectionId, params int[] daysAgo)
    {
        foreach (var days in daysAgo)
            _db.CollectionValueSnapshots.Add(new CollectionValueSnapshot { CollectionId = collectionId, CapturedAt = Today.AddDays(-days), ValueUsd = 100 + days });
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task WorkerValuesEachCopyAtItsOwnFinishAndCountsOnlyPricedCopies()
    {
        var binder = await SeedAsync();

        Assert.Equal(1, await Worker().SnapshotAsync(default));

        var row = Assert.Single(await SnapshotsAsync());
        Assert.Equal(binder.Id, row.CollectionId);
        Assert.Equal(Today, row.CapturedAt);
        Assert.Equal(13.18m, row.ValueUsd); // 2 x 1.27 + 1 x 2.48 + 3 x 2.72; the four unpriced copies add nothing
        Assert.Equal(6, row.PricedCopies);
    }

    [Fact]
    public async Task WorkerRecordsOneRowPerDayWhateverTheNumberOfPasses()
    {
        await SeedAsync();
        var worker = Worker();

        Assert.Equal(1, await worker.SnapshotAsync(default));
        _clock.Advance(TimeSpan.FromHours(5)); // 23:30, still the same UTC day
        Assert.Equal(0, await worker.SnapshotAsync(default));
        _clock.Advance(TimeSpan.FromHours(1)); // 00:30 the next day
        Assert.Equal(1, await worker.SnapshotAsync(default));

        Assert.Equal([Today, Today.AddDays(1)], (await SnapshotsAsync()).Select(s => s.CapturedAt));
    }

    [Fact]
    public async Task WorkerSkipsDecksAndDeletedCollections()
    {
        await SeedAsync(isDeck: true);
        await SeedAsync(deletedAt: Today.AddDays(-1));

        Assert.Equal(0, await Worker().SnapshotAsync(default));
        Assert.Empty(await SnapshotsAsync());
    }

    [Fact]
    public async Task WorkerDeletesSnapshotsOlderThanTheLongestWindow()
    {
        var binder = await SeedAsync();
        await SeedSnapshotsAsync(binder.Id, 364, 365, 400);

        await Worker().SnapshotAsync(default);

        Assert.Equal([Today.AddDays(-364), Today], (await SnapshotsAsync()).Select(s => s.CapturedAt));
    }

    [Theory]
    [InlineData(30, 29)]
    [InlineData(90, 89)]
    [InlineData(365, 364)]
    public async Task HistoryServesTheRequestedDaysIncludingTodayOldestFirst(int days, int oldest)
    {
        var binder = await SeedAsync();
        await SeedSnapshotsAsync(binder.Id, Enumerable.Range(0, 365).Reverse().ToArray());
        var other = await SeedAsync();
        await SeedSnapshotsAsync(other.Id, 0);

        var points = await History().GetHistoryAsync(binder.Id, Owner, days, default);

        Assert.Equal(days, points.Length);
        Assert.Equal(Today.AddDays(-oldest), points[0].Date);
        Assert.Equal(100 + oldest, points[0].ValueUsd);
        Assert.Equal(Today, points[^1].Date);
        Assert.Equal(points.OrderBy(p => p.Date), points);
    }

    [Fact]
    public async Task HistoryClampsTheWindowToAYear()
    {
        var binder = await SeedAsync();
        await SeedSnapshotsAsync(binder.Id, 0, 364, 365);

        Assert.Equal(2, (await History().GetHistoryAsync(binder.Id, Owner, 5000, default)).Length);
        Assert.Single(await History().GetHistoryAsync(binder.Id, Owner, 0, default));
    }

    [Fact]
    public async Task HistoryOfAStrangersCollectionADeckOrADeletedCollectionIsNotFound()
    {
        var strangers = await SeedAsync(owner: "someone-else");
        var deck = await SeedAsync(isDeck: true);
        var deleted = await SeedAsync(deletedAt: Today);
        await SeedSnapshotsAsync(strangers.Id, 0);
        await SeedSnapshotsAsync(deck.Id, 0);
        await SeedSnapshotsAsync(deleted.Id, 0);

        foreach (var id in new[] { strangers.Id, deck.Id, deleted.Id, Guid.NewGuid() })
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => History().GetHistoryAsync(id, Owner, 30, default));
    }

    [Fact]
    public async Task PurgingACollectionDeletesItsValueSeries()
    {
        var gone = await SeedAsync(deletedAt: Today.AddDays(-40));
        var kept = await SeedAsync();
        await SeedSnapshotsAsync(gone.Id, 41, 50);
        await SeedSnapshotsAsync(kept.Id, 0);

        var purge = new DeletedCollectionPurge(_db, _clock, Options.Create(new DeletedCollectionOptions { RetentionDays = 30 }));
        Assert.Equal(1, await purge.PurgeAsync(default));

        Assert.Equal([kept.Id], (await SnapshotsAsync()).Select(s => s.CollectionId));
    }

    public void Dispose()
    {
        _provider.Dispose();
        _db.Dispose();
        _conn.Dispose();
    }
}

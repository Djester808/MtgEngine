using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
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
    public async Task A_wishlist_is_not_valued_and_has_no_value_history()
    {
        var wishlist = await SeedAsync();
        wishlist.Kind = CollectionKinds.Wishlist;
        var trades = await SeedAsync();
        trades.Kind = CollectionKinds.Trade;
        await _db.SaveChangesAsync();
        await SeedSnapshotsAsync(wishlist.Id, 1);

        Assert.Equal(1, await Worker().SnapshotAsync(default));
        Assert.Equal(trades.Id, (await SnapshotsAsync()).Single(s => s.CapturedAt == Today).CollectionId);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => History().GetHistoryAsync(wishlist.Id, Owner, 30, default));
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

    [Fact]
    public async Task WorkerSkipsACollectionDeletedDuringThePassAndRecordsTheRest()
    {
        var vanished = await SeedAsync();
        var kept = await SeedAsync();
        var log = new ListLogger();
        var services = new ServiceCollection();
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(_conn));
        services.AddSingleton<ICollectionReader>(new VanishingReader(_provider, vanished.Id));
        using var provider = services.BuildServiceProvider();
        var worker = new CollectionValueSnapshotWorker(
            provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(1, await worker.SnapshotAsync(default));

        Assert.Equal([kept.Id], (await SnapshotsAsync()).Select(s => s.CollectionId));
        Assert.Empty(log.Warnings); // a collection that reads as gone is skipped quietly, not as a failure
    }

    /// <summary>The real reader, except one collection reads as gone, as if deleted after the pass listed it.</summary>
    private sealed class VanishingReader(IServiceProvider services, Guid vanished) : ICollectionReader
    {
        public async Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct)
        {
            if (collectionId == vanished)
                return null;
            using var scope = services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICollectionReader>().GetCollectionAsync(collectionId, userId, ct);
        }
    }

    [Fact]
    public async Task WorkerRecordsTheOthersWhenACollectionIsHardDeletedBetweenReadAndSave()
    {
        var doomed = await SeedAsync();
        var first = await SeedAsync();
        var second = await SeedAsync();
        var log = new ListLogger();
        using var provider = DisruptedProvider(doomed.Id, () => _db.Collections.Where(c => c.Id == doomed.Id).ExecuteDeleteAsync());
        var worker = new CollectionValueSnapshotWorker(provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(2, await worker.SnapshotAsync(default));

        Assert.Equal(
            new[] { first.Id, second.Id }.Order(),
            (await SnapshotsAsync()).Select(s => s.CollectionId).Order());
        var warning = Assert.Single(log.Warnings);
        Assert.Contains(doomed.Id.ToString(), warning);
        Assert.Empty(log.Errors); // one collection failed, the pass still recorded the others
    }

    [Fact]
    public async Task WorkerLogsOneErrorWithTheCountWhenEveryDueCollectionFails()
    {
        await SeedAsync();
        await SeedAsync();
        var log = new ListLogger();
        using var provider = DisruptedProvider(Guid.Empty, () => Task.CompletedTask, onRead: () => throw new TimeoutException("db down"));
        var worker = new CollectionValueSnapshotWorker(provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(0, await worker.SnapshotAsync(default));

        Assert.Equal(2, log.Warnings.Count());
        Assert.Equal("Collection value snapshot: all 2 due collections failed", Assert.Single(log.Errors));
        Assert.Empty(await SnapshotsAsync());
    }

    [Fact]
    public async Task WorkerLogsOneErrorWithTheCountWhenEveryRemainingCollectionFailsAndOneIsGone()
    {
        var gone = await SeedAsync();
        await SeedAsync();
        await SeedAsync();
        var log = new ListLogger();
        var services = new ServiceCollection();
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(_conn));
        services.AddSingleton<ICollectionReader>(new GoneOrFailingReader(gone.Id));
        using var provider = services.BuildServiceProvider();
        var worker = new CollectionValueSnapshotWorker(provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(0, await worker.SnapshotAsync(default));

        Assert.Equal(2, log.Warnings.Count());
        Assert.Equal("Collection value snapshot: all 2 due collections failed", Assert.Single(log.Errors));
    }

    /// <summary>One collection reads as gone; every other read fails, as in a database outage.</summary>
    private sealed class GoneOrFailingReader(Guid gone) : ICollectionReader
    {
        public Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct) =>
            collectionId == gone
                ? Task.FromResult<CollectionDetailDto?>(null)
                : throw new TimeoutException("db down");
    }

    [Fact]
    public async Task WorkerLogsNoErrorWhenNothingIsDue()
    {
        var log = new ListLogger();
        var worker = new CollectionValueSnapshotWorker(_provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(0, await worker.SnapshotAsync(default));

        Assert.Empty(log.Errors);
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task WorkerDoesNotRecordACollectionWhoseReadFailedAndTakesItOnTheNextPass()
    {
        var flaky = await SeedAsync();
        var steady = await SeedAsync();
        var failing = true;
        var log = new ListLogger();
        using var provider = DisruptedProvider(flaky.Id, () => failing ? throw new TimeoutException("db busy") : Task.CompletedTask);
        var worker = new CollectionValueSnapshotWorker(provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        Assert.Equal(1, await worker.SnapshotAsync(default));
        Assert.Equal([steady.Id], (await SnapshotsAsync()).Select(s => s.CollectionId));
        Assert.Contains(flaky.Id.ToString(), Assert.Single(log.Warnings));

        failing = false;
        _clock.Advance(TimeSpan.FromHours(5)); // a later pass, 23:30, still the same UTC day
        Assert.Equal(1, await worker.SnapshotAsync(default));
        Assert.Equal(
            new[] { flaky.Id, steady.Id }.Order(),
            (await SnapshotsAsync()).Select(s => s.CollectionId).Order());
    }

    [Fact]
    public async Task WorkerStopsThePassWhenCancelledInsteadOfSkippingEveryCollection()
    {
        await SeedAsync();
        await SeedAsync();
        using var cts = new CancellationTokenSource();
        var log = new ListLogger();
        using var provider = DisruptedProvider(Guid.Empty, () => Task.CompletedTask, onRead: cts.Cancel);
        var worker = new CollectionValueSnapshotWorker(provider.GetRequiredService<IServiceScopeFactory>(), _clock, log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.SnapshotAsync(cts.Token));

        Assert.Empty(log.Warnings);
        Assert.Empty(await SnapshotsAsync());
    }

    private ServiceProvider DisruptedProvider(Guid target, Func<Task> disrupt, Action? onRead = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(_conn));
        services.AddSingleton<ICollectionReader>(new DisruptedReader(_provider, target, disrupt, onRead));
        return services.BuildServiceProvider();
    }

    /// <summary>The real reader, then something goes wrong for one collection before the worker saves it.</summary>
    private sealed class DisruptedReader(IServiceProvider services, Guid target, Func<Task> disrupt, Action? onRead) : ICollectionReader
    {
        public async Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct)
        {
            using var scope = services.CreateScope();
            var detail = await scope.ServiceProvider.GetRequiredService<ICollectionReader>().GetCollectionAsync(collectionId, userId, ct);
            onRead?.Invoke();
            if (collectionId == target)
                await disrupt();
            return detail;
        }
    }

    [Fact]
    public void WorkerClockOnlySignalsATimerOnceItCanBeAdvanced()
    {
        var time = new RegistrationProbe();
        var clock = new TimerCountingClock(time);
        var delay = TimeSpan.FromMinutes(2);
        var fired = false;
        time.BeforeRegistration = () => Assert.Equal(0, clock.Timers);

        using var timer = clock.CreateTimer(_ => fired = true, null, delay, Timeout.InfiniteTimeSpan);
        Assert.Equal(1, clock.Timers);
        time.Advance(delay);
        Assert.True(fired);
    }

    private sealed class RegistrationProbe : FakeTimeProvider
    {
        public Action? BeforeRegistration { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            BeforeRegistration?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task WorkerLoopRecordsEachDayOnceAndStopsWhenTheHostStops()
    {
        await SeedAsync();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 0, 30, 0, TimeSpan.Zero));
        var clock = new TimerCountingClock(time);
        var log = new ListLogger();
        using var worker = new CollectionValueSnapshotWorker(_provider.GetRequiredService<IServiceScopeFactory>(), clock, log);

        await worker.StartAsync(default);
        await clock.WaitForTimersAsync(1); // the startup delay
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, clock.Timers);
        Assert.Empty(await SnapshotsAsync());

        time.Advance(TimeSpan.FromMinutes(1)); // 00:32: the first pass, then a six-hour wait
        await clock.WaitForTimersAsync(2);
        Assert.Equal([Today], (await SnapshotsAsync()).Select(s => s.CapturedAt));

        for (var timers = 3; timers <= 5; timers++) // 06:32, 12:32, 18:32: the same UTC day again
        {
            time.Advance(TimeSpan.FromHours(6));
            await clock.WaitForTimersAsync(timers);
        }
        Assert.Equal([Today], (await SnapshotsAsync()).Select(s => s.CapturedAt));

        time.Advance(TimeSpan.FromHours(6)); // 00:32 the next day
        await clock.WaitForTimersAsync(6);
        Assert.Equal([Today, Today.AddDays(1)], (await SnapshotsAsync()).Select(s => s.CapturedAt));
        Assert.Equal(
            ["Collection value snapshot: recorded 1 collections", "Collection value snapshot: recorded 1 collections"],
            log.Information);

        await worker.StopAsync(default);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(6, clock.Timers); // no pass after the host stopped
        Assert.Equal(2, (await SnapshotsAsync()).Count);
    }

    /// <summary>
    /// Counts the timers the worker asks for. Each pass ends by starting a six-hour delay, so a
    /// new timer is the signal that the pass before it finished.
    /// </summary>
    private sealed class TimerCountingClock(FakeTimeProvider time) : TimeProvider
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = time.CreateTimer(callback, state, dueTime, period);
            // The test can advance fake time as soon as it sees this count.
            Interlocked.Increment(ref _timers);
            return timer;
        }

        public async Task WaitForTimersAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Timers < count)
            {
                Assert.True(DateTime.UtcNow < deadline, $"The worker asked for {Timers} timers, expected {count}");
                await Task.Delay(10);
            }
        }
    }

    private sealed class ListLogger : ILogger<CollectionValueSnapshotWorker>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IEnumerable<string> Information
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
            }
        }

        public IEnumerable<string> Warnings
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
            }
        }

        public IEnumerable<string> Errors
        {
            get
            {
                lock (_entries)
                    return _entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception)));
        }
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

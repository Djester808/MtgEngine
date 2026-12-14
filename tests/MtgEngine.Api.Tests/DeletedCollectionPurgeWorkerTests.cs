using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Issue #27: the hourly worker that purges collections hidden longer than the retention
/// window. Driven by a manual clock, so an hour passes on <see cref="ManualClock.Advance"/>.
/// </summary>
public sealed class DeletedCollectionPurgeWorkerTests : IDisposable
{
    private readonly string _database = $"Data Source=purge-worker-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection _keepAlive;
    private readonly ManualClock _clock = new();

    public DeletedCollectionPurgeWorkerTests()
    {
        _keepAlive = new SqliteConnection(_database);
        _keepAlive.Open();
        using var db = Context();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _keepAlive.Dispose();

    private MtgEngineDbContext Context() =>
        new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_database).Options);

    private Guid AddDeleted(string name)
    {
        using var db = Context();
        var collection = new Collection("owner", name) { DeletedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-31) };
        db.Collections.Add(collection);
        db.SaveChanges();
        return collection.Id;
    }

    private bool Exists(Guid id)
    {
        using var db = Context();
        return db.Collections.IgnoreQueryFilters().Any(c => c.Id == id);
    }

    [Fact]
    public async Task PurgesOnTheHourAndTriesAgainTheNextHourAfterAFailure()
    {
        var first = AddDeleted("first");
        var resolutions = 0;
        var services = new ServiceCollection()
            .AddScoped(_ => Context())
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton(Options.Create(new DeletedCollectionOptions()))
            // The second tick fails to build the purge, as a broken database would.
            .AddScoped(sp => ++resolutions == 2
                ? throw new InvalidOperationException("database unavailable")
                : new DeletedCollectionPurge(sp.GetRequiredService<MtgEngineDbContext>(), _clock, sp.GetRequiredService<IOptions<DeletedCollectionOptions>>()))
            .BuildServiceProvider();
        var log = new WarningCounter();
        using var worker = new DeletedCollectionPurgeWorker(services.GetRequiredService<IServiceScopeFactory>(), _clock, log);
        await worker.StartAsync(default);
        // ExecuteAsync starts on a background thread; move time only once its timer exists.
        await Until(() => _clock.HasTimers);

        _clock.Advance(TimeSpan.FromMinutes(59));
        await Task.Delay(200);
        Assert.True(Exists(first));
        Assert.Equal(0, resolutions);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Until(() => !Exists(first));

        var second = AddDeleted("second");
        _clock.Advance(TimeSpan.FromHours(1));
        await Until(() => log.Warnings == 1);
        Assert.True(Exists(second));

        _clock.Advance(TimeSpan.FromHours(1));
        await Until(() => !Exists(second));
        Assert.Equal(1, log.Warnings);

        await worker.StopAsync(default);
    }

    /// <summary>Waits, clock-bound, for work the worker's tick scheduled.</summary>
    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "The worker did not finish its tick in time.");
            await Task.Delay(20);
        }
    }

    private sealed class WarningCounter : ILogger<DeletedCollectionPurgeWorker>
    {
        private int _warnings;
        public int Warnings => Volatile.Read(ref _warnings);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Interlocked.Increment(ref _warnings);
        }
    }

    /// <summary>A clock whose timers fire only when <see cref="Advance"/> moves time past them.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        public bool HasTimers
        {
            get
            {
                lock (_gate)
                    return _timers.Any(t => t.Due is not null);
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
                _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _now += by;
                due = [.. _timers.Where(t => t.Due is { } at && at <= _now)];
            }
            foreach (var timer in due)
                timer.Fire();
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; private set; }
            private TimeSpan _period = Timeout.InfiniteTimeSpan;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate)
                {
                    _period = period;
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                }
                return true;
            }

            public void Fire()
            {
                lock (clock._gate)
                    Due = _period == Timeout.InfiniteTimeSpan ? null : Due + _period;
                callback(state);
            }

            public void Dispose()
            {
                lock (clock._gate)
                    clock._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

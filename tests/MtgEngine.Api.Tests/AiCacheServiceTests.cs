using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Covers the caching contract the AI services rely on: identical inputs must not
/// re-hit the API, and a model/prompt revision must invalidate everything stale.
/// </summary>
public sealed class AiCacheServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly MtgEngineDbContext _db;
    private readonly MtgEngineDbContext _otherDb;
    private readonly AiCacheFlights _flights = new();
    private readonly AiCacheService _sut;
    private readonly AiCacheService _other;

    public AiCacheServiceTests()
    {
        // Real SQLite (in-memory) rather than the InMemory provider, so unique
        // indexes and column constraints behave as they will in production.
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();

        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_conn)
            .Options;

        _db = new MtgEngineDbContext(options);
        _db.Database.EnsureCreated();

        _otherDb = new MtgEngineDbContext(options);
        _sut = new AiCacheService(_db, NullLogger<AiCacheService>.Instance, _flights);
        _other = new AiCacheService(_otherDb, NullLogger<AiCacheService>.Instance, _flights);
    }

    private sealed record Payload(string Value, int Number);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Hold
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _entered.Task.WaitAsync(Timeout);

        public async Task PauseAsync(CancellationToken ct = default)
        {
            _entered.SetResult();
            await _release.Task.WaitAsync(Timeout, ct);
        }

        public void Release() => _release.SetResult();
    }

    // A broken implementation may finish the second call independently. Let the assertions
    // below report its extra call or wrong result instead of timing out in that case.
    private static async Task WaitForWaiterAsync(AiCacheFlights flights, Task newest, int waiting = 1)
    {
        using var limit = new CancellationTokenSource(Timeout);
        while (flights.WaitingCount < waiting && !newest.IsCompleted)
        {
            limit.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Equal_misses_share_one_answer_and_one_stored_row_even_when_expired(bool expired)
    {
        if (expired)
            await SeedExpiredAsync();

        var hold = new Hold();
        int calls = 0;
        async Task<Payload> BuildAsync()
        {
            if (Interlocked.Increment(ref calls) == 1)
                await hold.PauseAsync();
            return new Payload("fresh", 2);
        }

        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await hold.Started;
        var second = _other.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await WaitForWaiterAsync(_flights, second);
        hold.Release();

        var answers = await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(1, calls);
        Assert.Equal(new Payload("fresh", 2), answers[0]);
        Assert.Same(answers[0], answers[1]);
        var row = Assert.Single(await _db.AiResponseCache.AsNoTracking().ToArrayAsync());
        Assert.Equal(answers[0], JsonSerializer.Deserialize<Payload>(row.PayloadJson, AnthropicResponse.JsonOptions));
        Assert.Empty(_otherDb.ChangeTracker.Entries<AiResponseCache>());
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task A_stored_answer_with_an_old_picture_address_is_served_with_the_new_one_and_not_asked_again()
    {
        const string path = "/front/0/0/00037840-6089-42ec-8c5c-281f9f474504";
        await _sut.GetOrCreateAsync("kind", "v1", ["a"], () => Task.FromResult(
            new Payload("https://cards.scryfall.io/normal" + path + ".jpg?1562", 1)));
        // The answer comes from the row: the first context kept nothing of it.
        var served = await _other.GetOrCreateAsync<Payload>("kind", "v1", ["a"], () => throw new InvalidOperationException("Asked again."));

        Assert.Equal(new Payload("https://cards.scryfall.io/grid" + path + ".webp?1562", 1), served);
    }

    private async Task SeedExpiredAsync()
    {
        await _sut.GetOrCreateAsync("kind", "v1", ["a"], () => Task.FromResult(new Payload("old", 1)));
        var row = await _db.AiResponseCache.SingleAsync();
        row.CreatedAt = DateTime.UtcNow.AddDays(-30);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    // Simulate a winner that finished after the first SELECT but before the new owner rechecks.
    private sealed class RefreshBeforeRecheck(MtgEngineDbContext writer) : DbCommandInterceptor
    {
        private int _reads;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (++_reads == 2)
            {
                var row = await writer.AiResponseCache.SingleAsync(cancellationToken);
                row.CreatedAt = DateTime.UtcNow;
                row.PayloadJson = JsonSerializer.Serialize(new Payload("winner", 2), AnthropicResponse.JsonOptions);
                await writer.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Refresh_between_reads_supersedes_the_expired_row_without_another_build()
    {
        await SeedExpiredAsync();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_conn)
            .AddInterceptors(new RefreshBeforeRecheck(_db))
            .Options;
        await using var reader = new MtgEngineDbContext(options);
        var cache = new AiCacheService(reader, NullLogger<AiCacheService>.Instance, _flights);

        var answer = await cache.GetOrCreateAsync<Payload>(
            "kind",
            "v1",
            ["a"],
            () => throw new InvalidOperationException("The winner already paid."));

        Assert.Equal(new Payload("winner", 2), answer);
        Assert.Equal(0, _flights.Count);
    }

    private sealed class HeldRecorder(Hold hold) : IAnthropicClient
    {
        public AiFakes.Recorder Model { get; } = new();

        public async Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            var response = await Model.SendAsync(request, ct);
            if (Model.Requests.Count == 1)
                await hold.PauseAsync(ct);
            return response;
        }

        public Task<string> StreamTextAsync(
            AnthropicRequest request,
            Func<string, Task> onText,
            Func<int, Task>? onThinking = null,
            CancellationToken ct = default) => SendAsync(request, ct);
    }

    [Fact]
    public async Task Equal_suggestions_pay_for_one_reason_pass_and_one_judge_pass()
    {
        var hold = new Hold();
        var client = new HeldRecorder(hold);
        var owner = AiFakes.Suggestions(client, _sut, TestModels.Options);
        var waiter = AiFakes.Suggestions(client, _other, TestModels.Options);

        var first = owner.GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });
        await hold.Started;
        var second = waiter.GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });
        await WaitForWaiterAsync(_flights, second);
        hold.Release();

        var answers = await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(["suggestions", "suggestions (doctrine)"], client.Model.Requests.Select(r => r.Operation));
        Assert.Same(answers[0], answers[1]);
        var pick = Assert.Single(answers[0].TopSynergy);
        Assert.Equal(("Pick", 80, "Draws."), (pick.Name, pick.Score, pick.Reason));
        Assert.Equal("suggestions", await _db.AiResponseCache.Select(r => r.Kind).SingleAsync());
        Assert.Equal(0, _flights.Count);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("cards")]
    public async Task Streaming_owner_whose_writes_fail_still_gives_the_waiter_a_good_list(string failing)
    {
        var hold = new Hold();
        var client = new AiFakes.Recorder();
        int failedWrites = 0;
        async Task EmitAsync(string name, object payload)
        {
            if (name != failing)
                return;
            if (++failedWrites == 1)
                await hold.PauseAsync();
            throw new IOException("The client is gone.");
        }

        var request = new DeckSuggestionsRequest { CommanderOracleId = "cmd" };
        var owner = AiFakes.Suggestions(client, _sut, TestModels.Options).GetSuggestionsStreamAsync(request, EmitAsync);
        await hold.Started;
        var waiter = AiFakes.Suggestions(client, _other, TestModels.Options).GetSuggestionsAsync(request);
        await WaitForWaiterAsync(_flights, waiter);
        hold.Release();

        var list = await waiter.WaitAsync(Timeout);
        Assert.Equal("Pick", Assert.Single(list.TopSynergy).Name);
        Assert.Same(list, await owner.WaitAsync(Timeout));
        Assert.Equal(["suggestions", "suggestions (doctrine)"], client.Requests.Select(r => r.Operation));
    }

    [Theory]
    [InlineData("other", "v1", "a", false)]
    [InlineData("kind", "v2", "a", false)]
    [InlineData("kind", "v1", "b", false)]
    [InlineData("kind", "v1", "a", true)]
    public async Task Different_flight_keys_can_finish_while_the_first_build_is_held(
        string kind,
        string version,
        string part,
        bool differentType)
    {
        var hold = new Hold();
        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            await hold.PauseAsync();
            return new Payload("first", 1);
        });
        await hold.Started;
        try
        {
            // A different type can have the same persistent key. Keep its answer transient.
            if (differentType)
            {
                var other = await _other.GetOrCreateAsync(kind, version, [part], () => Task.FromResult(new Fallback("second")))
                    .WaitAsync(Timeout);
                Assert.Equal("second", other.Value);
            }
            else
            {
                var other = await _other.GetOrCreateAsync(kind, version, [part], () => Task.FromResult(new Payload("second", 2)))
                    .WaitAsync(Timeout);
                Assert.Equal(new Payload("second", 2), other);
            }
            Assert.False(first.IsCompleted);
        }
        finally
        {
            hold.Release();
        }
        Assert.Equal(new Payload("first", 1), await first.WaitAsync(Timeout));
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task A_usable_hit_bypasses_an_in_progress_refresh_with_a_shorter_ttl()
    {
        var stored = await _sut.GetOrCreateAsync("kind", "v1", ["a"], () => Task.FromResult(new Payload("stored", 1)));
        var row = await _db.AiResponseCache.SingleAsync();
        row.CreatedAt = DateTime.UtcNow.AddHours(-2);
        await _db.SaveChangesAsync();
        var hold = new Hold();
        var refresh = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            await hold.PauseAsync();
            return new Payload("new", 2);
        }, ttl: TimeSpan.FromHours(1));
        await hold.Started;
        try
        {
            var hit = await _other.GetOrCreateAsync<Payload>("kind", "v1", ["a"], () => throw new InvalidOperationException())
                .WaitAsync(Timeout);
            Assert.Equal(stored, hit);
            Assert.False(refresh.IsCompleted);
        }
        finally
        {
            hold.Release();
        }
        Assert.Equal(new Payload("new", 2), await refresh.WaitAsync(Timeout));
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task Cancelled_owner_leaves_the_waiter_to_build_its_own_answer()
    {
        using var leave = new CancellationTokenSource();
        var hold = new Hold();
        int calls = 0;
        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            Interlocked.Increment(ref calls);
            await hold.PauseAsync(leave.Token);
            return new Payload("abandoned", 1);
        }, ct: leave.Token);
        await hold.Started;
        var second = _other.GetOrCreateAsync("kind", "v1", ["a"], () =>
            Task.FromResult(new Payload("waiter", Interlocked.Increment(ref calls))));
        await WaitForWaiterAsync(_flights, second);
        Assert.Equal(1, calls);
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).WaitAsync(Timeout);
        Assert.Equal(new Payload("waiter", 2), await second.WaitAsync(Timeout));
        Assert.Equal(2, calls);
        var row = await _db.AiResponseCache.AsNoTracking().SingleAsync();
        Assert.Equal(new Payload("waiter", 2), JsonSerializer.Deserialize<Payload>(row.PayloadJson, AnthropicResponse.JsonOptions));
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task Owner_that_leaves_as_its_answer_arrives_hands_the_waiter_no_outcome()
    {
        using var leave = new CancellationTokenSource();
        var hold = new Hold();
        int calls = 0;
        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            Interlocked.Increment(ref calls);
            await hold.PauseAsync();
            await leave.CancelAsync();
            return new Fallback("abandoned");
        }, ct: leave.Token);
        await hold.Started;
        var second = _other.GetOrCreateAsync("kind", "v1", ["a"], () =>
            Task.FromResult(new Fallback($"waiter-{Interlocked.Increment(ref calls)}")));
        await WaitForWaiterAsync(_flights, second);
        Assert.Equal(1, calls);
        hold.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).WaitAsync(Timeout);
        Assert.Equal("waiter-2", (await second.WaitAsync(Timeout)).Value);
        Assert.Equal(0, _flights.Count);
    }

    // The caller leaves once the last read before the paid call has finished.
    private sealed class LeaveAfterRecheck(CancellationTokenSource leave) : DbCommandInterceptor
    {
        private int _reads;

        public override InterceptionResult DataReaderDisposing(
            DbCommand command,
            DataReaderDisposingEventData eventData,
            InterceptionResult result)
        {
            if (++_reads == 2)
                leave.Cancel();
            return result;
        }
    }

    [Fact]
    public async Task Caller_that_leaves_after_the_last_read_never_starts_the_paid_call()
    {
        using var leave = new CancellationTokenSource();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_conn)
            .AddInterceptors(new LeaveAfterRecheck(leave))
            .Options;
        await using var reader = new MtgEngineDbContext(options);
        var cache = new AiCacheService(reader, NullLogger<AiCacheService>.Instance, _flights);
        int calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetOrCreateAsync(
            "kind", "v1", ["a"], () => Task.FromResult(new Payload("paid", ++calls)), ct: leave.Token));

        Assert.Equal(0, calls);
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task Cancelling_a_waiter_stops_only_its_wait_and_the_owner_stores_the_answer()
    {
        using var leave = new CancellationTokenSource();
        var hold = new Hold();
        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            await hold.PauseAsync();
            return new Payload("owner", 1);
        });
        await hold.Started;
        var second = _other.GetOrCreateAsync<Payload>(
            "kind",
            "v1",
            ["a"],
            () => throw new InvalidOperationException("A waiter must not build."),
            ct: leave.Token);
        await WaitForWaiterAsync(_flights, second);
        await leave.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second).WaitAsync(Timeout);
        Assert.False(first.IsCompleted);
        Assert.Equal(1, _flights.Count);
        Assert.Equal(0, _flights.WaitingCount);
        hold.Release();

        Assert.Equal(new Payload("owner", 1), await first.WaitAsync(Timeout));
        var row = await _db.AiResponseCache.AsNoTracking().SingleAsync();
        Assert.Equal(new Payload("owner", 1), JsonSerializer.Deserialize<Payload>(row.PayloadJson, AnthropicResponse.JsonOptions));
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task A_provider_failure_reaches_both_callers_with_its_stack_and_the_next_request_retries()
    {
        var hold = new Hold();
        int calls = 0;
        async Task<Payload> FailAtProviderAsync()
        {
            if (Interlocked.Increment(ref calls) == 1)
                await hold.PauseAsync();
            throw new HttpRequestException("upstream 500");
        }

        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], FailAtProviderAsync);
        await hold.Started;
        var second = _other.GetOrCreateAsync("kind", "v1", ["a"], FailAtProviderAsync);
        await WaitForWaiterAsync(_flights, second);
        hold.Release();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => first).WaitAsync(Timeout);
        var shared = await Assert.ThrowsAsync<HttpRequestException>(() => second).WaitAsync(Timeout);
        Assert.Equal(1, calls);
        Assert.Same(failure, shared);
        Assert.NotNull(shared.StackTrace);
        Assert.Contains(nameof(FailAtProviderAsync), shared.StackTrace, StringComparison.Ordinal);
        Assert.Empty(await _db.AiResponseCache.ToArrayAsync());
        Assert.Equal(0, _flights.Count);

        var retry = await _other.GetOrCreateAsync("kind", "v1", ["a"], () =>
            Task.FromResult(new Payload("recovered", ++calls))).WaitAsync(Timeout);
        Assert.Equal(new Payload("recovered", 2), retry);
        Assert.Equal(0, _flights.Count);
    }

    private MtgEngineDbContext NewDb() =>
        new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);

    [Fact]
    public async Task One_provider_failure_reaches_every_waiter_and_is_not_kept()
    {
        await using var thirdDb = NewDb();
        var third = new AiCacheService(thirdDb, NullLogger<AiCacheService>.Instance, _flights);
        var hold = new Hold();
        int calls = 0;
        async Task<Payload> FailAsync()
        {
            if (Interlocked.Increment(ref calls) == 1)
                await hold.PauseAsync();
            throw new HttpRequestException("upstream 500");
        }

        var owner = _sut.GetOrCreateAsync("kind", "v1", ["a"], FailAsync);
        await hold.Started;
        var waiterOne = _other.GetOrCreateAsync("kind", "v1", ["a"], FailAsync);
        await WaitForWaiterAsync(_flights, waiterOne);
        var waiterTwo = third.GetOrCreateAsync("kind", "v1", ["a"], FailAsync);
        await WaitForWaiterAsync(_flights, waiterTwo, waiting: 2);
        hold.Release();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => owner).WaitAsync(Timeout);
        Assert.Same(failure, await Assert.ThrowsAsync<HttpRequestException>(() => waiterOne).WaitAsync(Timeout));
        Assert.Same(failure, await Assert.ThrowsAsync<HttpRequestException>(() => waiterTwo).WaitAsync(Timeout));
        Assert.Equal(1, calls);
        Assert.Equal(0, _flights.Count);

        var retry = await third.GetOrCreateAsync(
            "kind", "v1", ["a"], () => Task.FromResult(new Payload("recovered", 2))).WaitAsync(Timeout);
        Assert.Equal(new Payload("recovered", 2), retry);
    }

    [Fact]
    public async Task After_the_owner_leaves_the_third_caller_shares_the_second_callers_build()
    {
        await using var thirdDb = NewDb();
        var third = new AiCacheService(thirdDb, NullLogger<AiCacheService>.Instance, _flights);
        using var leave = new CancellationTokenSource();
        var ownerHold = new Hold();
        var nextHold = new Hold();
        int calls = 0;
        async Task<Payload> NextAsync()
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 2)
                await nextHold.PauseAsync();
            return new Payload("next", call);
        }

        var owner = _sut.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            Interlocked.Increment(ref calls);
            await ownerHold.PauseAsync(leave.Token);
            return new Payload("abandoned", 1);
        }, ct: leave.Token);
        await ownerHold.Started;
        var waiterOne = _other.GetOrCreateAsync("kind", "v1", ["a"], NextAsync);
        await WaitForWaiterAsync(_flights, Task.WhenAny(waiterOne, nextHold.Started));
        Assert.Equal(1, calls);
        var waiterTwo = third.GetOrCreateAsync("kind", "v1", ["a"], NextAsync);
        await WaitForWaiterAsync(_flights, waiterTwo, waiting: 2);

        await leave.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner).WaitAsync(Timeout);
        await nextHold.Started;
        Assert.False(waiterTwo.IsCompleted);
        nextHold.Release();

        var answers = await Task.WhenAll(waiterOne, waiterTwo).WaitAsync(Timeout);
        Assert.Equal(new Payload("next", 2), answers[0]);
        Assert.Same(answers[0], answers[1]);
        Assert.Equal(2, calls);
        Assert.Equal(0, _flights.Count);
    }

    private sealed class WarningCounter : ILogger<AiCacheService>
    {
        private int _count;

        public int Count => _count;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Interlocked.Increment(ref _count);
        }
    }

    [Fact]
    public async Task Unreadable_row_is_reported_once_however_many_callers_met_it()
    {
        await _sut.GetOrCreateAsync("kind", "v1", ["a"], () => Task.FromResult(new Payload("good", 1)));
        var row = await _db.AiResponseCache.SingleAsync();
        row.PayloadJson = "{ this is not valid json";
        await _db.SaveChangesAsync();
        var warnings = new WarningCounter();
        var owner = new AiCacheService(_db, warnings, _flights);
        var waiter = new AiCacheService(_otherDb, warnings, _flights);
        var hold = new Hold();
        int calls = 0;
        async Task<Payload> BuildAsync()
        {
            if (Interlocked.Increment(ref calls) == 1)
                await hold.PauseAsync();
            return new Payload("recovered", 2);
        }

        var first = owner.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await hold.Started;
        var second = waiter.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await WaitForWaiterAsync(_flights, second);
        hold.Release();

        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(1, warnings.Count);
        Assert.Equal(0, _flights.Count);
    }

    private sealed record Fallback(string Value) : IConditionalCacheEntry
    {
        public bool Cacheable => false;
    }

    [Fact]
    public async Task A_non_cacheable_answer_is_shared_only_until_the_last_caller_leaves()
    {
        var hold = new Hold();
        int calls = 0;
        async Task<Fallback> BuildAsync()
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1)
                await hold.PauseAsync();
            return new Fallback($"fallback-{call}");
        }

        var first = _sut.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await hold.Started;
        var second = _other.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync);
        await WaitForWaiterAsync(_flights, second);
        hold.Release();

        var answers = await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Equal(1, calls);
        Assert.Same(answers[0], answers[1]);
        Assert.Equal("fallback-1", answers[0].Value);
        Assert.Empty(await _db.AiResponseCache.ToArrayAsync());
        Assert.Equal(0, _flights.Count);

        var retry = await _sut.GetOrCreateAsync("kind", "v1", ["a"], BuildAsync).WaitAsync(Timeout);
        Assert.Equal("fallback-2", retry.Value);
        Assert.Empty(await _db.AiResponseCache.ToArrayAsync());
        Assert.Equal(0, _flights.Count);
    }

    [Fact]
    public async Task Separate_api_scopes_share_one_build_through_the_host_singleton()
    {
        using var api = new ApiFactory();
        using var firstScope = api.Services.CreateScope();
        using var secondScope = api.Services.CreateScope();
        var flights = firstScope.ServiceProvider.GetRequiredService<AiCacheFlights>();
        Assert.Same(flights, secondScope.ServiceProvider.GetRequiredService<AiCacheFlights>());
        var owner = firstScope.ServiceProvider.GetRequiredService<IAiCacheService>();
        var waiter = secondScope.ServiceProvider.GetRequiredService<IAiCacheService>();
        Assert.NotSame(owner, waiter);

        var hold = new Hold();
        var first = owner.GetOrCreateAsync("kind", "v1", ["a"], async () =>
        {
            await hold.PauseAsync();
            return new Payload("shared", 1);
        });
        await hold.Started;
        var second = waiter.GetOrCreateAsync<Payload>("kind", "v1", ["a"], () => throw new InvalidOperationException());
        await WaitForWaiterAsync(flights, second);
        hold.Release();

        var answers = await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.Same(answers[0], answers[1]);
        Assert.Equal(new Payload("shared", 1), answers[1]);
        Assert.Equal(0, flights.Count);
    }

    // A stored answer is a paid one (#1180): a card saved before it named its printing is served as it is.
    [Fact]
    public async Task Stored_advice_without_a_printing_id_is_served_without_a_new_paid_call()
    {
        var old = new { Card = new { OracleId = "oracle" } };
        await _sut.GetOrCreateAsync("mana-tune", "v8", ["a"], () => Task.FromResult(new { LandSuggestions = new[] { old } }));
        _db.ChangeTracker.Clear();

        var answer = await _sut.GetOrCreateAsync<ManaFineTuneDto>(
            "mana-tune", "v8", ["a"], () => throw new InvalidOperationException("The model was asked again."));

        var card = Assert.Single(answer.LandSuggestions).Card;
        Assert.NotNull(card);
        Assert.Equal(("oracle", null), (card.OracleId, card.ScryfallId));
    }

    [Fact]
    public async Task ConcurrentCacheWinnerDoesNotPoisonLaterBusinessSave()
    {
        var result = await _sut.GetOrCreateAsync("race", "v1", ["key"], async () =>
        {
            await using var winnerDb = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);
            // The winner represents another process. Sharing this flight would wait on our own factory.
            var winner = new AiCacheService(winnerDb, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
            await winner.GetOrCreateAsync("race", "v1", ["key"], () => Task.FromResult(new Payload("winner", 1)))
                .WaitAsync(Timeout);
            return new Payload("fresh", 2);
        });
        Assert.Equal("fresh", result.Value);
        _db.Collections.Add(new("owner", "Business write"));
        await _db.SaveChangesAsync();
        Assert.Single(await _db.Collections.ToArrayAsync());
        Assert.Single(await _db.AiResponseCache.ToArrayAsync());
    }

    [Fact]
    public async Task Miss_InvokesFactory_AndReturnsItsResult()
    {
        int calls = 0;

        var result = await _sut.GetOrCreateAsync("kind", "v1", ["a", "b"], () =>
        {
            calls++;
            return Task.FromResult(new Payload("fresh", 1));
        });

        Assert.Equal(1, calls);
        Assert.Equal(new Payload("fresh", 1), result);
    }

    [Fact]
    public async Task Hit_DoesNotInvokeFactory_AndReturnsCachedValue()
    {
        int calls = 0;
        Task<Payload> Factory()
        {
            calls++;
            return Task.FromResult(new Payload($"call-{calls}", calls));
        }

        var first = await _sut.GetOrCreateAsync("kind", "v1", ["a", "b"], Factory);
        var second = await _sut.GetOrCreateAsync("kind", "v1", ["a", "b"], Factory);

        Assert.Equal(1, calls);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task DifferentKeyParts_Miss()
    {
        int calls = 0;
        Task<Payload> Factory()
        { calls++; return Task.FromResult(new Payload("x", calls)); }

        await _sut.GetOrCreateAsync("kind", "v1", ["a"], Factory);
        await _sut.GetOrCreateAsync("kind", "v1", ["b"], Factory);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DifferentModelVersion_Miss()
    {
        int calls = 0;
        Task<Payload> Factory()
        { calls++; return Task.FromResult(new Payload("x", calls)); }

        await _sut.GetOrCreateAsync("kind", "v1", ["a"], Factory);
        await _sut.GetOrCreateAsync("kind", "v2", ["a"], Factory);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DifferentKind_Miss()
    {
        int calls = 0;
        Task<Payload> Factory()
        { calls++; return Task.FromResult(new Payload("x", calls)); }

        await _sut.GetOrCreateAsync("suggestions", "v1", ["a"], Factory);
        await _sut.GetOrCreateAsync("mana-tune", "v1", ["a"], Factory);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task KeyParts_AreDelimited_SoAdjacentPartsCannotCollide()
    {
        // ["ab","c"] and ["a","bc"] concatenate identically; a naive key would collide.
        int calls = 0;
        Task<Payload> Factory()
        { calls++; return Task.FromResult(new Payload("x", calls)); }

        await _sut.GetOrCreateAsync("kind", "v1", ["ab", "c"], Factory);
        await _sut.GetOrCreateAsync("kind", "v1", ["a", "bc"], Factory);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExpiredEntry_IsRefreshed()
    {
        int calls = 0;
        Task<Payload> Factory()
        { calls++; return Task.FromResult(new Payload($"call-{calls}", calls)); }

        await _sut.GetOrCreateAsync("kind", "v1", ["a"], Factory);

        // Age the stored entry past the requested TTL.
        var row = await _db.AiResponseCache.SingleAsync();
        row.CreatedAt = DateTime.UtcNow.AddHours(-2);
        await _db.SaveChangesAsync();

        var refreshed = await _sut.GetOrCreateAsync(
            "kind", "v1", ["a"], Factory, ttl: TimeSpan.FromHours(1));

        Assert.Equal(2, calls);
        Assert.Equal("call-2", refreshed.Value);
    }

    [Fact]
    public async Task Entry_exactly_as_old_as_its_ttl_is_still_served()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        var cache = new AiCacheService(_db, NullLogger<AiCacheService>.Instance, _flights, clock);
        var stored = await cache.GetOrCreateAsync(
            "kind", "v1", ["a"], () => Task.FromResult(new Payload("stored", 1)), ttl: TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromHours(1));

        var hit = await cache.GetOrCreateAsync<Payload>(
            "kind", "v1", ["a"], () => throw new InvalidOperationException("Not expired yet."), ttl: TimeSpan.FromHours(1));

        Assert.Equal(stored, hit);
    }

    [Fact]
    public async Task RefreshingExpiredEntry_UpdatesInPlace_WithoutViolatingUniqueIndex()
    {
        Task<Payload> Factory() => Task.FromResult(new Payload("x", 1));

        await _sut.GetOrCreateAsync("kind", "v1", ["a"], Factory);

        var row = await _db.AiResponseCache.SingleAsync();
        row.CreatedAt = DateTime.UtcNow.AddDays(-30);
        await _db.SaveChangesAsync();

        await _sut.GetOrCreateAsync("kind", "v1", ["a"], Factory);

        Assert.Equal(1, await _db.AiResponseCache.CountAsync());
    }

    [Fact]
    public async Task FactoryException_Propagates_AndNothingIsCached()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            _sut.GetOrCreateAsync<Payload>("kind", "v1", ["a"],
                () => throw new HttpRequestException("upstream 500")));

        Assert.Equal(0, await _db.AiResponseCache.CountAsync());
    }

    [Theory]
    [InlineData("{ this is not valid json")]
    [InlineData("null")]
    public async Task UnreadablePayload_IsTreatedAsMiss_AndOverwritten(string stored)
    {
        await _sut.GetOrCreateAsync("kind", "v1", ["a"],
            () => Task.FromResult(new Payload("good", 1)));

        var row = await _db.AiResponseCache.SingleAsync();
        row.PayloadJson = stored;
        await _db.SaveChangesAsync();

        var result = await _sut.GetOrCreateAsync("kind", "v1", ["a"],
            () => Task.FromResult(new Payload("recovered", 2)));

        Assert.Equal("recovered", result.Value);
        Assert.Equal(1, await _db.AiResponseCache.CountAsync());
    }

    public void Dispose()
    {
        _otherDb.Dispose();
        _db.Dispose();
        _conn.Dispose();
    }
}

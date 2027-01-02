using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Data;
using MtgEngine.Api.Health;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.BulkDataRecoveryTests;

namespace MtgEngine.Api.Tests;

/// <summary>What each health check says by itself (#62), and the rules read at the start.</summary>
public sealed class HealthCheckTests : IDisposable
{
    private readonly BulkFiles _files = new();
    private readonly ManualClock _clock = new();
    private readonly BulkDataService _cards;

    public HealthCheckTests() => _cards = _files.Restart(clock: _clock);

    public void Dispose()
    {
        _cards.Dispose();
        _files.Dispose();
    }

    private async Task AssertCardsAsync(HealthStatus status, string? detail)
    {
        var result = await new CardsHealthCheck(_cards, _clock).CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(status, result.Status);
        Assert.Equal(detail, result.Description);
        Assert.Equal(_cards.LastSuccessfulRefresh, result.Data["lastRefreshedAt"]);
    }

    [Fact]
    public async Task Cards_before_the_first_load_are_loading() =>
        await AssertCardsAsync(HealthStatus.Degraded, "Card data is still loading.");

    [Fact]
    public async Task Cards_without_their_printings_are_incomplete()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Network.Down = true;
        await _cards.RefreshAsync();

        await AssertCardsAsync(HealthStatus.Degraded, "Card data is incomplete. The server tries again by itself.");
    }

    [Fact]
    public async Task Cards_loaded_while_scryfall_is_down_were_never_refreshed()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        _files.Network.Down = true;
        await _cards.RefreshAsync();

        await AssertCardsAsync(HealthStatus.Degraded, "Card data has not been refreshed yet.");
    }

    [Fact]
    public async Task Cards_are_healthy_until_48_hours_after_the_refresh()
    {
        await _cards.RefreshAsync();
        await AssertCardsAsync(HealthStatus.Healthy, null);

        _clock.Advance(TimeSpan.FromHours(48));
        await AssertCardsAsync(HealthStatus.Healthy, null);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await AssertCardsAsync(HealthStatus.Degraded, "Card data has not been refreshed for two days.");
    }

    [Fact]
    public async Task A_database_file_that_is_not_there_is_unhealthy()
    {
        var missing = new SqliteConnectionStringBuilder { DataSource = _files.PathOf("missing.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(missing.ConnectionString).Options);

        var result = await new DatabaseHealthCheck(db).CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("The database can't be reached.", result.Description);
    }

    /// <summary>A disk that does not answer: opening the database blocks its thread and heeds no token.</summary>
    private sealed class Hang(ManualResetEventSlim end) : DbConnectionInterceptor
    {
        private readonly TaskCompletionSource _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Opening => _opening.Task;

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            _opening.TrySetResult();
            end.Wait(TimeSpan.FromMinutes(1));
            return result;
        }
    }

    [Fact]
    public async Task A_database_that_hangs_does_not_hold_the_check_past_its_limit()
    {
        using var end = new ManualResetEventSlim();
        using var limit = new CancellationTokenSource();
        var hang = new Hang(end);
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite($"Data Source={_files.PathOf("slow.db")};Pooling=False").AddInterceptors(hang).Options);

        try
        {
            var check = Task.Run(() => new DatabaseHealthCheck(db).CheckHealthAsync(new HealthCheckContext(), limit.Token));
            await hang.Opening.WaitAsync(TimeSpan.FromSeconds(30));

            // What the framework does when the five seconds are up; it then reports the check as unhealthy.
            await limit.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            end.Set();
        }
    }

    /// <summary>A container whose rules document cannot be read.</summary>
    private static ServiceProvider DamagedRules() =>
        new ServiceCollection()
            .AddSingleton<IComprehensiveRules>(_ => throw new InvalidDataException("line 7 of /srv/rules.txt"))
            .BuildServiceProvider();

    [Fact]
    public async Task Rules_that_cannot_be_read_are_unhealthy_without_saying_why()
    {
        using var services = DamagedRules();

        var result = await new RulesHealthCheck(services).CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("The rules could not be read.", result.Description);
    }

    [Fact]
    public async Task Rules_that_cannot_be_read_stop_the_start()
    {
        using var services = DamagedRules();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new RulesStartup(services).StartAsync(CancellationToken.None));

        Assert.Equal("line 7 of /srv/rules.txt", error.Message);
    }
}

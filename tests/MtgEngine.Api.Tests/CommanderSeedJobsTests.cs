using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The development seeding job that left <c>AdminController</c> (#66): one job at a time, the
/// counts clamped, the next job allowed after a seed that failed, and the queue drained by the
/// hosted worker rather than a fire-and-forget task. EDHREC is the boundary faked.
/// </summary>
public sealed class CommanderSeedJobsTests : IDisposable
{
    private sealed class FakeSeeder : ICommanderSeeder
    {
        public List<(int Commanders, int DecksEach)> Seeds { get; } = [];
        public int Clears { get; private set; }
        public Exception? Fail { get; set; }
        public TaskCompletionSource<bool> Seeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> SeedAsync(int commanderCount, int decksPerCommander, CancellationToken ct)
        {
            Seeds.Add((commanderCount, decksPerCommander));
            Seeded.TrySetResult(true);
            return Fail is null ? Task.FromResult("seeded") : Task.FromException<string>(Fail);
        }

        public Task<string> ClearSeedAsync(CancellationToken ct)
        {
            Clears++;
            return Fail is null ? Task.FromResult($"cleared {Clears}") : Task.FromException<string>(Fail);
        }
    }

    private readonly FakeSeeder _seeder = new();
    private readonly LogCapture _logs = new();
    private readonly CommanderSeedJobs _jobs;

    public CommanderSeedJobsTests()
    {
        var services = new ServiceCollection().AddScoped<ICommanderSeeder>(_ => _seeder).BuildServiceProvider();
        _jobs = new CommanderSeedJobs(services.GetRequiredService<IServiceScopeFactory>(), _logs.For<CommanderSeedJobs>());
    }

    public void Dispose() => _logs.Dispose();

    private async Task RunQueuedAsync()
    {
        Assert.True(_jobs.Pending.TryRead(out var request));
        await _jobs.RunAsync(request, default);
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(1, 1, 1, 1)]
    [InlineData(50, 10, 50, 10)]
    [InlineData(200, 20, 200, 20)]
    [InlineData(201, 21, 200, 20)]
    public async Task A_seed_runs_with_its_counts_clamped_to_what_the_seeder_accepts(int commanders, int decksEach, int expectedCommanders, int expectedDecks)
    {
        var queued = _jobs.TryQueueSeed(commanders, decksEach);

        Assert.Equal(new CommanderSeedRequest(expectedCommanders, expectedDecks), queued);
        await RunQueuedAsync();
        Assert.Equal([(expectedCommanders, expectedDecks)], _seeder.Seeds);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Information && e.Message == "Seed complete: seeded");
    }

    [Fact]
    public async Task Nothing_else_starts_while_a_seed_is_queued_or_running()
    {
        Assert.NotNull(_jobs.TryQueueSeed(5, 5));

        Assert.Null(_jobs.TryQueueSeed(5, 5));
        Assert.Null(await _jobs.TryClearAsync(default));
        Assert.Equal(0, _seeder.Clears);

        await RunQueuedAsync();
        Assert.NotNull(_jobs.TryQueueSeed(5, 5));
    }

    [Fact]
    public async Task A_failed_seed_is_kept_off_the_caller_and_frees_the_job()
    {
        _seeder.Fail = new HttpRequestException("EDHREC is down");
        _jobs.TryQueueSeed(5, 5);

        await RunQueuedAsync();

        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message == "Seed task failed" && e.Exception is HttpRequestException);
        _seeder.Fail = null;
        Assert.Equal("cleared 1", await _jobs.TryClearAsync(default));
    }

    [Fact]
    public async Task A_clear_answers_with_what_it_did_and_frees_the_job_even_when_it_fails()
    {
        Assert.Equal("cleared 1", await _jobs.TryClearAsync(default));
        Assert.Equal("cleared 2", await _jobs.TryClearAsync(default));

        _seeder.Fail = new InvalidOperationException("database locked");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _jobs.TryClearAsync(default));

        Assert.NotNull(_jobs.TryQueueSeed(5, 5));
    }

    [Fact]
    public async Task The_hosted_worker_runs_what_was_queued()
    {
        using var worker = new CommanderSeedWorker(_jobs);
        await worker.StartAsync(default);

        _jobs.TryQueueSeed(3, 4);

        await _seeder.Seeded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(default);
        Assert.Equal([(3, 4)], _seeder.Seeds);
    }
}

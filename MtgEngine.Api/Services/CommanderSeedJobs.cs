using System.Threading.Channels;

namespace MtgEngine.Api.Services;

/// <summary>What the development seeding endpoints run: fill the forum with community decks, or clear them.</summary>
public interface ICommanderSeeder
{
    Task<string> SeedAsync(int commanderCount, int decksPerCommander, CancellationToken ct);
    Task<string> ClearSeedAsync(CancellationToken ct);
}

/// <summary>A seed run, with its counts already clamped to what the seeder accepts.</summary>
public sealed record CommanderSeedRequest(int Commanders, int DecksEach);

/// <summary>
/// The one development seeding job that may run at a time. A seed is queued here and run by
/// <see cref="CommanderSeedWorker"/>; a clear runs in the request that asked for it. Either is
/// refused while the other is in progress.
/// </summary>
/// <remarks>
/// A seed scrapes EDHREC for minutes, so it cannot run inside the request. It used to be a
/// <c>Task.Run</c> fired from the controller, which outlived the request's scope, was not
/// stopped with the host, and kept its busy flag in a static on the controller. The job now
/// runs in a hosted service with its own scope and the host's stopping token.
/// </remarks>
public sealed class CommanderSeedJobs(IServiceScopeFactory scopes, ILogger<CommanderSeedJobs> logger)
{
    public const int MaxCommanders = 200;
    public const int MaxDecksEach = 20;

    // Unbounded on purpose: TryQueueSeed writes only after taking the _busy flag, and RunAsync
    // releases it only after reading and finishing that request, so the queue never holds more than one. A bound would add a write-failure branch that cannot run.
    private readonly Channel<CommanderSeedRequest> _queue = Channel.CreateUnbounded<CommanderSeedRequest>();
    private int _busy;

    internal ChannelReader<CommanderSeedRequest> Pending => _queue.Reader;

    /// <summary>Queues a seed with the counts clamped to 1–200 and 1–20, or null while a job is running.</summary>
    public CommanderSeedRequest? TryQueueSeed(int commanders, int decksEach)
    {
        if (!TryEnter())
            return null;
        var request = new CommanderSeedRequest(Math.Clamp(commanders, 1, MaxCommanders), Math.Clamp(decksEach, 1, MaxDecksEach));
        _queue.Writer.TryWrite(request);
        return request;
    }

    /// <summary>Deletes the seed data and says what went, or null while a job is running.</summary>
    public async Task<string?> TryClearAsync(CancellationToken ct)
    {
        if (!TryEnter())
            return null;
        try
        {
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICommanderSeeder>().ClearSeedAsync(ct);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Runs one queued seed. A failure is logged, and the next job may start either way.</summary>
    internal async Task RunAsync(CommanderSeedRequest request, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<ICommanderSeeder>()
                .SeedAsync(request.Commanders, request.DecksEach, ct);
            logger.LogInformation("Seed complete: {Result}", result);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Seed task failed");
        }
        finally
        {
            Exit();
        }
    }

    private bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    private void Exit() => Interlocked.Exchange(ref _busy, 0);
}

/// <summary>Runs the seeds <see cref="CommanderSeedJobs"/> queues, one after another, until the host stops.</summary>
public sealed class CommanderSeedWorker(CommanderSeedJobs jobs) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in jobs.Pending.ReadAllAsync(stoppingToken))
            await jobs.RunAsync(request, stoppingToken);
    }
}

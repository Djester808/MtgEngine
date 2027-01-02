using MtgEngine.Api.Services;

namespace MtgEngine.Api.Health;

/// <summary>
/// Reads the rules document while the app starts (#62). The rules are a singleton, built when first
/// asked for, so without this a damaged file would only fail the first request for them.
/// </summary>
internal sealed class RulesStartup(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        services.GetRequiredService<IComprehensiveRules>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

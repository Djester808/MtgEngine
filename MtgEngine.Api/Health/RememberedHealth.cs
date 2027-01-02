using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MtgEngine.Api.Health;

/// <summary>
/// Keeps what <c>/health/ready</c> found for a few seconds, and logs a check only when what it says
/// changes (#62). Anyone may call that address, so without this every call would run the checks and,
/// while one is degraded, write a warning.
/// </summary>
/// <remarks>
/// Not a rate limit: a monitor would read a 429 as an outage, and callers behind one address would
/// use up each other's. Five seconds is shorter than the usual probe interval, so a monitor still
/// gets a new answer each time.
/// </remarks>
internal sealed class RememberedHealth(HealthCheckService checks, TimeProvider clock, ILogger<RememberedHealth> logger) : HealthCheckService
{
    private static readonly TimeSpan Kept = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (HealthStatus Status, string? Detail)> _said = [];
    private Task<HealthReport>? _report;
    private long _endedAt;

    public override Task<HealthReport> CheckHealthAsync(
        Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
    {
        // Only /health/live has a predicate, and it runs no check.
        if (predicate is not null)
            return checks.CheckHealthAsync(predicate, cancellationToken);

        lock (_gate)
        {
            if (_report is null || (_report.IsCompleted && clock.GetElapsedTime(_endedAt) >= Kept))
                _report = RunAsync();
            return _report.WaitAsync(cancellationToken);
        }
    }

    // Shared by every caller that comes meanwhile, so the one who started it cannot cancel it. Each
    // check has a time limit of its own.
    private async Task<HealthReport> RunAsync()
    {
        var report = await checks.CheckHealthAsync(null, CancellationToken.None);
        foreach (var (name, entry) in report.Entries)
            LogChange(name, entry);
        _endedAt = clock.GetTimestamp();
        return report;
    }

    private void LogChange(string name, HealthReportEntry entry)
    {
        // The message of an exception may differ every time.
        var says = (entry.Status, entry.Exception is null ? entry.Description : null);
        if (says == _said.GetValueOrDefault(name, (HealthStatus.Healthy, null)))
            return;
        _said[name] = says;

        var level = entry.Status switch
        {
            HealthStatus.Healthy => LogLevel.Information,
            HealthStatus.Degraded => LogLevel.Warning,
            _ => LogLevel.Error,
        };
        logger.Log(level, entry.Exception, "Health check {Check} is now {Status}: {Detail}", name, entry.Status, entry.Description);
    }
}

internal static class RememberedHealthRegistration
{
    // The framework's service writes a line for every check of every call.
    private const string FrameworkLog = "Microsoft.Extensions.Diagnostics.HealthChecks";

    /// <summary>Puts <see cref="RememberedHealth"/> in front of the framework's service. Call after AddHealthChecks.</summary>
    public static void RememberReadiness(this IServiceCollection services)
    {
        var framework = services.Single(service => service.ServiceType == typeof(HealthCheckService)).ImplementationType!;
        services.Replace(ServiceDescriptor.Singleton<HealthCheckService>(provider =>
            ActivatorUtilities.CreateInstance<RememberedHealth>(
                provider, (HealthCheckService)ActivatorUtilities.CreateInstance(provider, framework))));
        services.AddLogging(logging => logging.AddFilter(FrameworkLog, LogLevel.None));
    }
}

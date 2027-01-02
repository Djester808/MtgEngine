using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Health;

/// <summary>Whether the rules document was read (#62).</summary>
internal sealed class RulesHealthCheck(IServiceProvider services, ILogger<RulesHealthCheck> logger) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            services.GetRequiredService<IComprehensiveRules>();
            return Task.FromResult(HealthCheckResult.Healthy());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The rules could not be read");
            return Task.FromResult(HealthCheckResult.Unhealthy("The rules could not be read."));
        }
    }
}

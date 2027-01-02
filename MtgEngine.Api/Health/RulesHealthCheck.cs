using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Health;

/// <summary>Whether the rules document was read (#62). The start reads it first, see <see cref="RulesStartup"/>.</summary>
internal sealed class RulesHealthCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            services.GetRequiredService<IComprehensiveRules>();
            return Task.FromResult(HealthCheckResult.Healthy());
        }
        catch (Exception)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The rules could not be read."));
        }
    }
}

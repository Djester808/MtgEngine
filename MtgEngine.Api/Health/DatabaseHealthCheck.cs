using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Health;

/// <summary>Whether the database can be opened (#62).</summary>
internal sealed class DatabaseHealthCheck(MtgEngineDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("The database can't be reached.");
}

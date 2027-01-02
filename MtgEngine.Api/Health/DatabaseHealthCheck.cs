using Microsoft.Extensions.Diagnostics.HealthChecks;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Health;

/// <summary>Whether the database can be opened (#62).</summary>
internal sealed class DatabaseHealthCheck(MtgEngineDbContext db) : IHealthCheck
{
    // SQLite opens a file on the calling thread and heeds no token, so a disk that hangs is left behind
    // on a thread of its own. Waiting for it would hold every caller past the time limit.
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        await Task.Run(() => db.Database.CanConnectAsync(cancellationToken), cancellationToken).WaitAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("The database can't be reached.");
}

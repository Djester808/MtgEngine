using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MtgEngine.Api.Health;

/// <summary>
/// The body of both health addresses (#62). Anyone may read them, so it holds only the status, the
/// fixed words of our own checks and the time of the last card refresh.
/// </summary>
internal static class HealthAnswer
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        var body = new Dictionary<string, object> { ["status"] = Word(report.Status) };
        if (report.Entries.Count > 0)
            body["checks"] = report.Entries.ToDictionary(entry => entry.Key, entry => Check(entry.Value));
        return context.Response.WriteAsJsonAsync(body, context.RequestAborted);
    }

    private static Dictionary<string, object?> Check(HealthReportEntry entry)
    {
        var check = new Dictionary<string, object?> { ["status"] = Word(entry.Status) };
        // A check that threw or ran out of time has the exception's message as its description.
        if (entry.Exception is null && entry.Description is { } detail)
            check["detail"] = detail;
        if (entry.Data.TryGetValue(CardsHealthCheck.LastRefreshedAt, out var refreshed))
            check[CardsHealthCheck.LastRefreshedAt] = (refreshed as DateTimeOffset?)?.UtcDateTime;
        return check;
    }

    private static string Word(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => "healthy",
        HealthStatus.Degraded => "degraded",
        _ => "unhealthy",
    };
}

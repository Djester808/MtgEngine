using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace MtgEngine.Api.Services;

/// <summary>
/// The response every rate-limit policy gives a rejected request: 429, a numeric
/// <c>Retry-After</c> and a short ProblemDetails body, so a client can wait the right time
/// instead of retrying blind.
/// </summary>
public static class RateLimitRejection
{
    /// <summary>Used when a limiter gives no retry hint; the longest window any policy uses.</summary>
    private static readonly TimeSpan FallbackRetryAfter = TimeSpan.FromMinutes(1);

    public static ValueTask WriteAsync(OnRejectedContext context, CancellationToken ct)
    {
        var http = context.HttpContext;
        var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var hint) ? hint : FallbackRetryAfter;
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return http.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too many requests",
                Detail = $"Too many requests. Try again in {seconds} s.",
            },
        });
    }
}

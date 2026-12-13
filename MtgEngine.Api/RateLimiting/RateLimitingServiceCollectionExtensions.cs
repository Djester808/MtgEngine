using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace MtgEngine.Api.RateLimiting;

/// <summary>
/// Registers the global limiter, every <see cref="RateLimitPolicies"/> policy, and the 429
/// response they share.
/// </summary>
/// <remarks>
/// <para>
/// Policies partition two ways. Per client IP for what an anonymous caller can reach (and
/// for credential checks, where the caller is not known yet). Per signed-in user for the
/// expensive authenticated work, falling back to the IP for a caller with no account.
/// </para>
/// <para>
/// The client IP is <c>Connection.RemoteIpAddress</c>, the socket peer. Behind a reverse
/// proxy that is the proxy, so every caller would share one partition; honouring
/// <c>X-Forwarded-For</c> from a trusted proxy is API-02 (#61), not done here.
/// </para>
/// <para>
/// <c>app.UseRateLimiter()</c> must run after authentication so the per-user partitions
/// see the caller's claims.
/// </para>
/// </remarks>
public static class RateLimitingServiceCollectionExtensions
{
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitingOptions>()
            .Bind(configuration.GetSection(RateLimitingOptions.SectionName))
            .Validate(o => o.IsValid(), "Every RateLimiting limit needs a PermitLimit, Window and TokensPerWindow above zero.")
            .ValidateOnStart();

        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>>((o, limits) => Configure(o, limits.Value));
        return services;
    }

    private static void Configure(RateLimiterOptions o, RateLimitingOptions limits)
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        o.OnRejected = (context, _) => WriteRejectionAsync(context, limits);

        o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
            ctx => FixedWindow(ClientIp(ctx), limits.Global));

        o.AddPolicy(RateLimitPolicies.Auth, ctx => FixedWindow(ClientIp(ctx), limits.Auth));
        o.AddPolicy(RateLimitPolicies.SeatAuth, ctx => FixedWindow(ClientIp(ctx), limits.SeatAuth));
        o.AddPolicy(RateLimitPolicies.PublicRead, ctx => FixedWindow(ClientIp(ctx), limits.PublicRead));
        o.AddPolicy(RateLimitPolicies.Import, ctx => FixedWindow(Caller(ctx), limits.Import));
        o.AddPolicy(RateLimitPolicies.ForumWrite, ctx => FixedWindow(Caller(ctx), limits.ForumWrite));
        o.AddPolicy(RateLimitPolicies.CollectionQuery, ctx => FixedWindow(Caller(ctx), limits.CollectionQuery));
        o.AddPolicy(RateLimitPolicies.Ai, ctx => RateLimitPartition.GetTokenBucketLimiter(
            Caller(ctx),
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = limits.Ai.PermitLimit,
                TokensPerPeriod = limits.Ai.TokensPerWindow,
                ReplenishmentPeriod = limits.Ai.Window,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    }

    private static string ClientIp(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string Caller(HttpContext ctx) =>
        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } id ? "user:" + id : "ip:" + ClientIp(ctx);

    private static RateLimitPartition<string> FixedWindow(string key, RateLimit limit) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit.PermitLimit,
            Window = limit.Window,
            QueueLimit = 0,
        });

    /// <summary>
    /// A 429 with <c>Retry-After</c> in whole seconds and a ProblemDetails body short enough
    /// to read in a phone sheet. It names no policy, limit or partition.
    /// </summary>
    /// <remarks>
    /// The wait comes from the rejected lease. A limiter that does not say falls back to the
    /// window of the endpoint's policy (the global window for an endpoint without one), which
    /// is the longest the caller can need to wait.
    /// </remarks>
    internal static async ValueTask WriteRejectionAsync(OnRejectedContext context, RateLimitingOptions limits)
    {
        var http = context.HttpContext;
        var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? retryAfter
            : limits.For(http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName).Window;
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));

        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        await http.RequestServices.GetRequiredService<IProblemDetailsService>().TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too many requests",
                Detail = seconds == 1
                    ? "Too many requests. Try again in 1 second."
                    : $"Too many requests. Try again in {seconds} seconds.",
            },
        });
    }
}

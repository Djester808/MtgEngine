namespace MtgEngine.Api.RateLimiting;

/// <summary>
/// The limits behind each <see cref="RateLimitPolicies"/> policy and the global limiter,
/// bound from the <c>RateLimiting</c> configuration section.
/// </summary>
/// <remarks>
/// The defaults here are the production values; <c>appsettings.json</c> repeats them so an
/// operator can see what to override (for example <c>RateLimiting__Import__PermitLimit</c>).
/// A limit at or below zero fails at startup rather than turning every request into a 429.
/// </remarks>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>Every request, per client IP, on top of any endpoint policy.</summary>
    public RateLimit Global { get; set; } = new() { PermitLimit = 300 };

    public RateLimit Auth { get; set; } = new() { PermitLimit = 10 };

    public RateLimit SeatAuth { get; set; } = new() { PermitLimit = 30 };

    /// <summary>Seat sign-ins for one name, from every address together (<see cref="SeatUsernameLimiter"/>).</summary>
    public RateLimit SeatUsername { get; set; } = new() { PermitLimit = 10 };

    public RateLimit PublicRead { get; set; } = new() { PermitLimit = 120 };

    public RateLimit CspReport { get; set; } = new() { PermitLimit = 60 };

    public RateLimit Import { get; set; } = new() { PermitLimit = 5 };

    public RateLimit ForumWrite { get; set; } = new() { PermitLimit = 10 };

    /// <summary>
    /// A burst of 60, then 30 more every ten seconds: sized for search-as-you-type, where each
    /// debounced keystroke is a query.
    /// </summary>
    public TokenBucketLimit CollectionQuery { get; set; } = new() { PermitLimit = 60, TokensPerWindow = 30, Window = TimeSpan.FromSeconds(10) };

    /// <summary>A burst of 20, then 10 more each minute.</summary>
    public TokenBucketLimit Ai { get; set; } = new() { PermitLimit = 20, TokensPerWindow = 10 };

    /// <summary>The limit behind a policy name, or <see cref="Global"/> for none.</summary>
    public RateLimit For(string? policy) => policy switch
    {
        RateLimitPolicies.Auth => Auth,
        RateLimitPolicies.SeatAuth => SeatAuth,
        RateLimitPolicies.Ai => Ai,
        RateLimitPolicies.PublicRead => PublicRead,
        RateLimitPolicies.CspReport => CspReport,
        RateLimitPolicies.Import => Import,
        RateLimitPolicies.ForumWrite => ForumWrite,
        RateLimitPolicies.CollectionQuery => CollectionQuery,
        RateLimitPolicies.CandidateBrowse => Ai,
        _ => Global,
    };

    internal bool IsValid() =>
        new[] { Global, Auth, SeatAuth, SeatUsername, PublicRead, CspReport, Import, ForumWrite, CollectionQuery, Ai }
            .All(l => l.PermitLimit > 0 && l.Window > TimeSpan.Zero)
        && Ai.TokensPerWindow > 0
        && CollectionQuery.TokensPerWindow > 0;
}

/// <summary><see cref="PermitLimit"/> requests per <see cref="Window"/>.</summary>
public class RateLimit
{
    public int PermitLimit { get; set; }

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// A bucket of <see cref="RateLimit.PermitLimit"/> tokens that refills by
/// <see cref="TokensPerWindow"/> every <see cref="RateLimit.Window"/>.
/// </summary>
public sealed class TokenBucketLimit : RateLimit
{
    public int TokensPerWindow { get; set; }
}

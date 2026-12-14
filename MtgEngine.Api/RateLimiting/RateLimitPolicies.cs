namespace MtgEngine.Api.RateLimiting;

/// <summary>
/// The rate-limit policies an endpoint opts into with <c>[EnableRateLimiting(...)]</c>.
/// </summary>
/// <remarks>
/// Every request also passes the per-IP global limiter. The limits themselves are
/// configuration (<see cref="RateLimitingOptions"/>, section <c>RateLimiting</c>), and the
/// README lists which endpoints use which policy. <c>RateLimitCoverageTests</c> fails when an
/// anonymous endpoint has no policy or an AI-backed endpoint is not under <see cref="Ai"/>.
/// </remarks>
public static class RateLimitPolicies
{
    /// <summary>Credential checks: login, register, refresh, recovery, account changes. Per client IP.</summary>
    public const string Auth = "auth";

    /// <summary>
    /// Life-counter seat sign-in, sign-out and filing a game. Per client IP, and apart from
    /// <see cref="Auth"/> so a table of seat sign-ins cannot lock the device's owner out of login.
    /// </summary>
    public const string SeatAuth = "seat-auth";

    /// <summary>Anything that can reach the Anthropic API. Per user; each call can spend real money.</summary>
    public const string Ai = "ai";

    /// <summary>Anonymous reads: explore, commanders, forum, rules, profiles. Per client IP.</summary>
    public const string PublicRead = "public-read";

    /// <summary>
    /// Content-Security-Policy reports from browsers. Per client IP, and apart from
    /// <see cref="PublicRead"/> so a page that trips the policy on every image cannot lock
    /// its user (and everyone behind the same address) out of anonymous reads.
    /// </summary>
    public const string CspReport = "csp-report";

    /// <summary>Deck import, which can fetch a remote list and resolve every line. Per user.</summary>
    public const string Import = "import";

    /// <summary>Forum publish, comment, edit and delete. Per user.</summary>
    public const string ForumWrite = "forum-write";

    /// <summary>Collection query and export, which scan the whole collection. Per user.</summary>
    public const string CollectionQuery = "collection-query";

    /// <summary>
    /// The candidate pool browser. <c>rank=synergy</c> scores cards with the model, so it
    /// draws on a per-user bucket with the <see cref="Ai"/> limits; any other ranking is a
    /// plain read under the <see cref="CollectionQuery"/> limits, so paging a list does not
    /// spend the AI budget.
    /// </summary>
    public const string CandidateBrowse = "candidate-browse";

    /// <summary>
    /// The policies that meter model calls. An endpoint that can reach the Anthropic API must
    /// carry one of them.
    /// </summary>
    public static readonly IReadOnlySet<string> ModelMetering = new HashSet<string>(StringComparer.Ordinal) { Ai, CandidateBrowse };
}

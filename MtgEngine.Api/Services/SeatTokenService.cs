using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>A seat token that checked out: whose it is, and which row spends it.</summary>
public sealed record SeatProof(Guid TokenId, Guid UserId, string Username);

/// <summary>Life-counter seat sign-ins: issued, read, spent when a game is filed, revoked.</summary>
public interface ISeatTokenService
{
    Task<(string Token, DateTime ExpiresAt)> IssueAsync(User user, CancellationToken ct);

    Task<SeatProof?> ReadAsync(string? token, CancellationToken ct);

    Task<int> SpendAsync(IReadOnlyCollection<Guid> tokenIds, CancellationToken ct);

    Task RevokeAsync(string? token, CancellationToken ct);
}

/// <summary>
/// Issues, reads, spends and revokes life-counter seat tokens.
/// </summary>
/// <remarks>
/// <para>
/// A seat token is the only evidence that the person in a seat agreed to have the game counted
/// against their record (see <c>LIFE_COUNTER_FEATURE.md</c>). It lives until its game is filed,
/// and at most <see cref="MaxLifetime"/> — long enough for a long game of Commander, which an
/// access token's fifteen minutes was not.
/// </para>
/// <para>
/// It is deliberately <b>not</b> an account session: no refresh token, no cookie, no
/// <see cref="AccountSession"/> row. The device belongs to somebody else, and a seat sign-in
/// that could be refreshed or that replaced the device's cookie is how a seat player ended up
/// as the app's signed-in user.
/// </para>
/// </remarks>
public sealed class SeatTokenService(MtgEngineDbContext db, TokenService tokens, TimeProvider clock, IConfiguration config) : ISeatTokenService
{
    /// <summary>The owner's ceiling: a seat sign-in lasts until the game is filed, at most this.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(12);

    /// <summary>Configuration key for a shorter lifetime (a TimeSpan, e.g. "00:20:00").</summary>
    public const string LifetimeSetting = "LifeCounter:SeatTokenLifetime";

    /// <summary>
    /// How long a seat sign-in lasts: <see cref="MaxLifetime"/>, or less when
    /// <see cref="LifetimeSetting"/> says so (useful for exercising expiry by hand). Never more —
    /// a misconfiguration fails at startup rather than quietly widening what a token can do.
    /// </summary>
    public TimeSpan Lifetime { get; } = ReadLifetime(config);

    /// <summary>
    /// Slack for the edges of <see cref="Lifetime"/>. A seat token is checked inside one request
    /// on one server, so this only covers a token minted on another instance with a slightly
    /// different clock.
    /// </summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<(string Token, DateTime ExpiresAt)> IssueAsync(User user, CancellationToken ct)
    {
        var row = new LifeSeatToken { UserId = user.Id, CreatedAt = Now, ExpiresAt = Now + Lifetime };
        db.LifeSeatTokens.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (tokens.GenerateSeat(user, row), row.ExpiresAt);
    }

    /// <summary>
    /// The account a seat token speaks for, or null for anything it cannot vouch for: wrong
    /// key or algorithm, an access token, expired, revoked, already spent, or an account that
    /// has since changed its password or gone. Never throws for a bad token.
    /// </summary>
    public async Task<SeatProof?> ReadAsync(string? token, CancellationToken ct)
    {
        if (Validate(token, checkLifetime: true) is not { } claims)
            return null;
        var (tokenId, userId, version) = claims;

        var now = Now;
        var proof = await db.LifeSeatTokens
            .AsNoTracking()
            .Where(t => t.Id == tokenId && t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now - ClockSkew)
            .Join(db.Users, t => t.UserId, u => u.Id, (t, u) => new { u.Username, u.TokenVersion })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // A password change or "sign out everywhere" bumps TokenVersion; a seat sign-in made
        // before it is withdrawn with every other session.
        if (proof is null || proof.TokenVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) != version)
            return null;

        return new SeatProof(tokenId, userId, proof.Username);
    }

    /// <summary>
    /// Spends these seat sign-ins. Returns how many were still live; fewer than asked means
    /// another request spent one first.
    /// </summary>
    public Task<int> SpendAsync(IReadOnlyCollection<Guid> tokenIds, CancellationToken ct)
    {
        var now = Now;
        return db.LifeSeatTokens
            .Where(t => tokenIds.Contains(t.Id) && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
    }

    /// <summary>
    /// Withdraws one seat sign-in — the seat signing out. Holding the token is the authority to
    /// revoke it, so this needs no session; anything unreadable is ignored.
    /// </summary>
    public async Task RevokeAsync(string? token, CancellationToken ct)
    {
        if (Validate(token, checkLifetime: false) is { } claims)
            await SpendAsync([claims.TokenId], ct).ConfigureAwait(false);
    }

    private static TimeSpan ReadLifetime(IConfiguration config)
    {
        var raw = config[LifetimeSetting];
        if (string.IsNullOrWhiteSpace(raw))
            return MaxLifetime;
        if (!TimeSpan.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var lifetime)
            || lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
            throw new ConfigurationException($"{LifetimeSetting} must be a TimeSpan above zero and at most {MaxLifetime}.");
        return lifetime;
    }

    private (Guid TokenId, Guid UserId, string Version)? Validate(string? token, bool checkLifetime)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var now = Now;
        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = tokens.SigningKey,
            ValidateIssuer = false,
            // Only seat tokens. An access token is a full-account credential and is not taken
            // as a seat's consent, even when it belongs to the same person.
            ValidateAudience = true,
            ValidAudience = TokenService.SeatAudience,
            ValidateLifetime = checkLifetime,
            // Judged against the injected clock rather than the handler's own DateTime.UtcNow,
            // so the twelve-hour boundary is testable.
            LifetimeValidator = (notBefore, expires, _, _) =>
                expires is { } exp && now <= exp.ToUniversalTime() + ClockSkew
                && (notBefore is not { } nbf || nbf.ToUniversalTime() - ClockSkew <= now),
            // Pinning the algorithm is what stops a token that declares "none" or a weaker
            // family from being taken on its own word.
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        };

        try
        {
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, parameters, out var validated);
            if (!Guid.TryParse(validated is JwtSecurityToken jwt ? jwt.Id : null, out var tokenId)
                || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return null;
            return (tokenId, userId, principal.FindFirstValue("ver") ?? "0");
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }
}

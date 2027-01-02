using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// Mints the two kinds of token this API signs, and tells them apart by audience.
/// </summary>
/// <remarks>
/// <para>
/// An <b>access token</b> (<see cref="AccessAudience"/>) is the app session: fifteen minutes
/// (longer only in Development, see <see cref="AccessMinutesSetting"/>), tied to a refresh family, accepted by every <c>[Authorize]</c> endpoint.
/// </para>
/// <para>
/// A <b>seat token</b> (<see cref="SeatAudience"/>) is a life-counter seat's proof that its
/// player agreed to have one game counted. The bearer middleware validates the audience, so a
/// seat token is refused everywhere; only <see cref="SeatTokenService"/> reads one, and it
/// refuses access tokens in turn. That separation is the point: a seat sign-in on somebody
/// else's phone must not become a session on it.
/// </para>
/// </remarks>
public sealed class TokenService
{
    public const string AccessAudience = "compleat-api";
    public const string SeatAudience = "life-match";

    /// <summary>The config key a Development run may set to lengthen the access token.</summary>
    public const string AccessMinutesSetting = "Jwt:AccessTokenMinutes";

    public const int DefaultAccessMinutes = 15;
    public const int MinAccessMinutes = 1;
    public const int MaxAccessMinutes = 480;

    private readonly SymmetricSecurityKey _key;
    private readonly TimeSpan _accessLifetime;

    public TokenService(IConfiguration config, IHostEnvironment env)
    {
        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SecretConfig.JwtSecret(config)));
        _accessLifetime = TimeSpan.FromMinutes(ReadAccessMinutes(config, env));
    }

    /// <summary>
    /// The access-token lifetime in minutes. Fifteen everywhere except Development, where
    /// <see cref="AccessMinutesSetting"/> may set it (clamped to 1..480) so a long capture
    /// run is not cut off by expiry. A missing or non-numeric value keeps the default, and
    /// every other environment ignores the setting, so it cannot widen a deployed session.
    /// </summary>
    private static int ReadAccessMinutes(IConfiguration config, IHostEnvironment env)
    {
        if (!env.IsDevelopment()
            || !int.TryParse(config[AccessMinutesSetting], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var minutes))
            return DefaultAccessMinutes;
        return Math.Clamp(minutes, MinAccessMinutes, MaxAccessMinutes);
    }

    internal SymmetricSecurityKey SigningKey => _key;

    /// <summary>
    /// For logout alone, identify a session even after access expired. Never return a
    /// principal that could authorize a request. Unreadable tokens give no session.
    /// </summary>
    internal async Task<(Guid UserId, Guid FamilyId)?> ReadForLogoutAsync(string? bearer)
    {
        if (string.IsNullOrWhiteSpace(bearer))
            return null;

        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            // Generate omits iss. A token naming any other issuer is not one we minted.
            IssuerValidator = (issuer, _, _) => string.IsNullOrEmpty(issuer)
                ? ClaimsIdentity.DefaultIssuer
                : throw new SecurityTokenInvalidIssuerException(),
            ValidAudience = AccessAudience,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            LifetimeValidator = (start, end, _, _) =>
                end.HasValue && (!start.HasValue || (start <= DateTime.UtcNow && start < end)),
        };
        var result = await new JwtSecurityTokenHandler().ValidateTokenAsync(bearer, parameters).ConfigureAwait(false);
        if (!result.IsValid
            || !Guid.TryParse(result.ClaimsIdentity.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId)
            || !Guid.TryParse(result.ClaimsIdentity.FindFirst("session")?.Value, out var family))
            return null;
        return (userId, family);
    }

    /// <summary>An access token for one refresh family. Fifteen minutes (see <see cref="ReadAccessMinutes"/>); the cookie renews it.</summary>
    public string Generate(User user, Guid sessionFamily)
    {
        var handler = new JwtSecurityTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.Username),
                new Claim("ver", user.TokenVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim("session", sessionFamily.ToString()),
            ]),
            Audience = AccessAudience,
            Expires = DateTime.UtcNow + _accessLifetime,
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256),
        };
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    /// <summary>
    /// A seat token: <see cref="SeatAudience"/>, its <c>jti</c> the id of the
    /// <see cref="LifeSeatToken"/> row that lets it be spent or revoked.
    /// </summary>
    public string GenerateSeat(User user, LifeSeatToken row)
    {
        var handler = new JwtSecurityTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("ver", user.TokenVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(JwtRegisteredClaimNames.Jti, row.Id.ToString()),
            ]),
            Audience = SeatAudience,
            // Times come from the row, which took them from the injected clock, so a test can
            // age a seat token without waiting twelve hours.
            IssuedAt = row.CreatedAt,
            NotBefore = row.CreatedAt,
            Expires = row.ExpiresAt,
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256),
        };
        return handler.WriteToken(handler.CreateToken(descriptor));
    }
}

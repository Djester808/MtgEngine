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
/// An <b>access token</b> (<see cref="AccessAudience"/>) is the app session: fifteen minutes,
/// tied to a refresh family, accepted by every <c>[Authorize]</c> endpoint.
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

    private readonly SymmetricSecurityKey _key;

    public TokenService(IConfiguration config)
    {
        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SecretConfig.JwtSecret(config)));
    }

    internal SymmetricSecurityKey SigningKey => _key;

    /// <summary>An access token for one refresh family. Fifteen minutes; the cookie renews it.</summary>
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
            Expires = DateTime.UtcNow.AddMinutes(15),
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

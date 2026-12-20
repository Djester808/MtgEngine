using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Configuration;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// How long an access token lives: fifteen minutes everywhere, except that a Development run
/// may lengthen it with <c>Jwt__AccessTokenMinutes</c> so a capture run is not cut off by expiry.
/// </summary>
public sealed class TokenServiceAccessLifetimeTests
{
    // The token's exp claim is whole seconds, so allow a little either way.
    private const double ToleranceMinutes = 0.5;

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Test")]
    public void Outside_development_the_setting_is_ignored_and_the_token_lasts_fifteen_minutes(string environment)
    {
        var minutes = LifetimeMinutes(environment, "120");

        Assert.InRange(minutes, 15 - ToleranceMinutes, 15 + ToleranceMinutes);
    }

    [Theory]
    [InlineData("120", 120)]
    [InlineData("1", 1)]
    [InlineData("480", 480)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("481", 480)]
    [InlineData("100000", 480)]
    public void In_development_the_setting_sets_the_lifetime_clamped_to_one_to_480_minutes(string setting, int expected)
    {
        var minutes = LifetimeMinutes("Development", setting);

        Assert.InRange(minutes, expected - ToleranceMinutes, expected + ToleranceMinutes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("soon")]
    [InlineData("12.5")]
    [InlineData("99999999999")]
    public void In_development_a_missing_or_invalid_setting_keeps_fifteen_minutes(string? setting)
    {
        var minutes = LifetimeMinutes("Development", setting);

        Assert.InRange(minutes, 15 - ToleranceMinutes, 15 + ToleranceMinutes);
    }

    [Fact]
    public void A_seat_token_keeps_the_lifetime_of_its_row_whatever_the_access_setting_says()
    {
        var tokens = Service("Development", "480");
        var user = new User { Username = "jace", Email = "jace@example.com" };
        var row = new LifeSeatToken { UserId = user.Id, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(2) };

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(tokens.GenerateSeat(user, row));

        Assert.InRange((jwt.ValidTo - DateTime.UtcNow).TotalMinutes, 120 - ToleranceMinutes, 120 + ToleranceMinutes);
    }

    private static double LifetimeMinutes(string environment, string? setting)
    {
        var user = new User { Username = "jace", Email = "jace@example.com" };
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(Service(environment, setting).Generate(user, Guid.NewGuid()));
        return (jwt.ValidTo - DateTime.UtcNow).TotalMinutes;
    }

    private static TokenService Service(string environment, string? setting)
    {
        var values = new Dictionary<string, string?> { ["Jwt:Secret"] = new('k', 64) };
        if (setting is not null)
            values[TokenService.AccessMinutesSetting] = setting;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new TokenService(config, new TestHostEnvironment { EnvironmentName = environment });
    }
}

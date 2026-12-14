using System.Security.Claims;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The claim reader the controllers share (#66). The 401 a missing claim becomes is proved
/// through the pipeline in <see cref="ControllerErrorEndpointTests"/>; these pin the edges the
/// pipeline cannot produce from a real token.
/// </summary>
public sealed class ClaimsPrincipalExtensionsTests
{
    private static ClaimsPrincipal With(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void A_present_claim_is_its_value()
    {
        Assert.Equal("user-1", With(new Claim(ClaimTypes.NameIdentifier, "user-1")).RequiredClaim(ClaimTypes.NameIdentifier));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_or_empty_claim_asks_the_caller_to_sign_in_again(string? value)
    {
        var user = value is null ? With() : With(new Claim(ClaimTypes.Name, value));

        var refused = Assert.Throws<AccountAuthenticationException>(() => user.RequiredClaim(ClaimTypes.Name));
        Assert.Equal("Sign in again to continue.", refused.Message);
    }
}

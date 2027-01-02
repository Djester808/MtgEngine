using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>Life-counter seat sign-ins (see <c>LIFE_COUNTER_FEATURE.md</c>).</summary>
/// <remarks>
/// Apart from <see cref="AuthController"/> so signing in to the app needs nothing from the life
/// counter. The path stays under <c>/api/auth</c>, where the client calls it.
/// Rate-limited apart from login (<see cref="RateLimitPolicies.SeatAuth"/>), so a table of
/// seat sign-ins cannot lock the device's owner out of their own.
/// </remarks>
[ApiController, Route("api/auth/seat-token"), EnableRateLimiting(RateLimitPolicies.SeatAuth)]
public sealed class SeatTokensController(ILifeMatchService matches) : ControllerBase
{
    /// <summary>Signs a player in at one life-counter seat.</summary>
    /// <remarks>
    /// Sets no cookie and opens no session: the device belongs to somebody else, and its own
    /// refresh cookie must survive every seat at the table signing in. The token can file one
    /// game and nothing else.
    /// </remarks>
    [AllowAnonymous, HttpPost, LimitSeatSignInsPerUsername]
    public async Task<ActionResult<SeatTokenResponse>> SignIn(SeatTokenRequest request, CancellationToken ct) =>
        Ok(await matches.SignInSeatAsync(request, ct).ConfigureAwait(false));

    /// <summary>A seat signing out. Holding the token is the authority; always 204.</summary>
    [AllowAnonymous, HttpPost("revoke")]
    public async Task<IActionResult> Revoke(RevokeSeatTokenRequest request, CancellationToken ct)
    {
        await matches.SignOutSeatAsync(request.Token, ct).ConfigureAwait(false);
        return NoContent();
    }
}

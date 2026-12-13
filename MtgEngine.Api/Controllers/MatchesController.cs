using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Games played on the life counter, and what they add up to.
/// </summary>
/// <remarks>
/// Not the same thing as <c>GamesController</c>: that one runs games the engine plays, and its
/// record of a game is the event log. These are games played with real cards on a real table,
/// where the only witness is the counter someone had open next to them.
/// </remarks>
[Authorize]
[ApiController]
[Route("api/matches")]
public sealed class MatchesController : ControllerBase
{
    private readonly ILifeMatchService _matches;

    public MatchesController(ILifeMatchService matches)
    {
        _matches = matches;
    }

    private Guid? CallerId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>Files a finished game.</summary>
    /// <remarks>
    /// <para>
    /// Anonymous-allowed because seat tokens cannot authenticate a request (they are refused by
    /// the bearer middleware), and a table of friends around a phone whose owner is signed out
    /// must still be able to file on its seat sign-ins. The service refuses a table with
    /// neither an app session nor a signed-in seat. Which seats count towards an account is
    /// decided by the seat tokens inside the body, never by the caller's own.
    /// </para>
    /// <para>
    /// A bearer that was sent and failed is a 401, not "nobody": the client refreshes on 401,
    /// so an owner whose fifteen-minute token lapsed mid-game is renewed instead of the game
    /// being filed under a seat player.
    /// </para>
    /// <para>
    /// Under <see cref="RateLimitPolicies.SeatAuth"/>, per client IP: filing is the last step of
    /// the seat flow and can come from a caller with no account, so it shares the budget of the
    /// seat sign-ins it spends rather than the owner's login budget.
    /// </para>
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.SeatAuth)]
    [HttpPost]
    public async Task<ActionResult<MatchRecordedDto>> Record(
        [FromBody] RecordMatchRequest request,
        CancellationToken ct)
    {
        if (Request.Headers.Authorization.Count > 0 && User.Identity?.IsAuthenticated != true)
            throw new AccountAuthenticationException("Sign in again to continue.");
        return Ok(await _matches.RecordAsync(CallerId, request, ct).ConfigureAwait(false));
    }

    /// <summary>The caller's win/loss record and their last few games.</summary>
    [HttpGet("me")]
    public async Task<ActionResult<PlayerRecordDto>> Mine(CancellationToken ct) =>
        Ok(await _matches.GetRecordAsync(CallerId ?? Guid.Empty, ct).ConfigureAwait(false));
}

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Security;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// The moderation queue (MtgEngine#139). Only accounts listed in
/// <c>Moderation:ModeratorUserIds</c> pass the policy; everyone else signed in gets 403.
/// </summary>
[ApiController]
[Authorize(Policy = ModeratorPolicy.Name)]
[Route("api/moderation")]
public sealed class ModerationController(IModerationService moderation) : ControllerBase
{
    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [HttpGet("reports")]
    public async Task<ActionResult<ReportedContentDto[]>> GetReports([FromQuery] int offset = 0, [FromQuery] int limit = 50, CancellationToken ct = default) =>
        Ok(await moderation.GetQueueAsync(offset, limit, ct));

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost("actions")]
    public async Task<ActionResult> Act([FromBody] ModerationActionRequest request, CancellationToken ct)
    {
        await moderation.ActAsync(UserId, request, ct);
        return NoContent();
    }

    [HttpGet("actions")]
    public async Task<ActionResult<ModerationActionDto[]>> GetActions([FromQuery] int offset = 0, [FromQuery] int limit = 50, CancellationToken ct = default) =>
        Ok(await moderation.GetActionsAsync(offset, limit, ct));
}

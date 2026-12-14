using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Controllers;

/// <summary>A member's report, hide and block tools (MtgEngine#139). See USER_PROFILE_FEATURE.md.</summary>
[ApiController]
[Authorize]
[Route("api/safety")]
public sealed class SafetyController(IContentSafetyService safety) : ControllerBase
{
    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost("reports")]
    public async Task<ActionResult> Report([FromBody] ReportContentRequest request, CancellationToken ct)
    {
        await safety.ReportAsync(UserId, request, ct);
        return NoContent();
    }

    [HttpGet("blocks")]
    public async Task<ActionResult<BlockedUserDto[]>> GetBlocks(CancellationToken ct) =>
        Ok(await safety.GetBlocksAsync(UserId, ct));

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPut("blocks/{username}")]
    public async Task<ActionResult> Block(string username, CancellationToken ct)
    {
        await safety.BlockAsync(UserId, username, ct);
        return NoContent();
    }

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("blocks/{username}")]
    public async Task<ActionResult> Unblock(string username, CancellationToken ct)
    {
        await safety.UnblockAsync(UserId, username, ct);
        return NoContent();
    }

    [HttpGet("hidden")]
    public async Task<ActionResult<HiddenContentDto[]>> GetHidden(CancellationToken ct) =>
        Ok(await safety.GetHiddenAsync(UserId, ct));

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPut("hidden/{kind}/{id:guid}")]
    public async Task<ActionResult> Hide(ContentKind kind, Guid id, CancellationToken ct)
    {
        await safety.HideAsync(UserId, kind, id, ct);
        return NoContent();
    }

    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("hidden/{kind}/{id:guid}")]
    public async Task<ActionResult> Unhide(ContentKind kind, Guid id, CancellationToken ct)
    {
        await safety.UnhideAsync(UserId, kind, id, ct);
        return NoContent();
    }
}

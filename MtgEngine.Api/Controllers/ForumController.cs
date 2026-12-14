using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class ForumController : ControllerBase
{
    private readonly IForumService _forum;

    private string UserId =>
        User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("User ID claim missing from token");

    private string Username =>
        User.FindFirstValue(ClaimTypes.Name)
        ?? throw new InvalidOperationException("Username claim missing from token");

    public ForumController(IForumService forum)
    {
        _forum = forum;
    }

    // ---- Public read endpoints ----

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet]
    public async Task<ActionResult<ForumPostSummaryDto[]>> GetPosts([FromQuery] int offset = 0, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var posts = await _forum.GetAllPostsAsync(offset, limit, ct);
        return Ok(posts);
    }

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("{postId:guid}")]
    public async Task<ActionResult<ForumPostDetailDto>> GetPost(Guid postId, [FromQuery] int commentOffset = 0, [FromQuery] int commentLimit = 50, CancellationToken ct = default)
    {
        var post = await _forum.GetPostAsync(postId, commentOffset, commentLimit, ct);
        if (post == null)
            return NotFound();
        return Ok(post);
    }

    // ---- Auth-required write endpoints ----


    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost]
    public async Task<ActionResult<ForumPostSummaryDto>> PublishDeck([FromBody] PublishDeckRequest request)
    {
        var post = await _forum.PublishDeckAsync(UserId, Username, request);
        return Ok(post);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("{postId:guid}")]
    public async Task<ActionResult> DeletePost(Guid postId)
    {
        var success = await _forum.DeletePostAsync(postId, UserId);
        if (!success)
            return NotFound();
        return NoContent();
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost("{postId:guid}/comments")]
    public async Task<ActionResult<ForumCommentDto>> AddComment(Guid postId, [FromBody] CreateCommentRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
            return Problem(detail: "Comment content is required", statusCode: StatusCodes.Status400BadRequest);

        var comment = await _forum.AddCommentAsync(postId, UserId, Username, request);
        return Ok(comment);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPut("{postId:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult<ForumCommentDto>> UpdateComment(Guid postId, Guid commentId, [FromBody] UpdateCommentRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
            return Problem(detail: "Comment content is required", statusCode: StatusCodes.Status400BadRequest);

        var comment = await _forum.UpdateCommentAsync(postId, commentId, UserId, request);
        if (comment == null)
            return NotFound();
        return Ok(comment);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("{postId:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult> DeleteComment(Guid postId, Guid commentId)
    {
        var success = await _forum.DeleteCommentAsync(postId, commentId, UserId);
        if (!success)
            return NotFound();
        return NoContent();
    }
}

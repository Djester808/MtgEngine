using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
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

    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    private string Username => User.RequiredClaim(ClaimTypes.Name);

    /// <summary>The signed-in reader, whose hides and blocks the public reads honour; null when anonymous.</summary>
    private string? ViewerId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    public ForumController(IForumService forum)
    {
        _forum = forum;
    }

    // ---- Public read endpoints ----

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet]
    public async Task<ActionResult<ForumPostSummaryDto[]>> GetPosts([FromQuery] int offset = 0, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var posts = await _forum.GetAllPostsAsync(offset, limit, ViewerId, ct);
        return Ok(posts);
    }

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("search")]
    public async Task<ActionResult<ForumPostPageDto>> SearchPosts([FromQuery] ForumSearchQuery query, CancellationToken ct) =>
        Ok(await _forum.SearchPostsAsync(query, ViewerId, ct));

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("{postId:guid}")]
    public async Task<ActionResult<ForumPostDetailDto>> GetPost(Guid postId, [FromQuery] int commentOffset = 0, [FromQuery] int commentLimit = 50, CancellationToken ct = default)
    {
        var post = await _forum.GetPostAsync(postId, commentOffset, commentLimit, ViewerId, ct);
        if (post == null)
            return NotFound();
        return Ok(post);
    }

    // ---- Auth-required write endpoints ----


    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost]
    public async Task<ActionResult<ForumPostSummaryDto>> PublishDeck([FromBody] PublishDeckRequest request, CancellationToken ct)
    {
        var post = await _forum.PublishDeckAsync(UserId, Username, request, ct);
        return Ok(post);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("{postId:guid}")]
    public async Task<ActionResult> DeletePost(Guid postId, CancellationToken ct)
    {
        var success = await _forum.DeletePostAsync(postId, UserId, ct);
        if (!success)
            return NotFound();
        return NoContent();
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost("{postId:guid}/copy")]
    [RequestSizeLimit(1024)]
    [ProducesResponseType(typeof(DuplicateDeckDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(DuplicateDeckDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DuplicateDeckDto>> Copy(Guid postId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow), Required(ErrorMessage = "Send a copy id.")] CopyDeckRequest request,
        [FromServices] PublishedDeckCopyService copies, CancellationToken ct)
    {
        var (deck, created) = await copies.CopyAsync(UserId, postId, request.CopyId!.Value, ct);
        return created ? CreatedAtAction(nameof(DecksController.GetDeck), "Decks", new { deckId = deck.Id }, deck) : Ok(deck);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPost("{postId:guid}/comments")]
    public async Task<ActionResult<ForumCommentDto>> AddComment(Guid postId, [FromBody] CreateCommentRequest request, CancellationToken ct)
    {
        var comment = await _forum.AddCommentAsync(postId, UserId, Username, request, ct);
        return Ok(comment);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpPut("{postId:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult<ForumCommentDto>> UpdateComment(Guid postId, Guid commentId, [FromBody] UpdateCommentRequest request, CancellationToken ct)
    {
        var comment = await _forum.UpdateCommentAsync(postId, commentId, UserId, request, ct);
        if (comment == null)
            return NotFound();
        return Ok(comment);
    }

    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.ForumWrite)]
    [HttpDelete("{postId:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult> DeleteComment(Guid postId, Guid commentId, CancellationToken ct)
    {
        var success = await _forum.DeleteCommentAsync(postId, commentId, UserId, ct);
        if (!success)
            return NotFound();
        return NoContent();
    }
}

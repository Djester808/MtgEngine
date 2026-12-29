using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Security;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>A member's own safety tools (MtgEngine#139): report, hide and block.</summary>
/// <remarks>
/// Every id here is the account id as the token's NameIdentifier carries it, the same string
/// <c>ForumPost.AuthorId</c> holds. Nothing returned names who reported or blocked anyone.
/// </remarks>
public interface IContentSafetyService
{
    /// <summary>
    /// Files one report and, for a post or comment, hides it from the reporter. A repeat
    /// report of the same target changes nothing.
    /// </summary>
    Task ReportAsync(string reporterId, ReportContentRequest request, CancellationToken ct);

    Task<BlockedUserDto[]> GetBlocksAsync(string userId, CancellationToken ct);
    Task BlockAsync(string userId, string username, CancellationToken ct);
    Task UnblockAsync(string userId, string username, CancellationToken ct);

    Task<HiddenContentDto[]> GetHiddenAsync(string userId, CancellationToken ct);
    Task HideAsync(string userId, ContentKind kind, Guid targetId, CancellationToken ct);
    Task UnhideAsync(string userId, ContentKind kind, Guid targetId, CancellationToken ct);
}

public sealed class ContentSafetyService(MtgEngineDbContext db, TimeProvider clock, IOptions<ModerationOptions> options)
    : IContentSafetyService
{
    /// <summary>Longest blocked-member or hidden-content list served.</summary>
    public const int MaxListLength = 200;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task ReportAsync(string reporterId, ReportContentRequest request, CancellationToken ct)
    {
        var (targetId, authorId) = await FindTargetAsync(request.Kind, request.TargetId, ct);
        if (string.Equals(authorId, reporterId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidRequestException("You can't report your own content.");

        if (await AlreadyReportedAsync(reporterId, request.Kind, targetId, ct))
            return;

        var since = Now.AddDays(-1);
        var filedToday = await db.ContentReports.CountAsync(r => r.ReporterId == reporterId && r.CreatedAt > since, ct);
        if (filedToday >= options.Value.MaxReportsPerDay)
            throw new InvalidResourceStateException("You've reached today's report limit.");

        db.ContentReports.Add(new ContentReport
        {
            ReporterId = reporterId,
            Kind = request.Kind,
            TargetId = targetId,
            Reason = request.Reason,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            CreatedAt = Now,
        });
        // Reporting a post or comment also hides it from the reporter, in the same save.
        if (request.Kind != ContentKind.Profile)
        {
            var contentId = Guid.Parse(targetId);
            if (!await IsHiddenAsync(reporterId, request.Kind, contentId, ct))
                db.HiddenContents.Add(new HiddenContent { UserId = reporterId, Kind = request.Kind, TargetId = contentId, HiddenAt = Now });
        }

        await SaveUnlessDoneAsync(() => AlreadyReportedAsync(reporterId, request.Kind, targetId, ct), ct);
    }

    private Task<bool> AlreadyReportedAsync(string reporterId, ContentKind kind, string targetId, CancellationToken ct) =>
        db.ContentReports.AnyAsync(r => r.ReporterId == reporterId && r.Kind == kind && r.TargetId == targetId, ct);

    /// <summary>
    /// The stored target id and its author for something that can be reported or hidden, or 404.
    /// A post or comment is named by its id, a profile by its username.
    /// </summary>
    private async Task<(string TargetId, string AuthorId)> FindTargetAsync(ContentKind kind, string target, CancellationToken ct)
    {
        string? author = null;
        string? stored = null;
        if (kind == ContentKind.Profile)
        {
            var name = target.Trim().ToLowerInvariant();
            var user = await db.Users.AsNoTracking().Where(u => u.Username == name).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
            stored = author = user?.ToString();
        }
        else if (Guid.TryParse(target, out var id))
        {
            author = kind == ContentKind.Post
                ? await db.ForumPosts.AsNoTracking().Where(p => p.Id == id).Select(p => p.AuthorId).FirstOrDefaultAsync(ct)
                : await db.ForumComments.AsNoTracking().AllowedByDeckAuthor(db)
                    .Where(c => c.Id == id).Select(c => c.AuthorId).FirstOrDefaultAsync(ct);
            stored = id.ToString();
        }

        return author is null || stored is null
            ? throw new ResourceNotFoundException("That content was not found.")
            : (stored, author);
    }

    // ---- Blocks ------------------------------------------------------------

    public async Task<BlockedUserDto[]> GetBlocksAsync(string userId, CancellationToken ct)
    {
        var blocks = await db.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == userId)
            .OrderByDescending(b => b.CreatedAt)
            .Take(MaxListLength)
            .ToListAsync(ct);
        var ids = blocks.Select(b => Guid.TryParse(b.BlockedId, out var id) ? id : Guid.Empty).ToList();
        // The users filter leaves deleted accounts out, so a block on one does not list.
        var names = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id.ToString(), u => u.Username, StringComparer.OrdinalIgnoreCase, ct);
        return [.. blocks
            .Where(b => names.ContainsKey(b.BlockedId))
            .Select(b => new BlockedUserDto { Username = names[b.BlockedId], BlockedAt = b.CreatedAt })];
    }

    public async Task BlockAsync(string userId, string username, CancellationToken ct)
    {
        var blockedId = await FindUserIdAsync(username, ct)
            ?? throw new ResourceNotFoundException("That member was not found.");
        if (string.Equals(blockedId, userId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidRequestException("You can't block yourself.");
        if (await db.UserBlocks.AnyAsync(b => b.BlockerId == userId && b.BlockedId == blockedId, ct))
            return;

        db.UserBlocks.Add(new UserBlock { BlockerId = userId, BlockedId = blockedId, CreatedAt = Now });
        await SaveUnlessDoneAsync(() => db.UserBlocks.AnyAsync(b => b.BlockerId == userId && b.BlockedId == blockedId, ct), ct);
    }

    public async Task UnblockAsync(string userId, string username, CancellationToken ct)
    {
        if (await FindUserIdAsync(username, ct) is { } blockedId)
            await db.UserBlocks.Where(b => b.BlockerId == userId && b.BlockedId == blockedId).ExecuteDeleteAsync(ct);
    }

    private async Task<string?> FindUserIdAsync(string username, CancellationToken ct)
    {
        var name = username.Trim().ToLowerInvariant();
        var id = await db.Users.AsNoTracking().Where(u => u.Username == name).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        return id?.ToString();
    }

    // ---- Hidden content ----------------------------------------------------

    public async Task<HiddenContentDto[]> GetHiddenAsync(string userId, CancellationToken ct)
    {
        // A personal hide can be undone here, but must not reveal content withheld by the
        // deck author, hidden by a moderator or deleted.
        // Own content is left out: a hide of it has no effect (#990).
        var listablePosts = db.ForumPosts.AsNoTracking().Where(p => p.AuthorId != userId);
        var listableComments = db.ForumComments.AsNoTracking()
            .AllowedByDeckAuthor(db)
            .Where(c => c.AuthorId != userId);
        // Rows that cannot be listed are dropped before the limit, so they take no place in it.
        var hidden = await db.HiddenContents.AsNoTracking()
            .Where(h => h.UserId == userId
                && ((h.Kind == ContentKind.Post && listablePosts.Any(p => p.Id == h.TargetId))
                    || (h.Kind == ContentKind.Comment && listableComments.Any(c => c.Id == h.TargetId))))
            .OrderByDescending(h => h.HiddenAt)
            .Take(MaxListLength)
            .ToListAsync(ct);

        var postIds = hidden.Where(h => h.Kind == ContentKind.Post).Select(h => h.TargetId).ToList();
        var commentIds = hidden.Where(h => h.Kind == ContentKind.Comment).Select(h => h.TargetId).ToList();
        var posts = await listablePosts
            .Where(p => postIds.Contains(p.Id))
            .Select(p => new { p.Id, p.AuthorUsername, DeckName = db.Collections.Where(c => c.Id == p.DeckId).Select(c => c.Name).FirstOrDefault() })
            .ToDictionaryAsync(p => p.Id, ct);
        var comments = await listableComments
            .Where(c => commentIds.Contains(c.Id))
            .Select(c => new { c.Id, c.ForumPostId, c.AuthorUsername, c.Content })
            .ToDictionaryAsync(c => c.Id, ct);

        var list = new List<HiddenContentDto>(hidden.Count);
        foreach (var h in hidden)
        {
            if (h.Kind == ContentKind.Post && posts.TryGetValue(h.TargetId, out var post))
                list.Add(new HiddenContentDto
                {
                    Kind = h.Kind,
                    Id = post.Id,
                    PostId = post.Id,
                    AuthorUsername = post.AuthorUsername,
                    Excerpt = ContentVisibility.Excerpt(post.DeckName ?? string.Empty),
                    HiddenAt = h.HiddenAt,
                });
            else if (h.Kind == ContentKind.Comment && comments.TryGetValue(h.TargetId, out var comment))
                list.Add(new HiddenContentDto
                {
                    Kind = h.Kind,
                    Id = comment.Id,
                    PostId = comment.ForumPostId,
                    AuthorUsername = comment.AuthorUsername,
                    Excerpt = ContentVisibility.Excerpt(comment.Content),
                    HiddenAt = h.HiddenAt,
                });
        }
        return [.. list];
    }

    public async Task HideAsync(string userId, ContentKind kind, Guid targetId, CancellationToken ct)
    {
        if (kind is not (ContentKind.Post or ContentKind.Comment))
            throw new InvalidRequestException("Only posts and comments can be hidden.");
        var (_, authorId) = await FindTargetAsync(kind, targetId.ToString(), ct);
        if (string.Equals(authorId, userId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidRequestException(kind == ContentKind.Post ? "You can't hide your own post." : "You can't hide your own comment.");
        if (await IsHiddenAsync(userId, kind, targetId, ct))
            return;

        db.HiddenContents.Add(new HiddenContent { UserId = userId, Kind = kind, TargetId = targetId, HiddenAt = Now });
        await SaveUnlessDoneAsync(() => IsHiddenAsync(userId, kind, targetId, ct), ct);
    }

    public Task UnhideAsync(string userId, ContentKind kind, Guid targetId, CancellationToken ct) =>
        db.HiddenContents.Where(h => h.UserId == userId && h.Kind == kind && h.TargetId == targetId).ExecuteDeleteAsync(ct);

    private Task<bool> IsHiddenAsync(string userId, ContentKind kind, Guid targetId, CancellationToken ct) =>
        db.HiddenContents.AnyAsync(h => h.UserId == userId && h.Kind == kind && h.TargetId == targetId, ct);

    /// <summary>
    /// Saves the pending rows. When the save fails because a concurrent request already wrote
    /// the same key (<paramref name="done"/> now holds), that request did what this one asked
    /// and the failure is success; any other failure is rethrown.
    /// </summary>
    private async Task SaveUnlessDoneAsync(Func<Task<bool>> done, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (!await done())
                throw;
        }
    }
}

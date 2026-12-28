using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// The moderation queue and the decisions taken on it (MtgEngine#139). Reached only through
/// the <c>Moderator</c> policy. Moderators see what was reported and why, never by whom.
/// </summary>
public interface IModerationService
{
    /// <summary>Open reports grouped by target, most reported first, then most recently reported.</summary>
    Task<ReportedContentDto[]> GetQueueAsync(int offset, int limit, CancellationToken ct);

    /// <summary>Hides, restores or dismisses one target, and logs the decision when it changed anything.</summary>
    Task ActAsync(string moderatorId, ModerationActionRequest request, CancellationToken ct);

    /// <summary>The audit log, newest first.</summary>
    Task<ModerationActionDto[]> GetActionsAsync(int offset, int limit, CancellationToken ct);
}

public sealed class ModerationService(MtgEngineDbContext db, TimeProvider clock) : IModerationService
{
    public const int MaxPageSize = 100;
    public const int MaxOffset = 1_000_000;

    /// <summary>Reporter notes shown per target.</summary>
    public const int MaxNotes = 10;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<ReportedContentDto[]> GetQueueAsync(int offset, int limit, CancellationToken ct)
    {
        // Unfiltered so a target a moderator already hid stays in the queue (IsHidden). The
        // existence checks below restate the deleted-deck and deleted-account filters, so a
        // target that is gone is skipped before paging rather than leaving a page short.
        var open = db.ContentReports.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.ResolvedAt == null && (
                (r.Kind == ContentKind.Post && db.ForumPosts.Any(p => p.Id.ToString().ToLower() == r.TargetId
                    && db.Collections.Any(c => c.Id == p.DeckId && c.DeletedAt == null)))
                || (r.Kind == ContentKind.Comment && db.ForumComments.Any(c => c.Id.ToString().ToLower() == r.TargetId
                    && db.ForumPosts.Any(p => p.Id == c.ForumPostId && db.Collections.Any(d => d.Id == p.DeckId && d.DeletedAt == null))))
                || (r.Kind == ContentKind.Profile && db.Users.Any(u => u.DeletedAt == null && u.Id.ToString().ToLower() == r.TargetId))));

        var groups = await open
            .GroupBy(r => new { r.Kind, r.TargetId })
            .Select(g => new
            {
                g.Key.Kind,
                g.Key.TargetId,
                Count = g.Count(),
                First = g.Min(r => r.CreatedAt),
                Last = g.Max(r => r.CreatedAt),
            })
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Last)
            .ThenBy(g => g.TargetId)
            .Skip(Math.Clamp(offset, 0, MaxOffset))
            .Take(Math.Clamp(limit, 1, MaxPageSize))
            .ToListAsync(ct);
        if (groups.Count == 0)
            return [];

        var targetIds = groups.Select(g => g.TargetId).Distinct().ToList();
        var reports = await open
            .Where(r => targetIds.Contains(r.TargetId))
            .Select(r => new { r.Kind, r.TargetId, r.Reason, r.Note, r.CreatedAt })
            .ToListAsync(ct);
        var targets = await DescribeAsync(groups.Select(g => (g.Kind, g.TargetId)).ToList(), ct);

        return [.. groups.Select(g =>
        {
            var mine = reports.Where(r => r.Kind == g.Kind && r.TargetId == g.TargetId).ToList();
            var target = targets[(g.Kind, g.TargetId)];
            return new ReportedContentDto
            {
                Kind = g.Kind,
                TargetId = g.TargetId,
                PostId = target.PostId,
                AuthorUsername = target.AuthorUsername,
                Excerpt = target.Excerpt,
                Content = target.Content,
                IsHidden = target.IsHidden,
                ReportCount = g.Count,
                Reasons = [.. mine.GroupBy(r => r.Reason)
                    .Select(r => new ReasonCountDto { Reason = r.Key, Count = r.Count() })
                    .OrderByDescending(r => r.Count).ThenBy(r => r.Reason)],
                Notes = [.. mine.Where(r => r.Note is not null)
                    .OrderByDescending(r => r.CreatedAt)
                    .Take(MaxNotes)
                    .Select(r => r.Note!)],
                FirstReportedAt = g.First,
                LastReportedAt = g.Last,
            };
        })];
    }

    private sealed record Target(Guid? PostId, string? AuthorUsername, string Excerpt, string? Content, bool IsHidden);

    /// <summary>What the queue shows of each target: unfiltered, so moderator-hidden content is described too.</summary>
    private async Task<Dictionary<(ContentKind, string), Target>> DescribeAsync(List<(ContentKind Kind, string TargetId)> keys, CancellationToken ct)
    {
        Guid[] Ids(ContentKind kind) => [.. keys.Where(k => k.Kind == kind).Select(k => Guid.Parse(k.TargetId))];
        var postIds = Ids(ContentKind.Post);
        var commentIds = Ids(ContentKind.Comment);
        var userIds = Ids(ContentKind.Profile);

        var described = new Dictionary<(ContentKind, string), Target>();
        foreach (var p in await db.ForumPosts.IgnoreQueryFilters().AsNoTracking()
            .Where(p => postIds.Contains(p.Id))
            .Select(p => new { p.Id, p.AuthorUsername, p.HiddenAt, DeckName = db.Collections.Where(c => c.Id == p.DeckId).Select(c => c.Name).FirstOrDefault() })
            .ToListAsync(ct))
            described[(ContentKind.Post, p.Id.ToString())] = new(p.Id, p.AuthorUsername, ContentVisibility.Excerpt(p.DeckName ?? string.Empty), null, p.HiddenAt != null);
        foreach (var c in await db.ForumComments.IgnoreQueryFilters().AsNoTracking()
            .Where(c => commentIds.Contains(c.Id))
            .Select(c => new { c.Id, c.ForumPostId, c.AuthorUsername, c.Content, c.HiddenAt })
            .ToListAsync(ct))
            described[(ContentKind.Comment, c.Id.ToString())] = new(c.ForumPostId, c.AuthorUsername, ContentVisibility.Excerpt(c.Content), c.Content, c.HiddenAt != null);
        foreach (var u in await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Username })
            .ToListAsync(ct))
            described[(ContentKind.Profile, u.Id.ToString())] = new(null, u.Username, u.Username, null, false);
        return described;
    }

    public async Task ActAsync(string moderatorId, ModerationActionRequest request, CancellationToken ct)
    {
        if (request.Kind == ContentKind.Profile && request.Action != ModerationActionKind.Dismiss)
            throw new InvalidRequestException("Profiles can't be hidden.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var targetId = await FindTargetAsync(request.Kind, request.TargetId, ct);
        var changed = request.Action switch
        {
            ModerationActionKind.Hide => await SetHiddenAsync(request.Kind, targetId, Now, ct),
            ModerationActionKind.Restore => await SetHiddenAsync(request.Kind, targetId, null, ct),
            _ => 0,
        };
        // Hide and Dismiss both settle the target's open reports; Restore leaves reports alone.
        var resolved = request.Action == ModerationActionKind.Restore
            ? 0
            : await db.ContentReports
                .Where(r => r.ResolvedAt == null && r.Kind == request.Kind && r.TargetId == targetId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ResolvedAt, Now), ct);

        // Idempotent: hiding a hidden target, restoring a visible one or dismissing nothing logs nothing.
        if (changed + resolved == 0)
            return;

        db.ModerationActions.Add(new ModerationAction
        {
            ModeratorId = moderatorId,
            Action = request.Action,
            Kind = request.Kind,
            TargetId = targetId,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            CreatedAt = Now,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The stored id of a target that exists, hidden or not, or 404.</summary>
    private async Task<string> FindTargetAsync(ContentKind kind, string target, CancellationToken ct)
    {
        var exists = Guid.TryParse(target, out var id) && kind switch
        {
            ContentKind.Post => await db.ForumPosts.IgnoreQueryFilters().AnyAsync(p => p.Id == id, ct),
            ContentKind.Comment => await db.ForumComments.IgnoreQueryFilters().AnyAsync(c => c.Id == id, ct),
            _ => await db.Users.AnyAsync(u => u.Id == id, ct),
        };
        return exists ? id.ToString() : throw new ResourceNotFoundException("That content was not found.");
    }

    /// <summary>Sets HiddenAt when it is not already in that state; how many rows changed.</summary>
    private Task<int> SetHiddenAsync(ContentKind kind, string targetId, DateTime? hiddenAt, CancellationToken ct)
    {
        var id = Guid.Parse(targetId);
        var hide = hiddenAt is not null;
        return kind == ContentKind.Post
            ? db.ForumPosts.IgnoreQueryFilters()
                .Where(p => p.Id == id && (p.HiddenAt == null) == hide)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.HiddenAt, hiddenAt), ct)
            : db.ForumComments.IgnoreQueryFilters()
                .Where(c => c.Id == id && (c.HiddenAt == null) == hide)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.HiddenAt, hiddenAt), ct);
    }

    public async Task<ModerationActionDto[]> GetActionsAsync(int offset, int limit, CancellationToken ct)
    {
        var actions = await db.ModerationActions.AsNoTracking()
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Skip(Math.Clamp(offset, 0, MaxOffset))
            .Take(Math.Clamp(limit, 1, MaxPageSize))
            .ToListAsync(ct);
        var ids = actions.Select(a => Guid.TryParse(a.ModeratorId, out var id) ? id : Guid.Empty).Distinct().ToList();
        // Unfiltered: the log outlives a moderator's account, which then reads by its anonymised name.
        var names = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id.ToString(), u => u.Username, StringComparer.OrdinalIgnoreCase, ct);
        return [.. actions.Select(a => new ModerationActionDto
        {
            Id = a.Id,
            ModeratorUsername = names.GetValueOrDefault(a.ModeratorId) ?? string.Empty,
            Action = a.Action,
            Kind = a.Kind,
            TargetId = a.TargetId,
            Note = a.Note,
            CreatedAt = a.CreatedAt,
        })];
    }
}

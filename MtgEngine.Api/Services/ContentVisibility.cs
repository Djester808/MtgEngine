using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// The per-viewer half of forum visibility (MtgEngine#139): what one signed-in member chose
/// not to see. The global query filters already drop deleted decks and moderator-hidden
/// content for everyone; these drop, for this viewer only, the posts and comments they hid
/// and everything by members they blocked. Applied in the query, before any paging, so a
/// page stays full.
/// </summary>
internal static class ContentVisibility
{
    /// <summary>Longest excerpt a hidden-content list or the moderation queue shows.</summary>
    public const int ExcerptLength = 140;

    /// <summary>Outgoing blocks only. The profile flag and both content queries share this direction.</summary>
    public static IQueryable<string> BlockedAuthorIds(MtgEngineDbContext db, string viewerId) =>
        db.UserBlocks.Where(b => b.BlockerId == viewerId).Select(b => b.BlockedId);

    /// <summary>Posts the viewer has not hidden, by authors they have not blocked. An anonymous viewer sees every post.</summary>
    public static IQueryable<ForumPost> VisibleTo(this IQueryable<ForumPost> posts, MtgEngineDbContext db, string? viewerId)
    {
        if (viewerId is null)
            return posts;

        var blocked = BlockedAuthorIds(db, viewerId);
        return posts.Where(p =>
            !blocked.Contains(p.AuthorId)
            && !db.HiddenContents.Any(h => h.UserId == viewerId && h.Kind == ContentKind.Post && h.TargetId == p.Id));
    }

    /// <summary>Comments the viewer has not hidden, by authors they have not blocked. An anonymous viewer sees every comment.</summary>
    public static IQueryable<ForumComment> VisibleTo(this IQueryable<ForumComment> comments, MtgEngineDbContext db, string? viewerId)
    {
        if (viewerId is null)
            return comments;

        var blocked = BlockedAuthorIds(db, viewerId);
        return comments.Where(c =>
            !blocked.Contains(c.AuthorId)
            && !db.HiddenContents.Any(h => h.UserId == viewerId && h.Kind == ContentKind.Comment && h.TargetId == c.Id));
    }

    /// <summary>The first <see cref="ExcerptLength"/> characters of <paramref name="text"/>, or all of it when shorter.</summary>
    public static string Excerpt(string text) =>
        text.Length <= ExcerptLength ? text : text[..ExcerptLength];
}

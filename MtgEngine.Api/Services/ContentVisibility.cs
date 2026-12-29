using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// Forum visibility beyond the global filters for deleted decks and moderator-hidden content.
/// Apply the deck author's blocks to comments (#290), then the viewer's personal hides and
/// blocks (#139), in the query before counting or paging.
/// </summary>
internal static class ContentVisibility
{
    /// <summary>Longest excerpt a hidden-content list or the moderation queue shows.</summary>
    public const int ExcerptLength = 140;

    /// <summary>Outgoing blocks only. The profile flag and both content queries share this direction.</summary>
    public static IQueryable<string> BlockedAuthorIds(MtgEngineDbContext db, string viewerId) =>
        db.UserBlocks.Where(b => b.BlockerId == viewerId).Select(b => b.BlockedId);

    /// <summary>
    /// Posts the viewer has not hidden, by authors they have not blocked. An anonymous viewer sees every post.
    /// A hide of the viewer's own content, stored before hiding it was refused, has no effect (#990).
    /// </summary>
    public static IQueryable<ForumPost> VisibleTo(this IQueryable<ForumPost> posts, MtgEngineDbContext db, string? viewerId)
    {
        if (viewerId is null)
            return posts;

        var blocked = BlockedAuthorIds(db, viewerId);
        return posts.Where(p =>
            !blocked.Contains(p.AuthorId)
            && (p.AuthorId == viewerId
                || !db.HiddenContents.Any(h => h.UserId == viewerId && h.Kind == ContentKind.Post && h.TargetId == p.Id)));
    }

    /// <summary>Even anonymous readers lose the blocked author's comments, only on the blocker's decks.</summary>
    public static IQueryable<ForumComment> AllowedByDeckAuthor(this IQueryable<ForumComment> comments, MtgEngineDbContext db) =>
        comments.Where(c => !db.UserBlocks.Any(b => b.BlockerId == c.ForumPost.AuthorId && b.BlockedId == c.AuthorId));

    /// <summary>
    /// Only the commenter's own history keeps comments withheld by a deck author. The viewer's
    /// personal hides and blocks still apply there, just as they do on the deck page.
    /// </summary>
    public static IQueryable<ForumComment> VisibleTo(this IQueryable<ForumComment> comments, MtgEngineDbContext db,
        string? viewerId, bool ownHistory = false)
    {
        if (!ownHistory)
            comments = comments.AllowedByDeckAuthor(db);
        if (viewerId is null)
            return comments;

        var blocked = BlockedAuthorIds(db, viewerId);
        return comments.Where(c =>
            !blocked.Contains(c.AuthorId)
            && (c.AuthorId == viewerId
                || !db.HiddenContents.Any(h => h.UserId == viewerId && h.Kind == ContentKind.Comment && h.TargetId == c.Id)));
    }

    /// <summary>The first <see cref="ExcerptLength"/> characters of <paramref name="text"/>, or all of it when shorter.</summary>
    public static string Excerpt(string text) =>
        text.Length <= ExcerptLength ? text : text[..ExcerptLength];
}

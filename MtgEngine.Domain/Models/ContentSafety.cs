namespace MtgEngine.Domain.Models;

/// <summary>What a report, a hide or a moderation action points at.</summary>
public enum ContentKind
{
    Post,
    Comment,
    Profile,
}

/// <summary>Why a member reported something. The moderation queue counts reports per reason.</summary>
public enum ReportReason
{
    Spam,
    Harassment,
    Hate,
    Explicit,
    Other,
}

/// <summary>What a moderator did to reported content.</summary>
public enum ModerationActionKind
{
    Hide,
    Restore,
    Dismiss,
}

/// <summary>
/// One member's report of a post, a comment or a profile (MtgEngine#139). A member reports a
/// target once; the first reason stands. Nothing that reads reports outside the moderation
/// service may say who filed one.
/// </summary>
public sealed class ContentReport
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ReporterId { get; set; } = string.Empty;
    public ContentKind Kind { get; set; }

    /// <summary>The post or comment id as a lower-case "D" Guid, or the reported user's id.</summary>
    public string TargetId { get; set; } = string.Empty;

    public ReportReason Reason { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>When a moderator hid the target or dismissed its reports. Null while open.</summary>
    public DateTime? ResolvedAt { get; set; }
}

/// <summary>A post or comment one member chose not to see. Affects only that member's reads.</summary>
public sealed class HiddenContent
{
    public string UserId { get; set; } = string.Empty;
    public ContentKind Kind { get; set; }
    public Guid TargetId { get; set; }
    public DateTime HiddenAt { get; set; }
}

/// <summary>
/// One member blocking another: the blocker stops seeing the blocked member's posts and
/// comments, and the blocked member cannot comment on the blocker's decks.
/// </summary>
public sealed class UserBlock
{
    public string BlockerId { get; set; } = string.Empty;
    public string BlockedId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>The audit log of moderator decisions. Kept when the moderator or the author deletes their account.</summary>
public sealed class ModerationAction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ModeratorId { get; set; } = string.Empty;
    public ModerationActionKind Action { get; set; }
    public ContentKind Kind { get; set; }
    public string TargetId { get; set; } = string.Empty;
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

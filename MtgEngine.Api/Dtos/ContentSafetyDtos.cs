using System.ComponentModel.DataAnnotations;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Dtos;

// ---- Reporting, hiding and blocking (MtgEngine#139) ----------------------
//
// No response here names a reporter or a blocker: nobody can learn who reported or blocked them.

/// <summary>
/// Report a post or comment by its id, or a profile by its username. The enums carry
/// <c>[EnumDataType]</c> so a number outside the enum is a 400, not a stored nonsense value.
/// </summary>
public sealed record ReportContentRequest(
    [EnumDataType(typeof(ContentKind))] ContentKind Kind,
    [Required, StringLength(64)] string TargetId,
    [EnumDataType(typeof(ReportReason))] ReportReason Reason,
    [StringLength(500)] string? Note = null);

/// <summary>A moderator's decision on reported content. Same caps as <see cref="ReportContentRequest"/>.</summary>
public sealed record ModerationActionRequest(
    [EnumDataType(typeof(ContentKind))] ContentKind Kind,
    [Required, StringLength(64)] string TargetId,
    [EnumDataType(typeof(ModerationActionKind))] ModerationActionKind Action,
    [StringLength(500)] string? Note = null);

public sealed record BlockedUserDto
{
    public string Username { get; init; } = string.Empty;
    public DateTime BlockedAt { get; init; }
}

/// <summary>A post or comment the caller hid, with enough of it to recognise it in a list.</summary>
public sealed record HiddenContentDto
{
    public ContentKind Kind { get; init; }
    public Guid Id { get; init; }

    /// <summary>The post itself, or the post the comment is on.</summary>
    public Guid PostId { get; init; }

    public string AuthorUsername { get; init; } = string.Empty;
    public string Excerpt { get; init; } = string.Empty;
    public DateTime HiddenAt { get; init; }
}

public sealed record ReasonCountDto
{
    public ReportReason Reason { get; init; }
    public int Count { get; init; }
}

/// <summary>One reported target in the moderation queue, with its open reports summed up.</summary>
public sealed record ReportedContentDto
{
    public ContentKind Kind { get; init; }
    public string TargetId { get; init; } = string.Empty;

    /// <summary>The post, or the post the comment is on. Null for a profile.</summary>
    public Guid? PostId { get; init; }

    public string? AuthorUsername { get; init; }
    public string Excerpt { get; init; } = string.Empty;

    /// <summary>A comment's whole text, which a block can keep off the deck page. Null for a post and a profile.</summary>
    public string? Content { get; init; }
    public bool IsHidden { get; init; }
    public int ReportCount { get; init; }
    public ReasonCountDto[] Reasons { get; init; } = [];

    /// <summary>The reporters' notes, newest first, without who wrote them.</summary>
    public string[] Notes { get; init; } = [];

    public DateTime FirstReportedAt { get; init; }
    public DateTime LastReportedAt { get; init; }
}

/// <summary>One row of the moderation audit log.</summary>
public sealed record ModerationActionDto
{
    public Guid Id { get; init; }
    public string ModeratorUsername { get; init; } = string.Empty;
    public ModerationActionKind Action { get; init; }
    public ContentKind Kind { get; init; }
    public string TargetId { get; init; } = string.Empty;
    public string? Note { get; init; }
    public DateTime CreatedAt { get; init; }
}

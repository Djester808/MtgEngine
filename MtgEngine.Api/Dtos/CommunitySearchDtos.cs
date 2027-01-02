using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>How <c>GET /api/forum/search</c> orders posts. Ties go to the newest post, then the post id.</summary>
public enum ForumSort { Newest, Comments, Cards }

/// <summary>How <c>GET /api/players</c> orders members. The unique username settles every tie.</summary>
public enum PlayerSort { Decks, Comments, Name }

/// <param name="Q">Part of a deck name or an author's username, in any case. Plain text, never a pattern.</param>
/// <param name="Formats">Only decks of these formats, in any case. None means every format.</param>
public sealed record ForumSearchQuery(
    [StringLength(100)] string? Q,
    [MaxLength(10), EachStringLength(40)] string[]? Formats,
    ForumSort Sort = ForumSort.Newest,
    int Page = 1,
    int PageSize = PageWindow.DefaultSize);

/// <param name="Q">Part of a username, display name or tagline, in any case. Plain text, never a pattern.</param>
public sealed record PlayerSearchQuery(
    [StringLength(100)] string? Q,
    PlayerSort Sort = PlayerSort.Decks,
    int Page = 1,
    int PageSize = PageWindow.DefaultSize);

/// <summary>A page of forum posts. <c>Total</c> counts every match this reader may see.</summary>
public sealed record ForumPostPageDto
{
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public ForumPostSummaryDto[] Items { get; init; } = [];
}

/// <summary>A page of community members. <c>Total</c> counts every match this reader can page to.</summary>
public sealed record PlayerPageDto
{
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public PlayerSummaryDto[] Items { get; init; } = [];
}

/// <summary>A requested page, pulled into the range the server serves.</summary>
internal readonly record struct PageWindow
{
    /// <summary>Small enough for a phone.</summary>
    public const int DefaultSize = 20;

    /// <summary>Largest page served, whatever is asked for.</summary>
    public const int MaxSize = 50;

    /// <summary>Keeps the offset at a million rows or less, so it cannot overflow.</summary>
    public const int MaxPage = 20_000;

    public PageWindow(int page, int size)
    {
        Page = Math.Clamp(page, 1, MaxPage);
        Size = Math.Clamp(size, 1, MaxSize);
    }

    public int Page { get; }
    public int Size { get; }
    public int Offset => (Page - 1) * Size;
}

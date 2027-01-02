using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public interface IForumService
{
    /// <summary>
    /// The forum list, newest first. A signed-in <paramref name="viewerId"/> does not see posts
    /// they hid or posts by members they blocked; null is an anonymous reader.
    /// </summary>
    Task<ForumPostSummaryDto[]> GetAllPostsAsync(int offset = 0, int limit = 50, string? viewerId = null, CancellationToken ct = default);

    /// <summary>A page of the posts that match, under the same visibility rules as the list.</summary>
    Task<ForumPostPageDto> SearchPostsAsync(ForumSearchQuery query, string? viewerId = null, CancellationToken ct = default);

    /// <summary>The author's posts visible to the viewer, newest first. Backs their profile.</summary>
    Task<ForumPostSummaryDto[]> GetPostsByAuthorAsync(string authorId, string? viewerId = null, CancellationToken ct = default);

    /// <summary>
    /// One post and a page of its comments, or null. Null too when the signed-in
    /// <paramref name="viewerId"/> hid the post or blocked its author; their hidden comments and
    /// comments by members they blocked are left out of the page.
    /// </summary>
    Task<ForumPostDetailDto?> GetPostAsync(Guid postId, int commentOffset = 0, int commentLimit = 50, string? viewerId = null, CancellationToken ct = default);
    Task<ForumPostSummaryDto> PublishDeckAsync(string userId, string username, PublishDeckRequest request, CancellationToken ct = default);
    Task<bool> DeletePostAsync(Guid postId, string userId, CancellationToken ct = default);
    Task<ForumCommentDto> AddCommentAsync(Guid postId, string userId, string username, CreateCommentRequest request, CancellationToken ct = default);
    Task<ForumCommentDto?> UpdateCommentAsync(Guid postId, Guid commentId, string userId, UpdateCommentRequest request, CancellationToken ct = default);
    Task<bool> DeleteCommentAsync(Guid postId, Guid commentId, string userId, CancellationToken ct = default);
}

public sealed class ForumService : IForumService
{
    private readonly MtgEngineDbContext _context;
    private readonly ICardLookup _scryfall;
    private readonly string _imageHost;

    public ForumService(MtgEngineDbContext context, ICardLookup scryfall, IOptions<ScryfallImageOptions>? images = null)
    {
        _context = context;
        _scryfall = scryfall;
        _imageHost = images?.Value.ImageHost ?? ScryfallImageOptions.DefaultHost;
    }

    public async Task<ForumPostSummaryDto[]> GetAllPostsAsync(int offset = 0, int limit = 50, string? viewerId = null, CancellationToken ct = default)
    {
        var posts = await _context.ForumPosts
            .AsNoTracking()
            .VisibleTo(_context, viewerId)
            .OrderByDescending(p => p.PublishedAt)
            .ThenBy(p => p.Id)
            .Skip(Math.Clamp(offset, 0, 1_000_000))
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(ct);

        return await SummariseAsync(posts, viewerId, ct);
    }

    public async Task<ForumPostPageDto> SearchPostsAsync(ForumSearchQuery query, string? viewerId = null, CancellationToken ct = default)
    {
        var window = new PageWindow(query.Page, query.PageSize);
        var posts = _context.ForumPosts.AsNoTracking().VisibleTo(_context, viewerId);

        // Contains is a plain substring test in SQL, so % and _ are ordinary characters.
        if (SearchTerm.From(query.Q) is var (lower, upper, typed))
            posts = posts.Where(p =>
                p.AuthorUsername.ToLower().Contains(lower)
                || _context.Collections.Any(c => c.Id == p.DeckId
                    && (c.Name.ToLower().Contains(lower) || c.Name.ToLower().Contains(upper) || c.Name.ToLower().Contains(typed))));

        if (query.Formats is { Length: > 0 })
        {
            string[] formats = [.. query.Formats.Select(f => f.ToLowerInvariant())];
            posts = posts.Where(p => _context.Collections.Any(c => c.Id == p.DeckId
                && c.Format != null && formats.Contains(c.Format.ToLower())));
        }

        // Ranked by the numbers the reader sees: their visible comments and the main board.
        var comments = _context.ForumComments.VisibleTo(_context, viewerId);
        var ranked = query.Sort switch
        {
            ForumSort.Comments => posts.OrderByDescending(p => comments.Count(c => c.ForumPostId == p.Id))
                .ThenByDescending(p => p.PublishedAt),
            ForumSort.Cards => posts.OrderByDescending(p => _context.CollectionCards
                    .Where(c => c.CollectionId == p.DeckId)
                    .Where(DeckTallies.Played)
                    .Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched))
                .ThenByDescending(p => p.PublishedAt),
            _ => posts.OrderByDescending(p => p.PublishedAt),
        };

        var total = await posts.CountAsync(ct);
        var page = await ranked.ThenBy(p => p.Id).Skip(window.Offset).Take(window.Size).ToListAsync(ct);

        return new ForumPostPageDto
        {
            Total = total,
            Page = window.Page,
            PageSize = window.Size,
            Items = await SummariseAsync(page, viewerId, ct),
        };
    }

    public async Task<ForumPostSummaryDto[]> GetPostsByAuthorAsync(string authorId, string? viewerId = null, CancellationToken ct = default)
    {
        var posts = await _context.ForumPosts
            .AsNoTracking()
            .Where(p => p.AuthorId == authorId)
            .VisibleTo(_context, viewerId)
            .OrderByDescending(p => p.PublishedAt)
            .ToListAsync(ct);

        return await SummariseAsync(posts, viewerId, ct);
    }

    /// <summary>
    /// Turns posts into summaries, resolving the deck name, cover, card count and comment
    /// count each one needs. The comment count leaves out what <paramref name="viewerId"/> hid
    /// or blocked, so it matches the comments their detail page shows (MtgEngine#139).
    /// </summary>
    /// <remarks>
    /// Shared by the forum list and the profile rather than written twice. It had already
    /// been written twice — <c>UsersController</c> carried its own copy, which is how the
    /// profile ended up showing a card count that summed only non-foil copies.
    /// </remarks>
    private async Task<ForumPostSummaryDto[]> SummariseAsync(List<ForumPost> posts, string? viewerId, CancellationToken ct)
    {
        if (posts.Count == 0)
            return [];

        var deckIds = posts.Select(p => p.DeckId).Distinct().ToArray();
        var decks = await _context.Collections
            .AsNoTracking()
            .Where(c => deckIds.Contains(c.Id) && c.IsDeck)
            .Select(c => new { c.Id, c.Name, c.CoverUri, c.Format })
            .ToListAsync(ct);

        var tallies = await DeckTallies.LoadAsync(_context, _scryfall, deckIds, ct);

        var postIds = posts.Select(p => p.Id).ToList();
        var commentCounts = await _context.ForumComments
            .AsNoTracking()
            .Where(fc => postIds.Contains(fc.ForumPostId))
            .VisibleTo(_context, viewerId)
            .GroupBy(fc => fc.ForumPostId)
            .Select(g => new { PostId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PostId, x => x.Count, ct);

        var deckMap = decks.ToDictionary(d => d.Id);

        return posts.Select(p =>
        {
            deckMap.TryGetValue(p.DeckId, out var deck);
            var tally = tallies[p.DeckId];
            return new ForumPostSummaryDto
            {
                Id = p.Id,
                DeckId = p.DeckId,
                AuthorUsername = p.AuthorUsername,
                DeckName = deck?.Name ?? "Unknown Deck",
                DeckCoverUri = deck?.CoverUri,
                DeckFormat = deck?.Format,
                Description = p.Description,
                ColorIdentity = tally.Colors,
                CardCount = tally.Main,
                SideboardCount = tally.Side,
                MaybeboardCount = tally.Maybe,
                CommentCount = commentCounts.GetValueOrDefault(p.Id),
                PublishedAt = p.PublishedAt,
            };
        }).ToArray();
    }

    public async Task<ForumPostDetailDto?> GetPostAsync(Guid postId, int commentOffset = 0, int commentLimit = 50, string? viewerId = null, CancellationToken ct = default)
    {
        var post = await _context.ForumPosts
            .AsNoTracking()
            .VisibleTo(_context, viewerId)
            .FirstOrDefaultAsync(p => p.Id == postId, ct);

        if (post == null)
            return null;

        var comments = await _context.ForumComments
            .AsNoTracking()
            .Where(c => c.ForumPostId == postId)
            .VisibleTo(_context, viewerId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Skip(Math.Clamp(commentOffset, 0, 1_000_000))
            .Take(Math.Clamp(commentLimit, 1, 200))
            .ToListAsync(ct);

        var deck = await DeckCategoryService.ReadWithCardsAsync(_context,
            _context.Collections.Where(c => c.Id == post.DeckId && c.IsDeck), ct);

        // Anonymous endpoint: the public projection only. The owner's notes, tags, condition,
        // language, acquisition date and price at add stay on the owner's deck endpoints (#24).
        var batch = new DeckTallies.Batch(_scryfall);
        PublicDeckCardDto[] cardDtos = [];
        if (deck != null)
        {
            var cardList = new List<PublicDeckCardDto>();
            foreach (var card in deck.Cards)
            {
                ct.ThrowIfCancellationRequested();
                var cardDef = card.ScryfallId is null
                    ? await batch.GetAsync(card.OracleId, ct)
                    : await _scryfall.ResolveForEntryAsync(card, ct);
                cardList.Add(DomainMapper.ToPublicDto(card, cardDef));
            }
            cardDtos = [.. cardList];
        }

        var tally = deck is null ? DeckTallies.Empty : await batch.CountAsync(deck, ct);
        var commander = await batch.GetAsync(deck?.CommanderOracleId, ct);

        return new ForumPostDetailDto
        {
            Id = post.Id,
            DeckId = post.DeckId,
            AuthorUsername = post.AuthorUsername,
            DeckName = deck?.Name ?? "Unknown Deck",
            // A copy stores this cover, so an address saved before the host rule is left out.
            DeckCoverUri = HttpUrlAttribute.IsCover(deck?.CoverUri, _imageHost) ? deck?.CoverUri : null,
            DeckFormat = deck?.Format,
            CommanderOracleId = deck?.CommanderOracleId,
            SecondaryCommanderOracleId = deck?.SecondaryCommanderOracleId,
            CommanderImageUri = commander?.ImageUriNormal,
            CommanderName = commander?.Name,
            Description = post.Description,
            ColorIdentity = tally.Colors,
            CardCount = tally.Main,
            SideboardCount = tally.Side,
            MaybeboardCount = tally.Maybe,
            PublishedAt = post.PublishedAt,
            UpdatedAt = post.UpdatedAt,
            Cards = cardDtos,
            Categories = deck is null ? [] : DeckCategoryService.Ordered(deck),
            Comments = comments
                .Select(c => new ForumCommentDto
                {
                    Id = c.Id,
                    AuthorUsername = c.AuthorUsername,
                    Content = c.Content,
                    CreatedAt = c.CreatedAt,
                    UpdatedAt = c.UpdatedAt,
                })
                .ToArray(),
        };
    }

    // Check the current address before looking up any content. Verification and address
    // changes take effect immediately, including for edits to older comments.
    private async Task EnsureEmailVerifiedAsync(string userId, CancellationToken ct)
    {
        if (!Guid.TryParse(userId, out var id) ||
            !await _context.Users.AnyAsync(u => u.Id == id && u.EmailVerifiedAt != null, ct))
            throw new EmailNotVerifiedException();
    }

    public async Task<ForumPostSummaryDto> PublishDeckAsync(string userId, string username, PublishDeckRequest request, CancellationToken ct = default)
    {
        await EnsureEmailVerifiedAsync(userId, ct);

        if (!await _context.Collections.AnyAsync(c => c.Id == request.DeckId && c.UserId == userId && c.IsDeck, ct))
            throw new ResourceNotFoundException("Deck not found");

        // Upsert: update description if post already exists for this deck. Unfiltered, so a post
        // a moderator hid is found, updated and stays hidden; filtered, republishing it inserted
        // a second post for the deck and failed on the unique DeckId index (MtgEngine#139). The
        // deck above is already the caller's own, visible deck.
        var existing = await _context.ForumPosts
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.DeckId == request.DeckId, ct);

        ForumPost post;
        if (existing != null)
        {
            existing.Description = request.Description;
            existing.UpdatedAt = DateTime.UtcNow;
            post = existing;
        }
        else
        {
            post = new ForumPost
            {
                DeckId = request.DeckId,
                AuthorId = userId,
                AuthorUsername = username,
                Description = request.Description,
            };
            _context.ForumPosts.Add(post);
        }

        // Resolve the cards before committing so a lookup failure cannot publish a deck silently.
        // mutation-gate equivalent `(await SummariseAsync([post], viewerId: null, ct)).SingleOrDefault()`: one post in gives exactly one summary.
        var summary = (await SummariseAsync([post], viewerId: null, ct)).Single();
        await _context.SaveChangesAsync(ct);
        return summary;
    }

    public async Task<bool> DeletePostAsync(Guid postId, string userId, CancellationToken ct = default)
    {
        var post = await _context.ForumPosts
            .FirstOrDefaultAsync(p => p.Id == postId && p.AuthorId == userId, ct);

        if (post == null)
            return false;

        _context.ForumPosts.Remove(post);
        await _context.SaveChangesAsync(ct);
        return true;
    }

    public async Task<ForumCommentDto> AddCommentAsync(Guid postId, string userId, string username, CreateCommentRequest request, CancellationToken ct = default)
    {
        await EnsureEmailVerifiedAsync(userId, ct);

        var postAuthorId = await _context.ForumPosts
            .Where(p => p.Id == postId)
            .Select(p => p.AuthorId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Forum post not found");

        await EnsureNotBlockedAsync(postAuthorId, userId, ct);

        var comment = new ForumComment
        {
            ForumPostId = postId,
            AuthorId = userId,
            AuthorUsername = username,
            Content = request.Content,
        };

        _context.ForumComments.Add(comment);
        await _context.SaveChangesAsync(ct);

        return new ForumCommentDto
        {
            Id = comment.Id,
            AuthorUsername = comment.AuthorUsername,
            Content = comment.Content,
            CreatedAt = comment.CreatedAt,
            UpdatedAt = comment.UpdatedAt,
        };
    }

    /// <summary>
    /// Throws 409 when the deck's author blocked <paramref name="userId"/>: the one thing a
    /// blocked member notices (MtgEngine#139). Reading the deck stays open to them.
    /// </summary>
    private async Task EnsureNotBlockedAsync(string postAuthorId, string userId, CancellationToken ct)
    {
        if (await _context.UserBlocks.AnyAsync(b => b.BlockerId == postAuthorId && b.BlockedId == userId, ct))
            throw new InvalidResourceStateException("You can't comment on this deck.");
    }

    public async Task<ForumCommentDto?> UpdateCommentAsync(Guid postId, Guid commentId, string userId, UpdateCommentRequest request, CancellationToken ct = default)
    {
        await EnsureEmailVerifiedAsync(userId, ct);

        var comment = await _context.ForumComments
            .FirstOrDefaultAsync(c => c.Id == commentId && c.ForumPostId == postId && c.AuthorId == userId, ct);

        if (comment == null)
            return null;

        // Same rule as AddCommentAsync: a member the deck's author blocked cannot rewrite an
        // older comment on it either, or the block is a create-only gate (MtgEngine#139).
        var postAuthorId = await _context.ForumPosts
            .Where(p => p.Id == postId)
            .Select(p => p.AuthorId)
            .FirstOrDefaultAsync(ct);
        if (postAuthorId is not null)
            await EnsureNotBlockedAsync(postAuthorId, userId, ct);

        comment.Content = request.Content;
        comment.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);

        return new ForumCommentDto
        {
            Id = comment.Id,
            AuthorUsername = comment.AuthorUsername,
            Content = comment.Content,
            CreatedAt = comment.CreatedAt,
            UpdatedAt = comment.UpdatedAt,
        };
    }

    public async Task<bool> DeleteCommentAsync(Guid postId, Guid commentId, string userId, CancellationToken ct = default)
    {
        var comment = await _context.ForumComments
            .FirstOrDefaultAsync(c => c.Id == commentId && c.ForumPostId == postId && c.AuthorId == userId, ct);

        if (comment == null)
            return false;

        _context.ForumComments.Remove(comment);
        await _context.SaveChangesAsync(ct);
        return true;
    }

}

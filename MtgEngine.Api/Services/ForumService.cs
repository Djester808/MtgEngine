using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public interface IForumService
{
    /// <summary>
    /// The forum list, newest first. A signed-in <paramref name="viewerId"/> does not see posts
    /// they hid or posts by members they blocked; null is an anonymous reader.
    /// </summary>
    Task<ForumPostSummaryDto[]> GetAllPostsAsync(int offset = 0, int limit = 50, string? viewerId = null, CancellationToken ct = default);

    /// <summary>Every post a user has published, newest first. Backs their profile.</summary>
    Task<ForumPostSummaryDto[]> GetPostsByAuthorAsync(string authorId, CancellationToken ct = default);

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

    private static readonly string[] ColorOrder = ["W", "U", "B", "R", "G"];

    public ForumService(MtgEngineDbContext context, ICardLookup scryfall)
    {
        _context = context;
        _scryfall = scryfall;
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

    public async Task<ForumPostSummaryDto[]> GetPostsByAuthorAsync(string authorId, CancellationToken ct = default)
    {
        var posts = await _context.ForumPosts
            .AsNoTracking()
            .Where(p => p.AuthorId == authorId)
            .OrderByDescending(p => p.PublishedAt)
            .ToListAsync(ct);

        return await SummariseAsync(posts, viewerId: null, ct);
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

        var deckIds = posts.Select(p => p.DeckId).Distinct().ToList();
        var decks = await _context.Collections
            .AsNoTracking()
            .Where(c => deckIds.Contains(c.Id) && c.IsDeck)
            .Select(c => new { c.Id, c.Name, c.CoverUri, c.Format })
            .ToListAsync(ct);

        var deckCardCounts = await _context.Collections
            .AsNoTracking()
            .Where(c => deckIds.Contains(c.Id) && c.IsDeck)
            .Select(c => new { c.Id, CardCount = c.Cards.Sum(cc => cc.Quantity + cc.QuantityFoil + cc.QuantityEtched) })
            .ToDictionaryAsync(x => x.Id, x => x.CardCount, ct);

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
            var colorIdentity = JsonSerializer.Deserialize<string[]>(p.ColorIdentityJson, (JsonSerializerOptions?)null) ?? [];
            return new ForumPostSummaryDto
            {
                Id = p.Id,
                DeckId = p.DeckId,
                AuthorUsername = p.AuthorUsername,
                DeckName = deck?.Name ?? "Unknown Deck",
                DeckCoverUri = deck?.CoverUri,
                DeckFormat = deck?.Format,
                Description = p.Description,
                ColorIdentity = colorIdentity,
                CardCount = deckCardCounts.GetValueOrDefault(p.DeckId),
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

        var deck = await _context.Collections
            .AsNoTracking()
            .Where(c => c.Id == post.DeckId && c.IsDeck)
            .Include(c => c.Cards)
            .FirstOrDefaultAsync(ct);

        // Anonymous endpoint: the public projection only. The owner's notes, tags, condition,
        // language, acquisition date and price at add stay on the owner's deck endpoints (#24).
        PublicDeckCardDto[] cardDtos = [];
        if (deck != null)
        {
            var cardList = new List<PublicDeckCardDto>();
            foreach (var card in deck.Cards)
            {
                var cardDef = await _scryfall.ResolveForEntryAsync(card, ct);
                cardList.Add(DomainMapper.ToPublicDto(card, cardDef));
            }
            cardDtos = [.. cardList];
        }

        var colorIdentity = JsonSerializer.Deserialize<string[]>(post.ColorIdentityJson, (JsonSerializerOptions?)null) ?? [];

        string? commanderImageUri = null;
        string? commanderName = null;
        if (deck?.CommanderOracleId is not null)
        {
            var cmdDef = await _scryfall.GetByOracleIdAsync(deck.CommanderOracleId, ct);
            commanderImageUri = cmdDef?.ImageUriNormal;
            commanderName = cmdDef?.Name;
        }

        return new ForumPostDetailDto
        {
            Id = post.Id,
            DeckId = post.DeckId,
            AuthorUsername = post.AuthorUsername,
            DeckName = deck?.Name ?? "Unknown Deck",
            DeckCoverUri = deck?.CoverUri,
            DeckFormat = deck?.Format,
            CommanderOracleId = deck?.CommanderOracleId,
            SecondaryCommanderOracleId = deck?.SecondaryCommanderOracleId,
            CommanderImageUri = commanderImageUri,
            CommanderName = commanderName,
            Description = post.Description,
            ColorIdentity = colorIdentity,
            PublishedAt = post.PublishedAt,
            UpdatedAt = post.UpdatedAt,
            Cards = cardDtos,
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

    public async Task<ForumPostSummaryDto> PublishDeckAsync(string userId, string username, PublishDeckRequest request, CancellationToken ct = default)
    {
        var deck = await _context.Collections
            .AsNoTracking()
            .Where(c => c.Id == request.DeckId && c.UserId == userId && c.IsDeck)
            .Include(c => c.Cards)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Deck not found");

        // Compute color identity from all cards
        var colorSet = new HashSet<string>();
        foreach (var card in deck.Cards)
        {
            var cardDef = await _scryfall.GetByOracleIdAsync(card.OracleId, ct);
            if (cardDef == null)
                continue;
            foreach (var color in cardDef.ColorIdentity)
            {
                var letter = color switch
                {
                    ManaColor.White => "W",
                    ManaColor.Blue => "U",
                    ManaColor.Black => "B",
                    ManaColor.Red => "R",
                    ManaColor.Green => "G",
                    _ => null,
                };
                if (letter != null)
                    colorSet.Add(letter);
            }
        }
        var colorIdentity = ColorOrder.Where(colorSet.Contains).ToArray();
        var colorJson = JsonSerializer.Serialize(colorIdentity);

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
            existing.ColorIdentityJson = colorJson;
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
                ColorIdentityJson = colorJson,
            };
            _context.ForumPosts.Add(post);
        }

        await _context.SaveChangesAsync(ct);

        var cardCount = deck.Cards.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched);

        return new ForumPostSummaryDto
        {
            Id = post.Id,
            DeckId = post.DeckId,
            AuthorUsername = post.AuthorUsername,
            DeckName = deck.Name,
            DeckCoverUri = deck.CoverUri,
            DeckFormat = deck.Format,
            Description = post.Description,
            ColorIdentity = colorIdentity,
            CardCount = cardCount,
            CommentCount = await _context.ForumComments.CountAsync(c => c.ForumPostId == post.Id, ct),
            PublishedAt = post.PublishedAt,
        };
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

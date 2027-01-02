using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed class PublishedDeckCopyService(
    MtgEngineDbContext db, ICardLookup cards, ICollectionService decks, IOptions<ScryfallImageOptions> images)
{
    public async Task<(DuplicateDeckDto Deck, bool Created)> CopyAsync(string userId, Guid postId, Guid copyId, CancellationToken ct)
    {
        if (copyId == Guid.Empty)
            throw new InvalidRequestException("Send a copy id.");

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{postId:N}|{copyId:N}"));
        var id = new Guid(hash.AsSpan(0, 16));
        async Task<DuplicateDeckDto?> ExistingAsync()
        {
            var existing = await db.Collections.IgnoreQueryFilters().Where(d => d.Id == id && d.UserId == userId)
                .Select(d => new { d.Name, d.FolderId, d.DeletedAt }).SingleOrDefaultAsync(ct);
            if (existing?.DeletedAt is not null)
                throw new InvalidResourceStateException("This copy was deleted. Copy the deck again.");
            return existing is null ? null : new(id, existing.Name, existing.FolderId);
        }

        // The author may have unpublished the post since the first successful request.
        if (await ExistingAsync() is { } previous)
            return (previous, false);

        Collection source;
        await using (await db.Database.BeginReadSnapshotAsync(ct))
        {
            const string missing = "Forum post not found";
            var post = await db.ForumPosts.AsNoTracking().VisibleTo(db, userId).SingleOrDefaultAsync(p => p.Id == postId, ct)
                ?? throw new ResourceNotFoundException(missing);
            if (await db.CollectionCards.CountAsync(c => c.CollectionId == post.DeckId, ct) > 1000)
                throw new InvalidResourceStateException("This deck is too large to copy.");
            source = await DeckCategoryService.ReadWithCardsAsync(db, db.Collections.Where(d => d.Id == post.DeckId && d.IsDeck), ct)
                ?? throw new ResourceNotFoundException(missing);
        }

        // The local lookups below do not wait for the catalogue: without this, a copy made while
        // it loads would be stored without prices for good.
        await cards.RequireReadyAsync(ct);

        var create = new CreateDeckRequest(
            DeckLibraryService.CopyName(source.Name),
            HttpUrlAttribute.IsCover(source.CoverUri, images.Value.ImageHost) ? source.CoverUri : null,
            source.Format,
            source.CommanderOracleId,
            source.SecondaryCommanderOracleId);
        var categories = DeckLibraryService.CopyCategories(source, id);
        var adds = new List<PreparedCardAdd>();
        var prices = new Dictionary<(bool Pinned, string Id), CardDefinition?>();
        // Stable row order also fixes which category comes first when languages merge.
        foreach (var row in source.Cards.OrderBy(c => c.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (row.Quantity == 0 && row.QuantityFoil == 0 && row.QuantityEtched == 0)
                continue;
            var key = (row.ScryfallId is not null, row.ScryfallId ?? row.OracleId);
            if (!prices.TryGetValue(key, out var card))
                prices[key] = card = row.ScryfallId is { } pin
                    ? await cards.GetLocalByScryfallIdAsync(pin, ct)
                    : await cards.GetLocalByOracleIdAsync(row.OracleId, ct);
            var add = new AddCardToCollectionRequest(
                row.OracleId,
                row.ScryfallId,
                row.Quantity,
                row.QuantityFoil,
                Board: row.Board,
                QuantityEtched: row.QuantityEtched);
            adds.Add(new(add, row.ScryfallId is null ? null : card, card, [.. row.CategoryIds.Select(old => categories[old].Id)]));
        }

        using var action = new DeckHistory(DeckChange.Copy);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // SQLite serializes writers. A racing retry can now see the first commit.
        if (await ExistingAsync() is { } concurrent)
            return (concurrent, false);
        try
        {
            await decks.CreateDeckWithCardsAsync(userId, create, adds, new(id, categories.Values), ct);
        }
        catch (DbUpdateException)
        {
            throw new InvalidResourceStateException("The deck could not be copied.");
        }
        await tx.CommitAsync(ct);
        return (new(id, create.Name, null), true);
    }
}

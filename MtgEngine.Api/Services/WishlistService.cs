using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// The wishlist (#119): cards a user wants and does not own. Adds are idempotent: a wanted count
/// is raised to the requested one and never added to, so a retried request changes nothing.
/// </summary>
public sealed class WishlistService(MtgEngineDbContext db, ICardLookup cards, ICardHistoryService history)
{
    /// <summary>The name of the wishlist created on a user's first add.</summary>
    public const string DefaultName = "Wishlist";

    // The boards that make up a deck; the maybeboard is a list of candidates, not the deck.
    private static readonly string[] DeckBoards = ["main", "side"];

    // One add at a time per user, so two concurrent first adds cannot create two wishlists or
    // collide on the unpinned-row unique index.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    public Task<WishlistAddResultDto> AddAsync(string userId, AddToWishlistRequest request, CancellationToken ct) =>
        WithUserLockAsync(userId, () => WantAsync(userId, new Dictionary<string, int> { [CardId.Normalize(request.OracleId)] = request.Quantity }, ct), ct);

    public Task<WishlistAddResultDto> AddMissingFromDeckAsync(string userId, Guid deckId, CancellationToken ct) =>
        WithUserLockAsync(userId, async () =>
        {
            var deckExists = await db.Collections.AnyAsync(c => c.Id == deckId && c.UserId == userId && c.IsDeck, ct);
            if (!deckExists)
                throw new ResourceNotFoundException("Deck not found");
            var needs = await DeckNeedsAsync(userId, deckId, ct);
            var owned = await OwnedCopiesAsync(userId, ct);
            var missing = needs
                .Select(n => (n.OracleId, Missing: n.Copies - owned.GetValueOrDefault(n.OracleId)))
                .Where(n => n.Missing > 0)
                .ToDictionary(n => n.OracleId, n => n.Missing);
            return await WantAsync(userId, missing, ct);
        }, ct);

    public async Task<WantedCardDto[]> WantedByDecksAsync(string userId, CancellationToken ct)
    {
        var needs = await DeckNeedsAsync(userId, deckId: null, ct);
        var owned = await OwnedCopiesAsync(userId, ct);
        var wanted = new List<WantedCardDto>();
        foreach (var card in needs.GroupBy(n => n.OracleId))
        {
            var have = owned.GetValueOrDefault(card.Key);
            var shortDecks = card.Where(n => n.Copies > have).OrderBy(n => n.DeckName, StringComparer.OrdinalIgnoreCase).ToArray();
            if (shortDecks.Length == 0)
                continue;
            ct.ThrowIfCancellationRequested();
            var definition = await cards.GetByOracleIdAsync(card.Key, ct);
            wanted.Add(new(card.Key, definition?.Name ?? "Unknown card", shortDecks.Max(n => n.Copies) - have,
                [.. shortDecks.Select(n => n.DeckName)]));
        }
        return [.. wanted.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.OracleId, StringComparer.Ordinal)];
    }

    private sealed record DeckNeed(string OracleId, string DeckName, int Copies);

    /// <summary>Copies of each card each deck holds on its main board and sideboard, every finish.</summary>
    private async Task<List<DeckNeed>> DeckNeedsAsync(string userId, Guid? deckId, CancellationToken ct)
    {
        var rows = await db.CollectionCards.AsNoTracking()
            .Where(c => c.Collection.UserId == userId && c.Collection.IsDeck
                && (deckId == null || c.CollectionId == deckId) && DeckBoards.Contains(c.Board))
            .GroupBy(c => new { c.CollectionId, c.Collection.Name, c.OracleId })
            .Select(g => new { g.Key.OracleId, g.Key.Name, Copies = g.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched) })
            .ToListAsync(ct);
        return [.. rows.Where(r => r.Copies > 0).Select(r => new DeckNeed(r.OracleId, r.Name, r.Copies))];
    }

    /// <summary>Owned copies per card: every non-deck collection except wishlists, every finish.</summary>
    private async Task<Dictionary<string, int>> OwnedCopiesAsync(string userId, CancellationToken ct) =>
        await db.CollectionCards.AsNoTracking()
            .Where(c => c.Collection.UserId == userId && !c.Collection.IsDeck && c.Collection.Kind != CollectionKinds.Wishlist)
            .GroupBy(c => c.OracleId)
            .Select(g => new { OracleId = g.Key, Copies = g.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched) })
            .ToDictionaryAsync(g => g.OracleId, g => g.Copies, ct);

    /// <summary>
    /// Raises each card's wanted count (its copies on every row of the wishlist) to at least the
    /// given one in one save, creating the wishlist on first use. The shortfall goes on the card's
    /// unpinned main-board nonfoil row.
    /// </summary>
    private async Task<WishlistAddResultDto> WantAsync(string userId, Dictionary<string, int> wants, CancellationToken ct)
    {
        try
        {
            return await WantOnceAsync(userId, wants, ct);
        }
        catch (DbUpdateException)
        {
            // Another request (the generic add-card route, or another tab's edit) changed the same
            // wishlist row between this read and this save, and the unpinned unique index or the
            // row's concurrency check refused the save. Start again from what is stored now: the
            // raise is idempotent, so the retry folds into the winner. A second collision is a 409.
            db.ChangeTracker.Clear();
        }
        try
        {
            return await WantOnceAsync(userId, wants, ct);
        }
        catch (DbUpdateException)
        {
            throw new InvalidResourceStateException("Your wishlist changed while saving. Try again.");
        }
    }

    private async Task<WishlistAddResultDto> WantOnceAsync(string userId, Dictionary<string, int> wants, CancellationToken ct)
    {
        var wishlist = await db.Collections
            .Where(c => c.UserId == userId && !c.IsDeck && c.Kind == CollectionKinds.Wishlist)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(ct);
        if (wishlist is null)
        {
            wishlist = new Collection(userId, DefaultName) { Kind = CollectionKinds.Wishlist };
            db.Collections.Add(wishlist);
        }
        var oracleIds = wants.Keys.ToArray();
        // Every row of the card counts toward what is already wanted: an import or the generic
        // add-card route can put pinned, foil or sideboard rows on a wishlist beside the unpinned
        // row this service keeps. Only the shortfall is added, to the unpinned main row.
        var rows = await db.CollectionCards
            .Where(c => c.CollectionId == wishlist.Id && oracleIds.Contains(c.OracleId))
            .ToListAsync(ct);
        int added = 0, unchanged = 0;
        foreach (var (oracleId, want) in wants)
        {
            var cardRows = rows.Where(r => r.OracleId == oracleId).ToList();
            var shortfall = want - cardRows.Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched);
            if (shortfall <= 0)
            {
                unchanged++;
                continue;
            }
            var row = cardRows.FirstOrDefault(r => r.ScryfallId == null && r.Board == "main");
            if (row is null)
            {
                row = new CollectionCard(wishlist.Id, oracleId, quantity: shortfall) { Collection = wishlist };
                db.CollectionCards.Add(row);
                history.Record(wishlist, row, CollectionCardEventType.Added, shortfall, 0, shortfall, 0);
            }
            else
            {
                row.Quantity += shortfall;
                history.Record(wishlist, row, CollectionCardEventType.QuantityChanged, shortfall, 0, row.Quantity, row.QuantityFoil);
            }
            added++;
        }
        if (added > 0)
            wishlist.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new(wishlist.Id, added, unchanged);
    }

    private static async Task<T> WithUserLockAsync<T>(string userId, Func<Task<T>> action, CancellationToken ct)
    {
        var gate = UserLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        { return await action(); }
        finally { gate.Release(); }
    }
}

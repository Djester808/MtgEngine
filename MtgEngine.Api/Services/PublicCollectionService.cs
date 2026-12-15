using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed class PublicCollectionService(MtgEngineDbContext db, ICardLookup cards)
{
    public async Task<bool> Visibility(Guid userId, CancellationToken ct) =>
        (await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct)
            ?? throw new ResourceNotFoundException("Account not found.")).PublicCollection;

    public async Task SetVisibility(Guid userId, bool visible, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null, ct)
            ?? throw new ResourceNotFoundException("Account not found.");
        user.PublicCollection = visible;
        await db.SaveChangesAsync(ct);
    }

    private async Task<User> SharingOwner(string username, CancellationToken ct)
    {
        if (username.Length > 64)
            throw new ResourceNotFoundException("No public collection.");
        var normalized = username.ToLowerInvariant();
        return await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Username.ToLower() == normalized
            && u.DeletedAt == null && u.PublicCollection, ct) ?? throw new ResourceNotFoundException("No public collection.");
    }

    /// <summary>
    /// The owner's trade binders (#119) as one list: card name and copies across every finish,
    /// summed over all trade-kind collections. Shared under the same opt-in as the summary.
    /// Counts are public, money is not: no price, printing, note, tag or collection name.
    /// </summary>
    public async Task<PublicTradeList> TradeList(string username, CancellationToken ct)
    {
        var owner = await SharingOwner(username, ct);
        var ownerId = owner.Id.ToString();
        var perCard = db.CollectionCards.AsNoTracking()
            .Where(c => c.Collection.UserId == ownerId && !c.Collection.IsDeck && c.Collection.Kind == CollectionKinds.Trade)
            .GroupBy(c => c.OracleId)
            .Select(g => new { OracleId = g.Key, Count = g.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched) })
            .Where(g => g.Count > 0);
        var total = await perCard.CountAsync(ct);
        // An anonymous read is bounded whatever the owner holds: the first MaxTradeCards cards by
        // oracle id, so the cut is stable between reads.
        var counts = await perCard.OrderBy(g => g.OracleId).Take(MaxTradeCards).ToListAsync(ct);
        var cardsOut = new List<PublicTradeCard>(counts.Count);
        foreach (var row in counts)
        {
            ct.ThrowIfCancellationRequested();
            // Local catalogue only: an anonymous read must never queue live Scryfall lookups.
            var card = await cards.GetLocalByOracleIdAsync(row.OracleId, ct);
            cardsOut.Add(new(row.OracleId, card?.Name ?? "Unknown card", row.Count));
        }
        return new(owner.Username, [.. cardsOut.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.OracleId, StringComparer.Ordinal)], total);
    }

    /// <summary>The most cards one shared trade list carries; <see cref="PublicTradeList.Total"/> says how many there are.</summary>
    public const int MaxTradeCards = 500;

    public async Task<PublicCollectionSummary> Summary(string username, CancellationToken ct)
    {
        var owner = await SharingOwner(username, ct);
        var ownerId = owner.Id.ToString();
        // Wishlist cards are wanted, not owned, so they are not part of the collection's counts.
        var rows = await db.CollectionCards.AsNoTracking().Where(c => c.Collection.UserId == ownerId
            && !c.Collection.IsDeck && c.Collection.Kind != CollectionKinds.Wishlist
            && c.Quantity + c.QuantityFoil + c.QuantityEtched > 0).ToListAsync(ct);
        var definitions = new Dictionary<string, CardDefinition?>();
        var colors = new Dictionary<string, int>();
        var types = new Dictionary<string, int>();
        var rarities = new Dictionary<string, int>();
        var sets = new Dictionary<string, int>();
        var curve = new Dictionary<string, int>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!definitions.TryGetValue(row.OracleId, out var card))
            {
                card = await cards.GetByOracleIdAsync(row.OracleId, ct);
                definitions[row.OracleId] = card;
            }
            var copies = row.Quantity + row.QuantityFoil + row.QuantityEtched;
            foreach (var color in card?.ColorIdentity.Select(c => c.ToString()).DefaultIfEmpty("Colorless") ?? ["Unknown"])
                Add(colors, color, copies);
            foreach (var type in (card is null ? null : MtgEngine.Api.Mapping.DomainMapper.ToDto(card).CardTypes.Select(t => t.ToString()).DefaultIfEmpty("Other")) ?? ["Unknown"])
                Add(types, type, copies);
            // Resolve pinned printing for set and rarity; no monetary data enters this projection.
            var printing = row.ScryfallId is null ? card : await cards.GetByScryfallIdAsync(row.ScryfallId, ct);
            Add(sets, printing?.SetCode ?? "Unpinned", copies);
            Add(rarities, printing?.Rarity ?? "Unknown", copies);
            Add(curve, card is null ? "Unknown" : card.Cmc >= 7 ? "7+" : card.Cmc.ToString(System.Globalization.CultureInfo.InvariantCulture), copies);
        }
        return new(rows.Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched), rows.Where(r => r.ScryfallId is not null).Select(r => r.ScryfallId).Distinct().Count(),
            rows.Select(r => r.OracleId).Distinct().Count(), Buckets(colors), Buckets(types), Buckets(rarities), Buckets(sets),
            [new("Nonfoil", rows.Sum(r => r.Quantity)), new("Foil", rows.Sum(r => r.QuantityFoil)), new("Etched", rows.Sum(r => r.QuantityEtched))], Buckets(curve));
    }
    private static void Add(Dictionary<string, int> buckets, string key, int copies) => buckets[key] = buckets.GetValueOrDefault(key) + copies;
    private static CollectionCountBucket[] Buckets(Dictionary<string, int> buckets) =>
        [.. buckets.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => new CollectionCountBucket(p.Key, p.Value))];
}

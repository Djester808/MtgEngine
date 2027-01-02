using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>Compare one deck with the owner's physical inventory, without reserving copies for other decks.</summary>
public sealed class DeckOwnershipService(MtgEngineDbContext db, ICardLookup cards)
{
    private const int MaxShortfallAttempts = 3;

    private sealed record Row(string OracleId, string? Pin, bool Maybe, int Normal, int Foil, int Etched)
    {
        public int Copies => Normal + Foil + Etched;
        public int Quantity(string finish) => finish switch { "foil" => Foil, "etched" => Etched, _ => Normal };
    }

    private sealed record Holding(Row Row, Guid CollectionId, string Name, Guid? BoxId, string? BoxName);
    private sealed record Snapshot(List<Row> Deck, ILookup<string, Holding> Owned, ILookup<string, DeckOwnershipOtherDeckDto> Others);

    public async Task<DeckOwnershipDto> GetAsync(string userId, Guid deckId, bool includeBasicLands, CancellationToken ct)
    {
        // Release the read transaction before any catalogue lookup, including a possible live fallback.
        Snapshot snapshot;
        await using (var transaction = await db.Database.BeginReadSnapshotAsync(ct))
        {
            snapshot = await ReadAsync(userId, deckId, ct);
        }
        var printings = new Dictionary<(string, string?), CardDefinition?>();
        await ResolveAsync(snapshot.Deck, printings, ct);
        var result = Compare(snapshot, printings, includeBasicLands, ct);
        var ordered = result.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.OracleId, StringComparer.Ordinal).ToArray();
        return new(deckId, ordered, Totals(ordered));
    }

    /// <summary>Read the shortfall and apply it within the same SQLite write transaction.</summary>
    internal async Task<T> WithMissingAsync<T>(string userId, Guid deckId, bool includeBasicLands,
        Func<Dictionary<string, int>, Task<T>> apply, CancellationToken ct)
    {
        // Only warm the catalogue outside the lock. If an edit introduced another selection,
        // release the writer for its lookup and read fresh quantities again.
        var deck = await ReadDeckAsync(userId, deckId, ct);
        var printings = new Dictionary<(string, string?), CardDefinition?>();
        for (var attempt = 0; attempt < MaxShortfallAttempts; attempt++)
        {
            await ResolveAsync(deck, printings, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var snapshot = await ReadAsync(userId, deckId, ct);
            deck = snapshot.Deck;
            if (deck.Any(r => !printings.ContainsKey((r.OracleId, r.Pin))))
                continue;

            var missing = Compare(snapshot, printings, includeBasicLands, ct)
                .Where(c => c.Missing > 0).ToDictionary(c => c.OracleId, c => c.Missing);
            var result = await apply(missing);
            await transaction.CommitAsync(ct);
            return result;
        }
        throw new InvalidResourceStateException("This deck kept changing while saving. Try again.");
    }

    private async Task ResolveAsync(List<Row> deck, Dictionary<(string, string?), CardDefinition?> printings, CancellationToken ct)
    {
        foreach (var row in deck.OrderBy(r => r.Pin, StringComparer.Ordinal))
        {
            var key = (row.OracleId, row.Pin);
            if (!printings.ContainsKey(key))
                printings[key] = await cards.ResolveSelectionAsync(row.OracleId, row.Pin, ct: ct);
        }
    }

    private static IEnumerable<DeckOwnershipCardDto> Compare(Snapshot snapshot,
        Dictionary<(string, string?), CardDefinition?> printings, bool includeBasicLands, CancellationToken ct)
    {
        foreach (var group in snapshot.Deck.GroupBy(r => r.OracleId))
        {
            ct.ThrowIfCancellationRequested();
            yield return CompareCard(group, snapshot.Owned[group.Key], snapshot.Others[group.Key], printings, includeBasicLands);
        }
    }

    private async Task<List<Row>> ReadDeckAsync(string userId, Guid deckId, CancellationToken ct)
    {
        var deck = await db.Collections.AsNoTracking().AsSingleQuery().WithOwnCards()
            .Where(d => d.Id == deckId && d.UserId == userId && d.IsDeck)
            .Select(d => new
            {
                Rows = d.Cards.Where(c => c.Quantity + c.QuantityFoil + c.QuantityEtched > 0)
                    .Select(c => new Row(c.OracleId, c.ScryfallId, c.Board == DeckTallies.Maybe,
                        c.Quantity, c.QuantityFoil, c.QuantityEtched)).ToList(),
            })
            .SingleOrDefaultAsync(ct) ?? throw new ResourceNotFoundException("Deck not found");
        return deck.Rows;
    }

    private async Task<Snapshot> ReadAsync(string userId, Guid deckId, CancellationToken ct)
    {
        var deck = await ReadDeckAsync(userId, deckId, ct);
        var copies = db.CollectionCards.AsNoTracking()
            .Where(c => c.Collection.UserId == userId && c.Quantity + c.QuantityFoil + c.QuantityEtched > 0);
        var ids = copies.Where(c => c.CollectionId == deckId).Select(c => c.OracleId);
        var related = copies.Where(c => c.CollectionId != deckId && ids.Contains(c.OracleId));
        var owned = await (
            from c in related
            where !c.Collection.IsDeck && c.Collection.Kind != CollectionKinds.Wishlist
            join box in db.StorageLocations.AsNoTracking().Where(l => l.UserId == userId)
                on c.StorageLocationId equals (Guid?)box.Id into boxes
            from box in boxes.DefaultIfEmpty()
                // mutation-gate equivalent `true`: an owned row's board flag is never read
            select new Holding(new Row(c.OracleId, c.ScryfallId, false, c.Quantity, c.QuantityFoil, c.QuantityEtched),
                c.CollectionId, c.Collection.Name, (Guid?)box!.Id, box!.Name))
            .ToListAsync(ct);
        var others = await related.Where(c => c.Collection.IsDeck && c.Board != DeckTallies.Maybe)
            .GroupBy(c => new { c.OracleId, c.CollectionId, c.Collection.Name })
            .Select(g => new { g.Key.OracleId, g.Key.CollectionId, g.Key.Name, Copies = g.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched) })
            .ToListAsync(ct);
        return new(deck, owned.ToLookup(h => h.Row.OracleId),
            others.ToLookup(d => d.OracleId, d => new DeckOwnershipOtherDeckDto(d.CollectionId, d.Name, d.Copies)));
    }

    private static DeckOwnershipLocationDto[] Locations(IEnumerable<Holding> holdings) =>
        [.. holdings.GroupBy(h => new { h.CollectionId, h.Name, h.BoxId, h.BoxName })
            .Select(g => new DeckOwnershipLocationDto(g.Key.CollectionId, g.Key.Name, g.Key.BoxId, g.Key.BoxName, g.Sum(h => h.Row.Copies)))
            .OrderBy(l => l.CollectionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.StorageLocationName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.CollectionId).ThenBy(l => l.StorageLocationId)];

    private static DeckOwnershipCardDto CompareCard(IGrouping<string, Row> rows, IEnumerable<Holding> holdings,
        IEnumerable<DeckOwnershipOtherDeckDto> others, Dictionary<(string, string?), CardDefinition?> printings, bool includeBasicLands)
    {
        var locations = Locations(holdings);
        var owned = locations.Sum(l => l.Copies);
        var inventory = holdings.ToLookup(h => h.Row.Pin, h => h.Row);
        var remaining = owned;
        var demand = new List<DeckMissingCopiesDto>();
        var unmatched = new List<DeckMissingCopiesDto>();
        CardDefinition? definition = null;
        bool? exact = null;

        foreach (var selection in rows.GroupBy(r => r.Pin).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var pin = selection.Key;
            var printing = printings[(rows.Key, pin)];
            definition ??= printing;
            var required = selection.Where(r => !r.Maybe).ToArray();
            if (required.Length == 0)
                continue;

            var samePrinting = inventory[pin];
            if (pin is not null)
                exact = (exact ?? true) && samePrinting.Sum(r => r.Copies) >= required.Sum(r => r.Copies);

            var prices = printing is null ? null : DomainMapper.ToDto(printing.Prices);
            foreach (var finish in CollectionFinishData.Finishes)
            {
                int copies = required.Sum(r => r.Quantity(finish));
                var line = new DeckMissingCopiesDto(pin, printing?.SetCode, printing?.CollectorNumber,
                    finish, copies, CollectionFinishData.PriceUsd(prices, finish));
                demand.Add(line);

                // Reserve only exact matches. Even an unpinned copy at the default price is interchangeable.
                int matched = pin is null ? 0 : Math.Min(copies, samePrinting.Sum(r => r.Quantity(finish)));
                remaining -= matched;
                unmatched.Add(line with { Copies = copies - matched });
            }
        }

        var needed = demand.Sum(d => d.Copies);
        var maybe = rows.Where(r => r.Maybe).Sum(r => r.Copies);
        var assumed = !includeBasicLands && definition?.IsBasicLand == true ? Math.Max(0, needed - owned) : 0;
        var missing = Math.Max(0, needed - owned - assumed);
        DeckMissingCopiesDto[] buy = missing == 0 ? [] : Allocate(unmatched, remaining);
        var unpriced = demand.Where(d => d.PriceUsd is null).Sum(d => d.Copies);
        var unpricedMissing = buy.Where(d => d.PriceUsd is null).Sum(d => d.Copies);
        return new(rows.Key, definition?.Name ?? "Unknown card", needed, maybe, owned, assumed, missing, exact,
            Price(needed, unpriced, demand.Sum(d => d.PriceUsd * d.Copies)),
            Price(missing, unpricedMissing, buy.Sum(d => d.PriceUsd * d.Copies)), unpriced, unpricedMissing,
            buy, locations, [.. others.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.DeckId)]);
    }

    private static DeckMissingCopiesDto[] Allocate(List<DeckMissingCopiesDto> unmatched, int remaining)
    {
        var buy = new List<DeckMissingCopiesDto>();
        foreach (var line in unmatched.OrderBy(d => d.PriceUsd.HasValue).ThenByDescending(d => d.PriceUsd)
            .ThenBy(d => d.ScryfallId, StringComparer.Ordinal).ThenBy(d => Array.IndexOf(CollectionFinishData.Finishes, d.Finish)))
        {
            var covered = Math.Min(remaining, line.Copies);
            remaining -= covered;
            if (covered < line.Copies)
                buy.Add(line with { Copies = line.Copies - covered });
        }
        return [.. buy.OrderBy(d => d.SetCode, StringComparer.Ordinal).ThenBy(d => d.CollectorNumber, StringComparer.Ordinal)
            .ThenBy(d => d.ScryfallId, StringComparer.Ordinal).ThenBy(d => d.Finish, StringComparer.Ordinal)];
    }

    // Nullable Sum returns zero even when every copy lacks a listing.
    private static decimal? Price(int copies, int unpriced, decimal? sum) =>
        copies > 0 && copies == unpriced ? null : sum;

    private static DeckOwnershipTotalsDto Totals(DeckOwnershipCardDto[] rows)
    {
        int needed = rows.Sum(c => c.Needed), missing = rows.Sum(c => c.Missing);
        int unpriced = rows.Sum(c => c.UnpricedCopies), unpricedMissing = rows.Sum(c => c.UnpricedMissingCopies);
        return new(needed, rows.Sum(c => c.Maybe), rows.Sum(c => c.Owned), rows.Sum(c => c.Assumed), missing,
            Price(needed, unpriced, rows.Sum(c => c.PriceUsd)), Price(missing, unpricedMissing, rows.Sum(c => c.MissingPriceUsd)),
            unpriced, unpricedMissing, [.. rows.Where(c => c.UnpricedCopies > 0).Select(c => c.Name)]);
    }
}

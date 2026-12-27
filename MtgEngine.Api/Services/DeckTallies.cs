using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>Live board totals and colour identity for a batch of saved decks.</summary>
internal static class DeckTallies
{
    internal sealed record Tally(int Main, int Side, int Maybe, string[] Colors);
    internal static readonly Tally Empty = new(0, 0, 0, []);

    private const string Side = "side";
    internal const string Maybe = "maybe";

    // Keep the most-played filter in SQL, including seeded "commander" rows on the main board.
    internal static readonly Expression<Func<CollectionCard, bool>> Played =
        c => c.Board != Side && c.Board != Maybe && c.Quantity + c.QuantityFoil + c.QuantityEtched > 0;

    internal static async Task<Dictionary<Guid, Tally>> LoadAsync(
        MtgEngineDbContext db, ICardLookup cards, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        var decks = await db.Collections.AsNoTracking().AsSingleQuery()
            .Where(d => d.IsDeck && ids.Contains(d.Id))
            .Select(d => new
            {
                d.Id,
                d.Format,
                d.CommanderOracleId,
                d.SecondaryCommanderOracleId,
                Rows = d.Cards.Select(c => new Row(c.Board, c.OracleId, c.Quantity, c.QuantityFoil, c.QuantityEtched)).ToList(),
            })
            .ToListAsync(ct);

        var batch = new Batch(cards);
        // A deck hidden between the list and this read has no visible copies or colours.
        var result = ids.Distinct().ToDictionary(id => id, _ => Empty);
        foreach (var deck in decks)
        {
            ct.ThrowIfCancellationRequested();
            result[deck.Id] = await batch.CountAsync(
                deck.Format, deck.CommanderOracleId, deck.SecondaryCommanderOracleId, deck.Rows, ct);
        }
        return result;
    }

    internal static string[] Letters(IEnumerable<ManaColor> colors) =>
        [.. colors.Where(c => c != ManaColor.Colorless).Distinct().Order().Select(c => DomainMapper.ToDto(c).ToString())];

    internal readonly record struct Row(string Board, string OracleId, int Normal, int Foil, int Etched);

    /// <summary>Cache hits and misses by oracle id, including partners shared by decks.</summary>
    internal sealed class Batch(ICardLookup cards)
    {
        private readonly Dictionary<string, CardDefinition?> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CardDefinition?> _printings = new(StringComparer.OrdinalIgnoreCase);

        internal async Task<CardDefinition?> PrintingAsync(CollectionCard row, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(row.ScryfallId))
                return await GetAsync(row.OracleId, ct);
            if (!_printings.TryGetValue(row.ScryfallId, out var printing))
                _printings[row.ScryfallId] = printing = await cards.GetByScryfallIdAsync(row.ScryfallId, ct);
            return string.Equals(printing?.OracleId, row.OracleId, StringComparison.OrdinalIgnoreCase) ? printing : null;
        }

        internal async Task<CardDefinition?> GetAsync(string? id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(id))
                return null;
            if (!_cache.TryGetValue(id, out var card))
                _cache[id] = card = await cards.GetByOracleIdAsync(id, ct);
            return card;
        }

        // Null permits a main-board fallback. A resolved colourless commander does not.
        internal async Task<HashSet<ManaColor>?> CommandersAsync(
            string? format, string? primary, string? secondary, CancellationToken ct)
        {
            if (format?.ToLowerInvariant() is not ("commander" or "brawl"))
                return null;

            var first = await GetAsync(primary, ct);
            var second = await GetAsync(secondary, ct);
            return first is null && second is null ? null : [.. first?.ColorIdentity ?? [], .. second?.ColorIdentity ?? []];
        }

        // Post detail already has the rows. Count those same copies even if the deck is edited mid-read.
        internal Task<Tally> CountAsync(Collection deck, CancellationToken ct) =>
            CountAsync(deck.Format, deck.CommanderOracleId, deck.SecondaryCommanderOracleId,
                deck.Cards.Select(c => new Row(c.Board, c.OracleId, c.Quantity, c.QuantityFoil, c.QuantityEtched)), ct);

        internal async Task<Tally> CountAsync(
            string? format, string? primary, string? secondary, IEnumerable<Row> rows, CancellationToken ct)
        {
            var commanders = await CommandersAsync(format, primary, secondary, ct);
            var colors = commanders ?? [];
            int main = 0, side = 0, maybe = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var copies = row.Normal + row.Foil + row.Etched;
                if (row.Board == Side)
                    side += copies;
                else if (row.Board == Maybe)
                    maybe += copies;
                else
                {
                    main += copies;
                    if (commanders is null && copies > 0 && await GetAsync(row.OracleId, ct) is { } card)
                        colors.UnionWith(card.ColorIdentity);
                }
            }
            return new Tally(main, side, maybe, Letters(colors));
        }
    }
}

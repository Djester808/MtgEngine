using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>One snapshot for counts, publication, prices and legality. Catalog versions are local
/// to the provider instance, so verdicts live only in this process and share its lifetime.</summary>
internal static class DeckList
{
    private const int RulesVersion = 1;
    private static readonly ConditionalWeakTable<ICardLookup, MemoryCache> Caches = new();
    private static readonly Func<CollectionCard, bool> Played = DeckTallies.Played.Compile();

    internal static async Task<DeckDto[]> ReadAsync(MtgEngineDbContext db, ICardLookup cards, string owner, CancellationToken ct)
    {
        // Avoid repeating deck notes for every joined card or fetching large finish metadata blobs.
        var version = cards.CatalogVersion;
        var decks = await DeckLibraryService.Ordered(db.Collections.AsNoTracking().AsSingleQuery()
                .Where(d => d.IsDeck && d.UserId == owner))
            .Select(d => new
            {
                Published = db.ForumPosts.Any(p => p.DeckId == d.Id),
                Deck = new Collection
                {
                    Id = d.Id,
                    Name = d.Name,
                    CoverUri = d.CoverUri,
                    Format = d.Format,
                    FolderId = d.FolderId,
                    CommanderOracleId = d.CommanderOracleId,
                    SecondaryCommanderOracleId = d.SecondaryCommanderOracleId,
                    CreatedAt = d.CreatedAt,
                    UpdatedAt = d.UpdatedAt,
                    Cards = d.Cards.Select(c => new CollectionCard
                    {
                        Board = c.Board,
                        OracleId = c.OracleId,
                        ScryfallId = c.ScryfallId,
                        Quantity = c.Quantity,
                        QuantityFoil = c.QuantityFoil,
                        QuantityEtched = c.QuantityEtched,
                    }).ToList(),
                },
            })
            .ToListAsync(ct);
        var cache = Caches.GetValue(cards, static _ => new MemoryCache(new MemoryCacheOptions { SizeLimit = 50_000 }));
        var batch = new DeckTallies.Batch(cards);
        var result = new List<DeckDto>(decks.Count);
        foreach (var item in decks)
        {
            ct.ThrowIfCancellationRequested();
            var deck = item.Deck;
            var tally = await batch.CountAsync(deck, ct);
            var rules = DeckLegality.ForFormat(deck.Format);
            var key = (deck.Id, deck.UpdatedAt, version, RulesVersion);
            int? count = cache.TryGetValue(key, out int cached) ? cached : null;
            var judge = rules is not null && !count.HasValue;
            List<(CollectionCard Row, CardDefinition? Card)>? resolved = judge ? new(deck.Cards.Count) : null;
            decimal? subtotal = null;
            var priced = 0;
            void Add(int copies, decimal? price)
            {
                if (copies > 0 && price.HasValue)
                {
                    subtotal = (subtotal ?? 0) + copies * price.Value;
                    priced += copies;
                }
            }

            foreach (var row in deck.Cards)
            {
                ct.ThrowIfCancellationRequested();
                var played = Played(row);
                var needed = judge && row.Board != DeckTallies.Maybe && rules!.NeedsDefinition(row);
                CardDefinition? card = null;
                if (played || needed)
                    card = await batch.PrintingAsync(row, ct);
                if (played)
                {
                    var prices = card is null ? null : DomainMapper.ToDto(card.Prices);
                    foreach (var finish in CollectionFinishData.Finishes)
                        Add(CollectionFinishData.Quantity(row, finish), CollectionFinishData.PriceUsd(prices, finish));
                }
                // Detail falls back to Oracle for a missing printing. Its price is still unknown.
                if (resolved is not null)
                    resolved.Add((row, needed && card is null ? await batch.GetAsync(row.OracleId, ct) : card));
            }
            if (resolved is not null)
            {
                ct.ThrowIfCancellationRequested();
                var verdict = rules!.Evaluate(deck, resolved);
                count = verdict.Issues.Length + verdict.Cards.Sum(c => c.Issues.Length);
                if (verdict.UnreadCopies == 0)
                    cache.Set(key, count.Value, new MemoryCacheEntryOptions { Size = 1 });
            }
            result.Add(new DeckDto
            {
                Id = deck.Id,
                Name = deck.Name,
                CoverUri = deck.CoverUri,
                Format = deck.Format,
                FolderId = deck.FolderId,
                CommanderOracleId = deck.CommanderOracleId,
                SecondaryCommanderOracleId = deck.SecondaryCommanderOracleId,
                CommanderName = (await batch.GetAsync(deck.CommanderOracleId, ct))?.Name,
                SecondaryCommanderName = (await batch.GetAsync(deck.SecondaryCommanderOracleId, ct))?.Name,
                IsPublished = item.Published,
                CreatedAt = deck.CreatedAt,
                UpdatedAt = deck.UpdatedAt,
                CardCount = tally.Main,
                SideboardCount = tally.Side,
                MaybeboardCount = tally.Maybe,
                ColorIdentity = tally.Colors,
                PriceUsd = subtotal,
                UnpricedCount = tally.Main - priced,
                BrokenRuleCount = count,
            });
        }
        return [.. result];
    }
}

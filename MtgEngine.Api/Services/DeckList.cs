using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>One snapshot for counts, publication, prices, covers and legality. Catalog versions are local
/// to the provider instance, so verdicts live only in this process and share its lifetime.</summary>
internal static class DeckList
{
    private const int RulesVersion = 1;
    private sealed record LegalitySummary(int BrokenRuleCount, bool IsComplete, int UnreadCopies);
    private static readonly ConditionalWeakTable<ICardLookup, MemoryCache> Caches = new();
    private static readonly Func<CollectionCard, bool> Played = DeckTallies.Played.Compile();

    private readonly record struct CoverRow(CardDefinition Card, string? Pin, decimal? Price);

    private static string? AutoCover(
        List<CoverRow> rows,
        Collection deck,
        CardDefinition? commander,
        CardDefinition? partner,
        string imageHost)
    {
        // The cover picker uses the front art crop, then the normal front image.
        string? Image(CardDefinition? card)
        {
            if (card?.ImageUriArtCrop is { } art && HttpUrlAttribute.IsCover(art, imageHost))
                return art;
            return HttpUrlAttribute.IsCover(card?.ImageUriNormal, imageHost) ? card?.ImageUriNormal : null;
        }

        string? CommanderImage(string? id, CardDefinition? fallback)
        {
            if (id is null)
                return null;
            return rows.Where(r => r.Pin is not null && string.Equals(r.Card.OracleId, id, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Pin, StringComparer.Ordinal)
                .Select(r => Image(r.Card))
                .FirstOrDefault(uri => uri is not null) ?? Image(fallback);
        }

        return CommanderImage(deck.CommanderOracleId, commander)
            ?? CommanderImage(deck.SecondaryCommanderOracleId, partner)
            ?? rows.OrderBy(r => r.Card.IsLand)
                .ThenByDescending(r => r.Price)
                .ThenBy(r => r.Card.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Card.OracleId, StringComparer.Ordinal)
                .ThenBy(r => r.Pin, StringComparer.Ordinal)
                .Select(r => Image(r.Card))
                .FirstOrDefault(uri => uri is not null);
    }

    internal static async Task<DeckDto[]> ReadAsync(
        MtgEngineDbContext db,
        ICardLookup cards,
        string owner,
        string imageHost,
        CancellationToken ct)
    {
        // Avoid repeating deck notes for every joined card or fetching large finish metadata blobs.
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
                    CommanderColor = d.CommanderColor,
                    CreatedAt = d.CreatedAt,
                    UpdatedAt = d.UpdatedAt,
                    Cards = d.Cards.Select(c => new CollectionCard(c.CollectionId, c.OracleId, c.ScryfallId,
                        c.Quantity, c.QuantityFoil, null, c.Board)
                    { QuantityEtched = c.QuantityEtched }).ToList(),
                },
            })
            .ToListAsync(ct);
        var ready = decks.All(d => d.Deck.Cards.Count == 0 && d.Deck.CommanderOracleId == null && d.Deck.SecondaryCommanderOracleId == null)
            || await cards.WaitReadyAsync(ct);
        var version = cards.CatalogVersion;
        var cache = Caches.GetValue(cards, static _ => new MemoryCache(new MemoryCacheOptions { SizeLimit = 50_000 }));
        var batch = new DeckTallies.Batch(ready ? cards : null, localOnly: true);
        var result = new List<DeckDto>(decks.Count);
        foreach (var item in decks)
        {
            ct.ThrowIfCancellationRequested();
            var deck = item.Deck;
            var tally = await batch.CountAsync(deck, ct);
            var rules = DeckLegality.ForFormat(deck.Format);
            var key = (deck.Id, deck.UpdatedAt, version, RulesVersion);
            cache.TryGetValue(key, out LegalitySummary? summary);
            var judge = rules is not null && summary is null;
            List<(CollectionCard Row, CardDefinition? Card)>? resolved = judge ? new(deck.Cards.Count) : null;
            List<CoverRow>? covers = deck.CoverUri is null ? new(deck.Cards.Count) : null;
            decimal? subtotal = null;
            var priced = 0;
            var allDefinitionsRead = true;
            foreach (var row in deck.Cards)
            {
                ct.ThrowIfCancellationRequested();
                var played = Played(row);
                var needed = judge && row.Board != DeckTallies.Maybe && rules!.NeedsDefinition(row);
                var card = played || needed ? await batch.GetAsync(row.OracleId, row.ScryfallId, ct) : null;
                resolved?.Add((row, card));
                allDefinitionsRead &= !needed || card is not null;
                if (!played || card is null)
                    continue;
                decimal? unitPrice = null;
                var prices = DomainMapper.ToDto(card.Prices);
                foreach (var finish in CollectionFinishData.Finishes)
                {
                    var copies = CollectionFinishData.Quantity(row, finish);
                    if (copies > 0 && CollectionFinishData.PriceUsd(prices, finish) is { } price)
                    {
                        subtotal = (subtotal ?? 0) + copies * price;
                        priced += copies;
                        if (unitPrice is null || price > unitPrice)
                            unitPrice = price;
                    }
                }
                covers?.Add(new CoverRow(card, row.ScryfallId, unitPrice));
            }
            if (resolved is not null)
            {
                ct.ThrowIfCancellationRequested();
                var verdict = rules!.Evaluate(deck, resolved);
                summary = new LegalitySummary(verdict.Issues.Length + verdict.Cards.Sum(c => c.Issues.Length),
                    verdict.IsComplete, verdict.UnreadCopies);
                // A fully resolved Oathbreaker deck is cacheable despite its partial rules coverage.
                if (allDefinitionsRead)
                    cache.Set(key, summary, new MemoryCacheEntryOptions { Size = 1 });
            }
            var commander = await batch.GetAsync(deck.CommanderOracleId, ct);
            var partner = await batch.GetAsync(deck.SecondaryCommanderOracleId, ct);
            result.Add(new DeckDto
            {
                Id = deck.Id,
                Name = deck.Name,
                CoverUri = deck.CoverUri,
                AutoCoverUri = covers is null ? null : AutoCover(covers, deck, commander, partner, imageHost),
                Format = deck.Format,
                FolderId = deck.FolderId,
                CommanderOracleId = deck.CommanderOracleId,
                SecondaryCommanderOracleId = deck.SecondaryCommanderOracleId,
                CommanderName = commander?.Name,
                SecondaryCommanderName = partner?.Name,
                IsPublished = item.Published,
                CreatedAt = deck.CreatedAt,
                UpdatedAt = deck.UpdatedAt,
                CardCount = tally.Main,
                SideboardCount = tally.Side,
                MaybeboardCount = tally.Maybe,
                ColorIdentity = tally.Colors,
                PriceUsd = subtotal,
                UnpricedCount = tally.Main - priced,
                BrokenRuleCount = summary?.BrokenRuleCount,
                LegalityComplete = summary?.IsComplete ?? false,
                UnreadCopies = summary?.UnreadCopies ?? 0,
            });
        }
        return [.. result];
    }
}

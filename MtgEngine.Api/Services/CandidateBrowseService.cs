using System.Globalization;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed class CandidateBrowseService(IScryfallService cards, ICandidateRanking ranking)
{
    private const int LatestSetScopeCount = 3;

    /// <summary>The 400 for a focus past its caps. Fixed text: it never echoes the focus.</summary>
    internal static readonly string FocusTooLong = string.Create(CultureInfo.InvariantCulture,
        $"Focus can have at most {AiRequestLimits.Focus} themes of {AiRequestLimits.Tag} characters each.");

    /// <param name="focus">
    /// Comma-separated themes, read only for <c>rank=synergy</c>: they reach the scoring prompt
    /// and its cache key. Capped like <see cref="SynergyBatchRequest.Focus"/>, its sibling: at
    /// most <see cref="AiRequestLimits.Focus"/> themes of <see cref="AiRequestLimits.Tag"/>
    /// characters each, which holds every deck tag plus every focus tag the client can send.
    /// </param>
    /// <param name="ct">The request's abort token: a client that leaves stops the model calls.</param>
    public async Task<CandidatePoolDto> BrowseAsync(string commanderOracleId, string? q, string? scope,
        string? types, int? cmcMin, int? cmcMax, string? focus, string? rank, int limit, int offset,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commanderOracleId))
            throw new InvalidRequestException("Choose a commander.");

        var bySynergy = string.Equals(rank, "synergy", StringComparison.OrdinalIgnoreCase);
        var focusTags = bySynergy ? FocusTags(focus) : [];

        var commander = await cards.GetByOracleIdAsync(commanderOracleId, ct);
        if (commander is null)
            throw new ResourceNotFoundException("Commander not found.");

        IReadOnlySet<string>? setCodes = null;
        bool gameChangersOnly = false;
        if (string.Equals(scope, "latest", StringComparison.OrdinalIgnoreCase))
            setCodes = await cards.GetRecentSetCodesAsync(maxSets: LatestSetScopeCount, ct: ct);
        else if (string.Equals(scope, "gamechangers", StringComparison.OrdinalIgnoreCase))
            gameChangersOnly = true;

        // Unknown type names are ignored rather than rejected: the filter is a
        // convenience, and a typo should not turn the whole browse list into an error.
        var typeFlags = CardType.None;
        foreach (var name in (types ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<CardType>(name, ignoreCase: true, out var parsed))
                typeFlags |= parsed;

        CardDefinition[] selected;
        int total;
        Dictionary<string, int> scoreOf = new(StringComparer.OrdinalIgnoreCase);

        if (bySynergy)
        {
            var ranked = await ranking.RankAsync(new RankRequest(
                commander, q, setCodes, gameChangersOnly, typeFlags, cmcMin, cmcMax,
                focusTags, Math.Clamp(limit, 1, 200), Math.Max(0, offset)), ct);

            selected = [.. ranked.Cards.Select(c => c.Card)];
            total = ranked.Total;
            foreach (var c in ranked.Cards)
                scoreOf[c.Card.OracleId] = c.Score;
        }
        else
        {
            (selected, total) = await cards.GetCandidatePoolAsync(
                commander.ColorIdentity.ToHashSet(), commander, q, setCodes, gameChangersOnly,
                typeFlags, cmcMin, cmcMax,
                Math.Clamp(limit, 1, 200), Math.Max(0, offset), ct);
        }

        var rows = await Task.WhenAll(selected.Select(async d =>
        {
            var printings = await cards.TryGetPrintingsAsync(d.OracleId, ct) ?? [];

            // Prefer the printing from the set being browsed, so a card reprinted into
            // the latest set is labelled with that set rather than its oldest one.
            var printing = printings.FirstOrDefault(p =>
                    p.SetCode is not null && setCodes?.Contains(p.SetCode) == true)
                ?? printings.FirstOrDefault();

            // The row's picture and price are those of the printing whose id it answers, which
            // is the one an add stores. The pool's card carries the oracle file's printing.
            var card = DomainMapper.ToDto(d);
            if (printing is not null)
            {
                card = card with
                {
                    SetCode = printing.SetCode,
                    CollectorNumber = printing.CollectorNumber,
                    ImageUriNormal = printing.ImageUriNormal,
                    ImageUriLarge = printing.ImageUriLarge,
                    ImageUriSmall = printing.ImageUriSmall,
                    ImageUriNormalBack = printing.ImageUriNormalBack,
                    ImageUriArtCrop = printing.ImageUriArtCrop,
                    Artist = printing.Artist,
                    FlavorText = printing.FlavorText,
                    Prices = printing.Prices,
                    Finishes = printing.Finishes,
                };
            }

            // Ranked responses carry the score, so the client renders the same number it
            // was ordered by instead of fetching it again and risking a different answer.
            return new CandidateCardDto(
                card, printing?.ScryfallId, printing?.SetCode?.ToUpperInvariant(), printing?.SetName,
                scoreOf.TryGetValue(d.OracleId, out var score) && score >= 0 ? score : null);
        }));

        return new CandidatePoolDto(total, rows);
    }

    private static string[] FocusTags(string? focus)
    {
        var tags = (focus ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tags.Length > AiRequestLimits.Focus || tags.Any(t => t.Length > AiRequestLimits.Tag))
            throw new InvalidRequestException(FocusTooLong);
        return tags;
    }
}

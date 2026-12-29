using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// One ranked list of candidates per category, ordered by synergy score.
/// </summary>
/// <remarks>
/// Selection and scoring used to be separate: a model picked the cards, and a different
/// engine scored them afterwards. The two disagreed visibly -- a category could show a 76%
/// card while the pool it was drawn from held six cards at 80-88%. Ranking here means the
/// suggestion list and the "show more" list are the same list, so the first page of one is
/// the head of the other and the percentages agree by construction.
/// </remarks>
public interface ICandidateRanking
{
    Task<RankedPool> RankAsync(RankRequest request, CancellationToken ct = default);

    /// <summary>
    /// Ranks several pools that share a commander, scoring the union of their shortlists in
    /// one pass.
    /// </summary>
    /// <remarks>
    /// Ranking four categories one at a time meant four separate scoring runs over pools
    /// that overlap heavily — the same card scored up to four times, each run waiting for
    /// the last. Collapsing them into a single fan-out is most of the difference between a
    /// twenty-second wait and a five-second one.
    /// </remarks>
    Task<IReadOnlyList<RankedPool>> RankManyAsync(IReadOnlyList<RankRequest> requests, CancellationToken ct = default);
}

/// <param name="ScoreWindow">
/// How deep into the relevance-ordered pool to score before ranking. Scoring every legal
/// card is not affordable, so the deterministic relevance order picks the shortlist and the
/// model ranks within it.
/// </param>
public sealed record RankRequest(
    CardDefinition Commander,
    string? Query = null,
    IReadOnlySet<string>? SetCodes = null,
    bool GameChangersOnly = false,
    CardType Types = CardType.None,
    int? CmcMin = null,
    int? CmcMax = null,
    IReadOnlyList<string>? Focus = null,
    int Limit = 8,
    int Offset = 0,
    int ScoreWindow = CandidateRanking.DefaultScoreWindow,
    /// <summary>
    /// A pre-resolved candidate shortlist to score and rank, bypassing the Scryfall relevance
    /// pool. Used to score the cards a commander is actually played with (EDHREC) rather than a
    /// relevance-ranked slice of the whole colour pool. Null = build the pool from Scryfall.
    /// </summary>
    IReadOnlyList<CardDefinition>? Candidates = null);

/// <param name="Total">Size of the whole pool, not just the scored window.</param>
/// <param name="Scored">How many of the pool were scored and ranked.</param>
public sealed record RankedPool(
    IReadOnlyList<RankedCard> Cards,
    int Total,
    int Scored)
{
    /// <summary>False when the scores were made without the commander analysis.</summary>
    internal bool Informed { get; init; } = true;

    /// <summary>The part of the cards to be scored that has a score; 1 is all of them.</summary>
    internal double ScoredShare { get; init; } = 1;

    /// <summary>True when the provider failed a scoring batch for this list.</summary>
    internal bool BatchFailed { get; init; }
}

public sealed record RankedCard(CardDefinition Card, int Score, string Reason);

public sealed class CandidateRanking : ICandidateRanking
{
    /// <summary>
    /// Deep enough that the top of the list is genuinely the best of the pool, shallow
    /// enough to stay affordable: at a chunk size of 8 this is a handful of parallel calls,
    /// and every one of them is cached afterwards.
    /// </summary>
    public const int DefaultScoreWindow = 60;

    /// <summary>
    /// The deepest the synergy ranker will ever score. Scoring is the expensive part, so
    /// this caps cost — and it is therefore the most a caller can page through in synergy
    /// order. The reported Total is bounded by it so the client's pager stops here instead
    /// of walking off the end of the scored window into empty pages.
    /// </summary>
    public const int MaxScoreWindow = 200;

    private readonly IScryfallService _scryfall;
    private readonly ISynergyService _synergy;
    private readonly ILogger<CandidateRanking> _logger;

    public CandidateRanking(
        IScryfallService scryfall, ISynergyService synergy, ILogger<CandidateRanking> logger)
    {
        _scryfall = scryfall;
        _synergy = synergy;
        _logger = logger;
    }

    /// <summary>One request is just the batch path with a single entry; there is one implementation.</summary>
    public async Task<RankedPool> RankAsync(RankRequest request, CancellationToken ct = default) =>
        (await RankManyAsync([request], ct))[0];

    public async Task<IReadOnlyList<RankedPool>> RankManyAsync(IReadOnlyList<RankRequest> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0)
            return [];

        // Stage 1: every shortlist. Relevance ordering is in-memory, so this is free.
        var shortlists = new List<(RankRequest Req, CardDefinition[] Cards, int Total)>(requests.Count);
        foreach (var r in requests)
        {
            // Score at least deep enough to cover the requested page (offset + limit), so
            // paging past the default window still returns results rather than dead-ending.
            var window = Math.Clamp(Math.Max(r.ScoreWindow, r.Offset + r.Limit), r.Limit, MaxScoreWindow);

            if (r.Candidates is { Count: > 0 })
            {
                // Pre-resolved pool (e.g. EDHREC): score the head of it directly. The caller
                // has already ordered it (relevance / type-interleaved), so scoring the window
                // and ranking by synergy gives the category head.
                var cards = r.Candidates.Take(window).ToArray();
                shortlists.Add((r, cards, r.Candidates.Count));
                continue;
            }

            var (poolCards, total) = await _scryfall.GetCandidatePoolAsync(
                r.Commander.ColorIdentity.ToHashSet(), r.Commander, r.Query, r.SetCodes,
                r.GameChangersOnly, r.Types, r.CmcMin, r.CmcMax, window, offset: 0, ct);

            shortlists.Add((r, poolCards, total));
        }

        // Stage 2: one scoring pass over the union. The pools overlap, so this is far less
        // work than the sum of the parts, and it is a single fan-out rather than four.
        var union = shortlists
            .SelectMany(s => s.Cards)
            .Select(c => c.OracleId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var first = requests[0];
        var (scores, informed, share, batchFailed) = await _synergy.ScoreForRankingAsync(first.Commander.OracleId, union, first.Focus, ct);

        var byId = scores.ToDictionary(s => s.OracleId, StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation(
            "Ranked {Categories} categories for {Commander} from {Union} unique candidates " +
            "({Sum} before de-duplication)",
            requests.Count, first.Commander.Name, union.Length, shortlists.Sum(s => s.Cards.Length));

        return [.. shortlists.Select(s => Rank(s.Req, s.Cards, s.Total, byId) with { Informed = informed, ScoredShare = share, BatchFailed = batchFailed })];
    }

    private static RankedPool Rank(
        RankRequest r, CardDefinition[] shortlist, int total, Dictionary<string, ScoredCardDto> byId)
    {
        var ranked = shortlist
            .Select(c => byId.TryGetValue(c.OracleId, out var s)
                ? new RankedCard(c, s.Score, s.Reason)
                : new RankedCard(c, -1, string.Empty))
            .OrderByDescending(x => x.Score)
            .ToArray();

        // Total is the pageable count, not the scored-window size: bound it by the synergy
        // cap (MaxScoreWindow), not by how deep THIS request happened to score. Reporting
        // ranked.Length instead made an offset=0 page claim only ~60 results and stopped the
        // client's pager there, even though up to MaxScoreWindow are reachable.
        return new RankedPool(
            [.. ranked.Skip(r.Offset).Take(r.Limit)],
            Math.Min(total, MaxScoreWindow),
            ranked.Length);
    }

}

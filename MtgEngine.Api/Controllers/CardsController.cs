using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class CardsController : ControllerBase
{
    // Add Cards repeats the text in name: and o: before appending the chip and commander filters.
    internal const int MaxQueryLength = 1024;

    private static void ValidateQuery(string? q)
    {
        if (q?.Length > MaxQueryLength)
            throw new InvalidRequestException($"Use at most {MaxQueryLength} characters for card search.");
    }

    private static readonly string[] SearchSorts = ["name", "cmc", "popular"];

    private static void ValidateSort(string sortBy)
    {
        if (!SearchSorts.Contains(sortBy, StringComparer.OrdinalIgnoreCase))
            throw new InvalidRequestException("Sort cards by name, cmc or popular.");
    }

    private readonly IScryfallService _scryfall;
    private readonly IPriceHistoryService _priceHistory;
    private readonly ICardHistoryService _cardHistory;

    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    public CardsController(
        IScryfallService scryfall,
        IPriceHistoryService priceHistory,
        ICardHistoryService cardHistory)
    {
        _scryfall = scryfall;
        _priceHistory = priceHistory;
        _cardHistory = cardHistory;
    }

    /// <param name="sortBy">
    /// "name" (default), "cmc", or "popular": the card data's play rank, most played first,
    /// cards without a rank last, then by name.
    /// </param>
    [HttpGet("search")]
    [ProducesResponseType<CardDto[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CardDto[]>> Search(
        [FromQuery] string q,
        [FromQuery] int limit = 60,
        [FromQuery] int offset = 0,
        [FromQuery] string sortBy = "name",
        [FromQuery] string sortDir = "asc",
        [FromQuery] bool matchCase = false,
        [FromQuery] bool matchWord = false,
        [FromQuery] bool useRegex = false,
        [FromQuery, AllowedValues(null, "includes", "only", "exactly")] string? colorMode = null,
        CancellationToken ct = default)
    {
        ValidateQuery(q);
        ValidateSort(sortBy);
        if (string.IsNullOrWhiteSpace(q))
            return Ok(Array.Empty<CardDto>());

        // Clamp like every sibling endpoint — an unclamped limit materializes and
        // serializes the whole ~30k-card corpus in one response.
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(0, offset);

        var results = await _scryfall.SearchAsync(q, limit, offset, sortBy, sortDir, matchCase, matchWord, useRegex, colorMode, ct: ct);
        return Ok(results.Select(DomainMapper.ToDeckCard).ToArray());
    }

    /// <summary>
    /// The legal card pool a suggestion category is drawn from, so the user can see more
    /// than the handful the model picked. No model involved: these are the real candidates.
    /// </summary>
    /// <param name="scope">
    /// Which category's pool to browse: "latest" for the newest sets, "gamechangers" for
    /// the official list, anything else for the whole legal pool.
    /// </param>
    /// <param name="focus">
    /// Themes the player asked to build around, comma separated. Scoring without them
    /// answers a different question and produces different percentages. Read only with
    /// <c>rank=synergy</c>, where more than 70 themes or a theme over 60 characters is a 400.
    /// </param>
    /// <param name="rank">
    /// "synergy" to order by score — the same ordering the suggestion categories use, so
    /// the first page here is exactly the category and scrolling continues the same list.
    /// Anything else keeps relevance order.
    /// </param>
    /// <remarks>
    /// <see cref="RateLimitPolicies.CandidateBrowse"/>: <c>rank=synergy</c> scores uncached cards
    /// with the model (up to <see cref="CandidateRanking.MaxScoreWindow"/> per page), so it draws
    /// on a bucket with the AI limits. Relevance pages ask the model nothing and are limited like
    /// a collection query, so searching and scrolling the panel never spends the AI budget.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.CandidateBrowse)]
    [HttpGet("candidates")]
    public async Task<ActionResult<CandidatePoolDto>> Candidates(
        [FromQuery, CardId] string commanderOracleId,
        [FromServices] CandidateBrowseService browse,
        [FromQuery] string? q = null,
        [FromQuery] string? scope = null,
        [FromQuery] string? types = null,
        [FromQuery] int? cmcMin = null,
        [FromQuery] int? cmcMax = null,
        [FromQuery] string? focus = null,
        [FromQuery] string? rank = null,
        [FromQuery] int limit = 50,
        [FromQuery] int offset = 0,
        CancellationToken ct = default)
    {
        return Ok(await browse.BrowseAsync(commanderOracleId, q, scope, types, cmcMin, cmcMax, focus, rank, limit, offset, ct));
    }

    [HttpGet("by-name")]
    public async Task<ActionResult<CardDto>> GetByName([FromQuery] string name, CancellationToken ct = default)
    {
        ValidateQuery(name);
        if (string.IsNullOrWhiteSpace(name))
            return Problem(detail: "name is required", statusCode: StatusCodes.Status400BadRequest);

        var trimmed = name.Trim();
        var card = await _scryfall.GetByNameAsync(trimmed, ct);
        if (card is not null)
            return Ok(MapToDto(card));

        // After a fuzzy lookup miss, rank literal name matches only.
        var results = await _scryfall.SearchAsync(trimmed, 1, literalName: true, ct: ct);
        if (results.Length > 0)
            return Ok(MapToDto(results[0]));

        return NotFound();
    }

    [HttpGet("sets")]
    [ProducesResponseType<SetSummaryDto[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SetSummaryDto[]>> GetSets(
        [FromQuery] string? q = null,
        [FromQuery, AllowedValues(null, "includes", "only", "exactly")] string? colorMode = null,
        [FromQuery] bool matchCase = false,
        [FromQuery] bool matchWord = false,
        [FromQuery] bool useRegex = false,
        CancellationToken ct = default)
    {
        ValidateQuery(q);
        var sets = await _scryfall.GetSetsAsync(q, colorMode, matchCase, matchWord, useRegex, ct);
        return Ok(sets);
    }

    [HttpGet("{oracleId:guid}")]
    public async Task<ActionResult<CardDto>> GetCard(string oracleId, CancellationToken ct)
    {
        var card = await _scryfall.GetByOracleIdAsync(oracleId, ct);
        if (card is null)
            return NotFound();
        return Ok(MapToDto(card));
    }

    /// <summary>Printings: usual printing first. A confirmed miss returns an empty list.</summary>
    /// <response code="502">The live printing lookup failed. Retry the same request.</response>
    [HttpGet("{oracleId:guid}/printings")]
    [ProducesResponseType<PrintingDto[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<PrintingDto[]>> GetPrintings(string oracleId, CancellationToken ct)
    {
        var printings = await _scryfall.GetPrintingsAsync(oracleId, ct);
        return Ok(printings);
    }

    /// <summary>Rulings for the card. A stored copy is served when Scryfall cannot be reached.</summary>
    /// <response code="502">The rulings, or the printing they are asked for by, could not be loaded.</response>
    [HttpGet("{oracleId:guid}/rulings")]
    [ProducesResponseType<RulingDto[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<RulingDto[]>> GetRulings(string oracleId, CancellationToken ct)
    {
        var rulings = await _scryfall.GetRulingsAsync(oracleId, ct);
        return Ok(rulings);
    }

    /// <summary>
    /// Daily price history for one printing. Empty until the printing has spent time in
    /// a collection — snapshots are only recorded for owned printings.
    /// </summary>
    [HttpGet("printings/{scryfallId:guid}/price-history")]
    public async Task<ActionResult<PricePointDto[]>> GetPriceHistory(
        string scryfallId,
        [FromQuery][Range(1, PriceHistoryService.MaxDays)] int days = 90,
        CancellationToken ct = default)
    {
        return Ok(await _priceHistory.GetHistoryAsync(scryfallId, days, ct));
    }

    /// <summary>
    /// What the current user has done with this card — added, removed, moved between
    /// collections and decks — newest first. Scoped to the caller: this is their activity,
    /// not the card's. Empty until the card is touched after history recording shipped;
    /// nothing reconstructs changes made before that.
    /// </summary>
    [HttpGet("{oracleId:guid}/history")]
    public async Task<ActionResult<CardHistoryEntryDto[]>> GetHistory(
        string oracleId,
        [FromQuery][Range(1, CardHistoryService.MaxLimit)] int limit = 100,
        CancellationToken ct = default)
    {
        return Ok(await _cardHistory.GetForCardAsync(UserId, oracleId, limit, ct));
    }

    /// <summary>Oracle card to DTO. See <see cref="DomainMapper"/>.</summary>
    private static CardDto MapToDto(CardDefinition def) => DomainMapper.ToDto(def);

}

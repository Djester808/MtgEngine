using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Community commander statistics. Browsing is public (the client's community pages
/// have no login gate), so the read actions opt out of the app's deny-by-default
/// policy individually. The one endpoint that spends money — AI suggestions — stays
/// behind authentication and the AI rate limit.
/// </summary>
[ApiController]
[Route("api/commanders")]
public sealed class CommandersController : ControllerBase
{
    private readonly ICommanderStatsService _stats;
    private readonly IScryfallService _scryfall;

    public CommandersController(
        ICommanderStatsService stats,
        IScryfallService scryfall)
    {
        _stats = stats;
        _scryfall = scryfall;
    }

    /// <summary>Top commanders ranked by number of community published decks.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet]
    public async Task<ActionResult<CommanderSummaryDto[]>> GetTopCommanders(
        [FromQuery] int limit = 50,
        [FromQuery] int sinceMonths = 0,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        sinceMonths = Math.Clamp(sinceMonths, 0, 24);
        var result = await _stats.GetTopCommandersAsync(limit, sinceMonths, ct);
        return Ok(result);
    }

    /// <summary>
    /// Searches every Commander-legal commander by name.
    /// </summary>
    /// <remarks>
    /// The ranked list at GET /api/commanders only contains commanders that already have
    /// a published deck here -- currently a few dozen -- so searching it misses almost
    /// everything. This searches the full card corpus and merges deck counts in, so a
    /// commander with no decks yet still shows up (with a count of zero).
    /// </remarks>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("search")]
    public async Task<ActionResult<CommanderSummaryDto[]>> SearchCommanders(
        [FromServices] CommanderBrowseService browse,
        [FromQuery] string? q = null,
        [FromQuery] int limit = 100,
        [FromQuery] string? set = null,
        CancellationToken ct = default)
    {
        return Ok(await browse.SearchAsync(q, limit, set, ct));
    }

    /// <summary>Profile + community deck count + top strategy tags for one commander.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("{oracleId:guid}")]
    public async Task<ActionResult<CommanderProfileDto>> GetCommanderProfile(string oracleId, CancellationToken ct)
    {
        var profile = await _stats.GetCommanderProfileAsync(oracleId, ct);
        if (profile == null)
            return NotFound();
        return Ok(profile);
    }

    /// <summary>Top cards used in community decks with this commander, sorted by inclusion %.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("{oracleId:guid}/cards")]
    public async Task<ActionResult<CommanderCardsDto>> GetCommanderCards(
        string oracleId,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var result = await _stats.GetCommanderCardsAsync(oracleId, limit, ct);
        return Ok(result);
    }

    /// <summary>Monthly deck-count history for a commander (last N months).</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("{oracleId:guid}/history")]
    public async Task<ActionResult<CommanderHistoryPointDto[]>> GetCommanderHistory(
        string oracleId,
        [FromQuery] int months = 12,
        CancellationToken ct = default)
    {
        months = Math.Clamp(months, 1, 36);
        var result = await _stats.GetCommanderHistoryAsync(oracleId, months, ct);
        return Ok(result);
    }

    /// <summary>Commanders whose decks share the most cards with this commander.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [HttpGet("{oracleId:guid}/similar")]
    public async Task<ActionResult<SimilarCommanderDto[]>> GetSimilarCommanders(
        string oracleId,
        [FromQuery] int limit = 6,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 20);
        var result = await _stats.GetSimilarCommandersAsync(oracleId, limit, ct);
        return Ok(result);
    }

    /// <summary>Community decks published for a commander, newest first.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("{oracleId:guid}/decks")]
    public async Task<ActionResult<CommanderDeckDto[]>> GetCommanderDecks(
        string oracleId,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var result = await _stats.GetCommanderDecksAsync(oracleId, limit, User.FindFirstValue(ClaimTypes.NameIdentifier), ct);
        return Ok(result);
    }

    /// <summary>AI-powered card suggestions for a commander (no specific deck required).</summary>
    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpGet("{oracleId:guid}/suggestions")]
    public async Task<ActionResult<DeckSuggestionsDto>> GetCommanderSuggestions(
        string oracleId,
        [FromServices] IDeckSuggestionsService suggestions,
        CancellationToken ct)
    {
        var card = await _scryfall.GetByOracleIdAsync(oracleId, ct);
        // Only cards that can actually head a deck get the pipeline — otherwise every
        // oracle id in the corpus is a distinct paid-generation cache key.
        if (card == null || !CommanderRules.IsCommanderEligible(card))
            return NotFound();

        var request = new DeckSuggestionsRequest
        {
            CommanderOracleId = oracleId,
            CommanderName = card.Name,
            CommanderText = card.OracleText,
            DeckCardNames = [],
        };

        return Ok(await suggestions.GetSuggestionsAsync(request, ct));
    }
}

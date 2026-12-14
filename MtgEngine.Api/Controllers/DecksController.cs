using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class DecksController : ControllerBase
{
    private readonly ICollectionService _service;
    private readonly CollectionMutationUndoService? _undo;

    private string UserId =>
        User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new InvalidOperationException("User ID claim missing from token");

    public DecksController(ICollectionService service, CollectionMutationUndoService? undo = null)
    {
        _service = service;
        _undo = undo;
    }

    [HttpGet]
    public async Task<ActionResult<DeckDto[]>> GetDecks()
    {
        var decks = await _service.GetUserDecksAsync(UserId);
        return Ok(decks);
    }

    [HttpGet("{deckId:guid}")]
    public async Task<ActionResult<DeckDetailDto>> GetDeck(Guid deckId)
    {
        var deck = await _service.GetDeckAsync(deckId, UserId);
        if (deck == null)
            return NotFound();
        return Ok(deck);
    }

    [HttpPost]
    public async Task<ActionResult<DeckDetailDto>> CreateDeck([FromBody] CreateDeckRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            return Problem(detail: "Deck name is required", statusCode: StatusCodes.Status400BadRequest);

        var deck = await _service.CreateDeckAsync(UserId, request);
        return CreatedAtAction(nameof(GetDeck), new { deckId = deck.Id }, deck);
    }

    [HttpPut("{deckId:guid}")]
    public async Task<ActionResult<DeckDetailDto>> UpdateDeck(Guid deckId, [FromBody] UpdateDeckRequest request)
    {
        // Merge patch; a blank name is refused by the service as InvalidRequestException (400).
        try
        {
            var deck = await _service.UpdateDeckAsync(deckId, UserId, request);
            return Ok(deck);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [EnableRateLimiting(RateLimitPolicies.Import)]
    [HttpPost("import")]
    public async Task<ActionResult<ImportDeckResult>> ImportDeck(
        [FromBody] ImportDeckRequest request,
        [FromServices] DeckImportService importer,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text) && string.IsNullOrWhiteSpace(request.Url))
            return Problem(detail: "Either 'text' or 'url' is required.", statusCode: StatusCodes.Status400BadRequest);
        try
        {
            var result = await importer.ImportAsync(UserId, request, ct);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (HttpRequestException ex)
        {
            return Problem(detail: $"Failed to fetch deck: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>Deletes a deck. It is hidden with its forum discussion, not removed, and the response offers Undo.</summary>
    [HttpDelete("{deckId:guid}")]
    public async Task<ActionResult> DeleteDeck(Guid deckId, CancellationToken ct)
    {
        async Task<bool> Delete() => await _service.DeleteDeckAsync(deckId, UserId) ? true : throw new ResourceNotFoundException("Deck not found.");
        if (_undo is null)
            await Delete();
        else
            CollectionUndoHeaders.Apply(Response, await _undo.RunWholeCollectionAsync(UserId, deckId, null, Delete, ct), [deckId], "delete");
        return NoContent();
    }

    // ---- Card management (reuses collection card endpoints) ----

    [HttpPost("{deckId:guid}/cards")]
    public async Task<ActionResult<CollectionCardDto>> AddCard(
        Guid deckId,
        [FromBody] AddCardToCollectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OracleId))
            return Problem(detail: "OracleId is required", statusCode: StatusCodes.Status400BadRequest);

        if (request.Quantity < 0 || request.QuantityFoil < 0 || request.Quantity + request.QuantityFoil + (request.QuantityEtched ?? 0) < 1)
            return Problem(detail: "Total quantity must be at least 1", statusCode: StatusCodes.Status400BadRequest);

        try
        {
            var result = _undo is null ? await _service.AddCardToCollectionAsync(deckId, UserId, request)
                : CollectionUndoHeaders.Apply(Response, await _undo.RunAsync(UserId, [deckId], [request.OracleId], () => _service.AddCardToCollectionAsync(deckId, UserId, request), true, HttpContext.RequestAborted), [deckId], "add");
            var (card, created) = result;
            // 201 only for a genuinely new row; incrementing an existing one is a 200.
            return created ? StatusCode(StatusCodes.Status201Created, card) : Ok(card);
        }
        catch (KeyNotFoundException)
        {
            return Problem(detail: "Deck not found", statusCode: StatusCodes.Status404NotFound);
        }
    }

    [HttpPut("{deckId:guid}/cards/{cardId:guid}")]
    public async Task<ActionResult<CollectionCardDto>> UpdateCard(
        Guid deckId,
        Guid cardId,
        [FromBody] UpdateCollectionCardRequest request)
    {
        if (request.Quantity < 0 || request.QuantityFoil < 0 || request.Quantity + request.QuantityFoil + (request.QuantityEtched ?? 0) < 1)
            return Problem(detail: "Total quantity must be at least 1", statusCode: StatusCodes.Status400BadRequest);

        try
        {
            var card = await _service.UpdateCollectionCardAsync(deckId, cardId, UserId, request);
            return Ok(card);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpDelete("{deckId:guid}/cards/{cardId:guid}")]
    public async Task<ActionResult> RemoveCard(Guid deckId, Guid cardId)
    {
        var success = await _service.RemoveCardFromCollectionAsync(deckId, cardId, UserId);
        if (!success)
            return NotFound();
        return NoContent();
    }

    // ---- Deck suggestions ------------------------------------------

    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("suggestions")]
    public async Task<ActionResult<DeckSuggestionsDto>> GetSuggestions(
        [FromBody] DeckSuggestionsRequest request,
        [FromServices] IDeckSuggestionsService suggestionsService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
            return Problem(detail: "CommanderOracleId is required", statusCode: StatusCodes.Status400BadRequest);

        var result = await suggestionsService.GetSuggestionsAsync(request, ct);
        return Ok(result);
    }

    /// <summary>
    /// Server-Sent-Events variant of <see cref="GetSuggestions"/>. Emits coarse "stage" events
    /// and a provisional "cards" event while building, then a single "final" event with the
    /// validated result (or an "error" event). On a cache hit only "final" is sent.
    /// </summary>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("suggestions/stream")]
    public async Task GetSuggestionsStream(
        [FromBody] DeckSuggestionsRequest request,
        [FromServices] IDeckSuggestionsService suggestionsService,
        CancellationToken ct)
    {
        // Validation failures are ordinary HTTP errors — only a valid request becomes
        // an event stream. (A 200 + SSE "error" event hid the failure from anything
        // that reads status codes.)
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Detail = "CommanderOracleId is required",
                    Status = StatusCodes.Status400BadRequest,
                },
                ct);
            return;
        }

        await SseResponse.RunAsync(Response,
            emit => suggestionsService.GetSuggestionsStreamAsync(request, emit, ct),
            "Failed to generate suggestions.", ct);
    }

    // ---- Mana fine-tune -------------------------------------------

    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("mana-tune")]
    public async Task<ActionResult<ManaFineTuneDto>> GetManaFineTune(
        [FromBody] ManaFineTuneRequest request,
        [FromServices] IManaFineTuneService manaFineTuneService, CancellationToken ct = default)
    {
        var result = await manaFineTuneService.GetFineTuneAsync(request, ct);
        return Ok(result);
    }

    // ---- AI deck build ---------------------------------------------

    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-build")]
    public async Task<ActionResult<AiBuildResultDto>> AiBuildDeck(
        Guid deckId,
        [FromBody] AiBuildRequest request,
        [FromServices] IAiBuildService aiBuildService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
            return Problem(detail: "CommanderOracleId is required", statusCode: StatusCodes.Status400BadRequest);

        var result = await aiBuildService.BuildDeckAsync(deckId, UserId, request, ct);
        return Ok(result);
    }

    /// <summary>
    /// Computes the deck a build would produce, without writing it.
    /// </summary>
    /// <remarks>
    /// The preview half of the build. Same pipeline, stopped one step before the insert, so
    /// the player can see all 99 cards — and what was rejected — before committing a write
    /// they would otherwise have to undo by hand.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-build/plan")]
    public async Task<ActionResult<AiBuildPlanDto>> PlanBuild(
        Guid deckId,
        [FromBody] AiBuildRequest request,
        [FromServices] IAiBuildService aiBuildService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
            return Problem(detail: "CommanderOracleId is required", statusCode: StatusCodes.Status400BadRequest);

        var plan = await aiBuildService.PlanDeckAsync(deckId, UserId, request, ct);
        return Ok(plan);
    }

    /// <summary>
    /// The same plan, streamed, so a build that takes minutes reports what it is doing.
    /// </summary>
    /// <remarks>
    /// Mirrors <c>suggestions/stream</c>: validation failures are ordinary HTTP errors, and
    /// only a valid request becomes an event stream. Events are <c>stage</c>, then
    /// <c>plan</c> (the deck, before it has been judged), then <c>final</c>.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-build/plan/stream")]
    public async Task PlanBuildStream(
        Guid deckId,
        [FromBody] AiBuildRequest request,
        [FromServices] IAiBuildService aiBuildService,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(
                new ProblemDetails
                {
                    Detail = "CommanderOracleId is required",
                    Status = StatusCodes.Status400BadRequest,
                },
                ct);
            return;
        }

        await SseResponse.RunAsync(Response,
            emit => aiBuildService.PlanDeckStreamAsync(deckId, UserId, request, (name, value) => emit(name, value), ct),
            "Failed to build the deck.", ct);
    }

    /// <summary>Writes a plan the player accepted. Every card is re-validated on the way in.</summary>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-build/apply")]
    public async Task<ActionResult<AiBuildResultDto>> ApplyBuildPlan(
        Guid deckId,
        [FromBody] AiApplyPlanRequest request,
        [FromServices] IAiBuildService aiBuildService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
            return Problem(detail: "CommanderOracleId is required", statusCode: StatusCodes.Status400BadRequest);
        if (request.Cards.Length == 0)
            return Problem(detail: "The plan contains no cards", statusCode: StatusCodes.Status400BadRequest);

        var result = await aiBuildService.ApplyPlanAsync(deckId, UserId, request, ct);
        return Ok(result);
    }

    /// <summary>
    /// Proposes commanders for a deck the player has described but not started.
    /// </summary>
    /// <remarks>
    /// Deliberately not under a deck id: this runs before there is a deck to speak of, and
    /// its answer feeds the plan endpoint above.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("commander-suggestions")]
    public async Task<ActionResult<CommanderSuggestionsDto>> SuggestCommanders(
        [FromBody] CommanderSuggestionRequest request,
        [FromServices] ICommanderSuggestionService suggestions,
        CancellationToken ct)
    {
        var result = await suggestions.SuggestAsync(UserId, request, ct);
        return Ok(result);
    }

    /// <summary>Scores every card in a built deck against its commander, in one call.</summary>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-score")]
    public async Task<ActionResult<DeckScoreDto>> ScoreDeck(
        Guid deckId,
        [FromServices] ISynergyService synergyService, CancellationToken ct = default)
    {
        var result = await synergyService.ScoreDeckAsync(deckId, UserId, ct);
        return Ok(result);
    }

    /// <summary>Swaps a built deck's weakest cards for better picks from the legal pool.</summary>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-refine")]
    public async Task<ActionResult<AiRefineResultDto>> RefineDeck(
        Guid deckId,
        [FromBody] AiRefineRequest? request,
        [FromServices] IAiBuildService aiBuildService, CancellationToken ct = default)
    {
        var result = await aiBuildService.RefineDeckAsync(deckId, UserId, request ?? new AiRefineRequest(), ct);
        return Ok(result);
    }

    /// <summary>
    /// Applies swaps the player accepted from a refine preview.
    /// </summary>
    /// <remarks>
    /// It asks the model nothing today — it is the accept half of a preview that already ran,
    /// and every swap is validated server-side — but it runs on the AI build service, so it
    /// sits under the AI limit like the build apply above: a model call added to that service
    /// later is metered from the day it lands. An accept costs one token of the bucket.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-refine/apply")]
    public async Task<ActionResult<AiRefineResultDto>> ApplyRefineSwaps(
        Guid deckId,
        [FromBody] AiApplySwapsRequest request,
        [FromServices] IAiBuildService aiBuildService, CancellationToken ct = default)
    {
        var result = await aiBuildService.ApplySwapsAsync(deckId, UserId, request, ct);
        return Ok(result);
    }

    // ---- Synergy scoring -------------------------------------------

    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("synergy")]
    public async Task<ActionResult<SynergyResultDto>> GetSynergy(
        [FromBody] SynergyRequest request,
        [FromServices] ISynergyService synergyService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId) || string.IsNullOrWhiteSpace(request.CardOracleId))
            return Problem(detail: "CommanderOracleId and CardOracleId are required", statusCode: StatusCodes.Status400BadRequest);

        var result = await synergyService.GetSynergyAsync(request, ct);
        return Ok(result);
    }

    /// <summary>
    /// Scores a page of cards against a commander in one call. Used by the browse list,
    /// which would otherwise fire one request per row.
    /// </summary>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("synergy/batch")]
    public async Task<ActionResult<ScoredCardDto[]>> GetSynergyBatch(
        [FromBody] SynergyBatchRequest request,
        [FromServices] ISynergyService synergyService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.CommanderOracleId))
            return Problem(detail: "CommanderOracleId is required", statusCode: StatusCodes.Status400BadRequest);
        if (request.CardOracleIds.Length == 0)
            return Ok(Array.Empty<ScoredCardDto>());

        // Deck-aware needs a deck; this endpoint scores a loose set of cards, so an
        // explicit "deck-aware" without one falls back to ideal inside the service.
        var mode = string.Equals(request.Mode, "deck-aware", StringComparison.OrdinalIgnoreCase)
            ? ScoringMode.DeckAware
            : ScoringMode.Ideal;

        var result = await synergyService.ScoreCardsAsync(
            request.CommanderOracleId, request.CardOracleIds, mode, profile: null, focus: request.Focus, ct: ct);

        return Ok(result);
    }
}

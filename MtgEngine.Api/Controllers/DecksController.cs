using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Errors;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class DecksController : ControllerBase
{
    private readonly ICollectionService _service;
    private readonly UndoableCollectionChanges _changes;

    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    public DecksController(ICollectionService service, UndoableCollectionChanges changes)
    {
        _service = service;
        _changes = changes;
    }

    [HttpGet]
    public async Task<ActionResult<DeckDto[]>> GetDecks(CancellationToken ct)
    {
        var decks = await _service.GetUserDecksAsync(UserId, ct);
        return Ok(decks);
    }

    [HttpGet("folders")]
    public async Task<ActionResult<DeckFolderDto[]>> GetFolders([FromServices] DeckLibraryService library, CancellationToken ct) =>
        Ok(await library.ListAsync(UserId, ct));

    [HttpPost("folders")]
    [ProducesResponseType(typeof(DeckFolderDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeckFolderDto>> CreateFolder(
        [FromBody] DeckFolderRequest request, [FromServices] DeckLibraryService library, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await library.SaveAsync(UserId, null, request, ct));

    [HttpPut("folders/{folderId:guid}")]
    [ProducesResponseType(typeof(DeckFolderDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeckFolderDto>> RenameFolder(Guid folderId,
        [FromBody] DeckFolderRequest request, [FromServices] DeckLibraryService library, CancellationToken ct) =>
        Ok(await library.SaveAsync(UserId, folderId, request, ct));

    [HttpDelete("folders/{folderId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteFolder(Guid folderId, [FromServices] DeckLibraryService library, CancellationToken ct)
    {
        await library.DeleteAsync(UserId, folderId, ct);
        return NoContent();
    }

    [HttpPut("folders/order")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> OrderFolders(
        [FromBody] FolderOrderRequest request, [FromServices] DeckLibraryService library, CancellationToken ct)
    {
        await library.OrderFoldersAsync(UserId, request.FolderIds, ct);
        return NoContent();
    }

    [HttpPut("order")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> OrderDecks(
        [FromBody] DeckOrderRequest request, [FromServices] DeckLibraryService library, CancellationToken ct)
    {
        await library.OrderDecksAsync(UserId, request, ct);
        return NoContent();
    }

    [HttpGet("{deckId:guid}/history")]
    [ProducesResponseType(typeof(DeckHistoryDto[]), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeckHistoryDto[]>> History(Guid deckId, [FromServices] DeckHistoryService history,
        [FromQuery] string? page = "1", [FromQuery] string? pageSize = "30", CancellationToken ct = default) =>
        Ok(await history.ListAsync(UserId, deckId, page, pageSize, ct));

    [HttpPost("{deckId:guid}/history/{entryId:long}/restore")]
    [RequestSizeLimit(1024)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Restore(Guid deckId, long entryId, [FromBody] RestoreDeckRequest request,
        [FromServices] DeckHistoryService history, CancellationToken ct)
    {
        await history.RestoreAsync(UserId, deckId, entryId, request.Seen, ct);
        return NoContent();
    }

    [HttpPost("{deckId:guid}/duplicate")]
    [ProducesResponseType(typeof(DuplicateDeckDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DuplicateDeckDto>> Duplicate(Guid deckId, [FromServices] DeckLibraryService library, CancellationToken ct)
    {
        var copy = await library.DuplicateAsync(UserId, deckId, ct);
        return CreatedAtAction(nameof(GetDeck), new { deckId = copy.Id }, copy);
    }

    [HttpGet("{deckId:guid}")]
    public async Task<ActionResult<DeckDetailDto>> GetDeck(Guid deckId, CancellationToken ct)
    {
        var deck = await _service.GetDeckAsync(deckId, UserId, ct);
        if (deck == null)
            return NotFound();
        return Ok(deck);
    }

    /// <summary>Recheck the caller's deck under its format's rules. Oathbreaker checks only the card pool.</summary>
    /// <response code="200">The same advisory verdict returned on deck detail.</response>
    /// <response code="204">The format is absent or unsupported.</response>
    /// <response code="404">Deck not found or owned by another user.</response>
    [HttpGet("{deckId:guid}/legality")]
    [ProducesResponseType(typeof(DeckLegalityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeckLegalityDto?>> GetLegality(Guid deckId, CancellationToken ct) =>
        Ok(await _service.GetDeckLegalityAsync(deckId, UserId, ct));

    [HttpPost]
    [ProducesResponseType(typeof(DeckDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeckDetailDto>> CreateDeck([FromBody] CreateDeckRequest request, CancellationToken ct)
    {
        var deck = await _service.CreateDeckAsync(UserId, request, ct);
        return CreatedAtAction(nameof(GetDeck), new { deckId = deck.Id }, deck);
    }

    [HttpPut("{deckId:guid}")]
    [ProducesResponseType(typeof(DeckDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeckDetailDto>> UpdateDeck(Guid deckId, [FromBody] UpdateDeckRequest request, CancellationToken ct)
    {
        // Merge patch; a blank name is refused by the service as InvalidRequestException (400).
        var deck = await _service.UpdateDeckAsync(deckId, UserId, request, ct);
        return Ok(deck);
    }

    /// <summary>The caller's deck as a file: text, arena, mtgo (.dek), moxfield or csv.</summary>
    [EnableRateLimiting(RateLimitPolicies.CollectionQuery)]
    [HttpGet("{deckId:guid}/export")]
    public async Task<IActionResult> Export(Guid deckId, [FromServices] DeckExportService exports, CancellationToken ct,
        [FromQuery, StringLength(16)] string format = "text")
    {
        var file = await exports.ExportAsync(deckId, UserId, format.ToLowerInvariant(), ct);
        Response.Headers.CacheControl = "no-store";
        return File(System.Text.Encoding.UTF8.GetBytes(file.Content), file.ContentType, file.FileName);
    }

    /// <summary>Import a pasted list. A legacy URL alone is refused.</summary>
    [EnableRateLimiting(RateLimitPolicies.Import)]
    [HttpPost("import")]
    [ProducesResponseType<ImportDeckResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ImportDeckResult>> ImportDeck(
        [FromBody] ImportDeckRequest request,
        [FromServices] DeckImportService importer,
        CancellationToken ct) =>
        Ok(await importer.ImportAsync(UserId, request, ct));

    /// <summary>Import a text list, MTGO .dek or CSV upload of up to 2 MB.</summary>
    [EnableRateLimiting(RateLimitPolicies.Import)]
    [HttpPost("import/file")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(CollectionImportLimits.MaxPreviewBodyBytes)]
    [ReadFormFirst]
    [ProducesResponseType<ImportDeckResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status408RequestTimeout)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ImportDeckResult>> ImportFile(
        IFormFile? file,
        [FromQuery, StringLength(Collection.DeckNameLimit)] string? name,
        [FromQuery, StringLength(40)] string? format,
        [FromServices] DeckImportService importer,
        CancellationToken ct)
    {
        await using var stream = file?.OpenReadStream();
        return Ok(await importer.ImportFileAsync(UserId, stream, file?.Length ?? 0, file?.FileName, name, format, ct));
    }

    /// <summary>Deletes a deck. It is hidden with its forum discussion, not removed, and the response offers Undo.</summary>
    [HttpDelete("{deckId:guid}")]
    public async Task<ActionResult> DeleteDeck(Guid deckId, CancellationToken ct)
    {
        CollectionUndoHeaders.Apply(Response, await _changes.DeleteDeckAsync(deckId, UserId, ct));
        return NoContent();
    }

    // ---- Card management (reuses collection card endpoints) ----

    [HttpPost("{deckId:guid}/cards")]
    public async Task<ActionResult<CollectionCardDto>> AddCard(
        Guid deckId,
        [FromBody] AddCardToCollectionRequest request,
        CancellationToken ct)
    {
        var (card, created) = CollectionUndoHeaders.Apply(Response, await _changes.AddAsync(deckId, UserId, request, ct));
        // 201 only for a genuinely new row; incrementing an existing one is a 200.
        return created ? StatusCode(StatusCodes.Status201Created, card) : Ok(card);
    }

    [HttpPut("{deckId:guid}/cards/{cardId:guid}")]
    public async Task<ActionResult<CardUpdateDto>> UpdateCard(
        Guid deckId,
        Guid cardId,
        [FromBody] UpdateCollectionCardRequest request,
        CancellationToken ct)
    {
        return Ok(CollectionUndoHeaders.Apply(Response, await _changes.UpdateAsync(deckId, cardId, UserId, request, ct)));
    }

    [HttpDelete("{deckId:guid}/cards/{cardId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RemoveCard(Guid deckId, Guid cardId, [FromQuery] RemoveCardQuery query, CancellationToken ct)
    {
        CollectionUndoHeaders.Apply(Response, await _changes.RemoveAsync(deckId, cardId, UserId, query.SeenIn(Request), ct));
        return NoContent();
    }

    [HttpPost("{deckId:guid}/cards/bulk")]
    public async Task<ActionResult<DeckBulkResultDto>> BulkCards(Guid deckId, [FromBody] DeckBulkRequest request, CancellationToken ct) =>
        Ok(CollectionUndoHeaders.Apply(Response, await _changes.DeckBulkAsync(deckId, UserId, request, ct)));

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
        [FromServices] SseStream sse,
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

        await sse.RunAsync(Response,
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
    /// <c>plan</c> (the deck, before it has been judged), then <c>final</c>. A failure after
    /// that point is an <c>error</c> event carrying <c>status</c>, <c>title</c> and <c>detail</c>.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [HttpPost("{deckId:guid}/ai-build/plan/stream")]
    public async Task PlanBuildStream(
        Guid deckId,
        [FromBody] AiBuildRequest request,
        [FromServices] IAiBuildService aiBuildService,
        [FromServices] SseStream sse,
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

        await sse.RunAsync(Response,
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

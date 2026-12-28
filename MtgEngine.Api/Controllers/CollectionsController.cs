using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Manages user card collections and deck building from owned cards.
/// </summary>
[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class CollectionsController : ControllerBase
{
    private readonly ICollectionService _collectionService;
    private readonly UndoableCollectionChanges _changes;

    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    public CollectionsController(ICollectionService collectionService, UndoableCollectionChanges changes)
    {
        _collectionService = collectionService;
        _changes = changes;
    }

    private T OfferUndo<T>(UndoOffer<T> offer) => CollectionUndoHeaders.Apply(Response, offer);

    [EnableRateLimiting(RateLimitPolicies.CollectionQuery)]
    [HttpGet("{collectionId:guid}/export")]
    public async Task<IActionResult> Export(Guid collectionId, [FromServices] CollectionExportService exports, CancellationToken ct, [FromQuery] string format = "csv")
    {
        var file = await exports.ExportAsync(collectionId, UserId, format.ToLowerInvariant(), ct);
        Response.Headers.CacheControl = "no-store";
        return File(System.Text.Encoding.UTF8.GetBytes(file.Content), file.ContentType, file.FileName);
    }

    /// <summary>What each export preset changes or leaves out of this collection (#329), for the export dialog.</summary>
    [EnableRateLimiting(RateLimitPolicies.CollectionQuery)]
    [HttpGet("{collectionId:guid}/export/limits")]
    public async Task<ActionResult<CollectionExportLimitsDto>> ExportLimits(Guid collectionId, [FromServices] CollectionExportService exports, CancellationToken ct)
    {
        var limits = await exports.LimitsAsync(collectionId, UserId, ct);
        Response.Headers.CacheControl = "no-store";
        return Ok(limits);
    }

    [HttpGet("owned")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<OwnedPrinting[]>> GetOwned([FromServices] CollectionOwnershipService ownership, CancellationToken ct) =>
        Ok(await ownership.GetAsync(UserId, ct).ConfigureAwait(false));

    [EnableRateLimiting(RateLimitPolicies.CollectionQuery)]
    [HttpPost("{collectionId:guid}/query")]
    public async Task<ActionResult<CollectionDetailDto>> QueryCollection(Guid collectionId,
        [FromBody] CollectionPageQuery query, [FromServices] CollectionReadService reads, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var page = await reads.PageAsync(collectionId, UserId, query, ct);
        return page is null ? NotFound() : Ok(page);
    }

    [EnableRateLimiting(RateLimitPolicies.CollectionQuery)]
    [HttpPost("{collectionId:guid}/filter-choices")]
    public async Task<ActionResult<CollectionFilterChoices>> FilterChoices(Guid collectionId,
        [FromBody] CollectionFilterRequest request, [FromServices] CollectionReadService reads, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var choices = await reads.FilterChoicesAsync(collectionId, UserId, request.TagPrefix, ct);
        return choices is null ? NotFound() : Ok(choices);
    }

    [HttpPost("{collectionId:guid}/rows")]
    public async Task<ActionResult<CollectionCardDto[]>> LookupCollectionRows(Guid collectionId,
        [FromBody, Required, MaxLength(CollectionReadService.MaxLookupIds), CardId] string[] oracleIds,
        [FromServices] CollectionReadService reads, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await reads.LookupAsync(collectionId, UserId, oracleIds, ct));
    }

    /// <summary>
    /// The owner's daily value series for one collection (#118), oldest first. Empty until the
    /// daily snapshot worker has run for it. A stranger's collection or a deck is 404.
    /// </summary>
    [HttpGet("{collectionId:guid}/value-history")]
    public async Task<ActionResult<CollectionValuePointDto[]>> GetValueHistory(Guid collectionId,
        [FromServices] ICollectionValueHistoryService history, CancellationToken ct,
        [FromQuery, Range(1, CollectionValueHistoryService.MaxDays)] int days = 90)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await history.GetHistoryAsync(collectionId, UserId, days, ct));
    }

    // ---- Collection Management ----

    /// <summary>
    /// Get all collections for the current user.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<CollectionDto[]>> GetCollections(CancellationToken ct)
    {
        var collections = await _collectionService.GetUserCollectionsAsync(UserId, ct);
        return Ok(collections);
    }

    /// <summary>
    /// Every oracle id the current user owns a copy of, across their collections. Decks
    /// are not collections for this purpose — the deck grid asks this to tell the cards
    /// you own from the ones you have only listed.
    /// </summary>
    [HttpGet("owned-oracle-ids")]
    public async Task<ActionResult<string[]>> GetOwnedOracleIds(CancellationToken ct)
    {
        var ids = await _collectionService.GetOwnedOracleIdsAsync(UserId, ct);
        return Ok(ids);
    }

    /// <summary>
    /// Get a specific collection with all its cards.
    /// </summary>
    [HttpGet("{collectionId:guid}")]
    public async Task<ActionResult<CollectionDetailDto>> GetCollection(Guid collectionId, CancellationToken ct)
    {
        var collection = await _collectionService.GetCollectionAsync(collectionId, UserId, ct);
        if (collection == null)
            return NotFound();

        return Ok(collection);
    }

    /// <summary>
    /// Create a new collection.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<CollectionDetailDto>> CreateCollection(
        [FromBody] CreateCollectionRequest request, CancellationToken ct)
    {
        var collection = await _collectionService.CreateCollectionAsync(UserId, request, ct);
        return CreatedAtAction(nameof(GetCollection), new { collectionId = collection.Id }, collection);
    }

    /// <summary>
    /// Update a collection's metadata.
    /// </summary>
    [HttpPut("{collectionId:guid}")]
    public async Task<ActionResult<CollectionDetailDto>> UpdateCollection(
        Guid collectionId,
        [FromBody] UpdateCollectionRequest request, CancellationToken ct)
    {
        var collection = await _collectionService.UpdateCollectionAsync(collectionId, UserId, request, ct);
        return Ok(collection);
    }

    /// <summary>
    /// Delete a collection. It is hidden, not removed, and the response offers Undo.
    /// </summary>
    [HttpDelete("{collectionId:guid}")]
    public async Task<ActionResult> DeleteCollection(Guid collectionId, CancellationToken ct)
    {
        OfferUndo(await _changes.DeleteCollectionAsync(collectionId, UserId, ct));
        return NoContent();
    }

    // ---- Collection Cards ----

    /// <summary>
    /// Add a card to a collection (or increment quantity if already owned).
    /// </summary>
    [HttpPost("{collectionId:guid}/cards")]
    public async Task<ActionResult<CollectionCardChangedDto>> AddCardToCollection(
        Guid collectionId,
        [FromBody] AddCardToCollectionRequest request, [FromServices] CollectionCardChanges cards, CancellationToken ct)
    {
        var (card, created) = OfferUndo(await cards.AddAsync(collectionId, UserId, request, ct));
        // 201 only for a genuinely new row; incrementing an existing one is a 200.
        return created ? StatusCode(StatusCodes.Status201Created, card) : Ok(card);
    }

    /// <summary>
    /// Update a card's finish counts, printing, notes or location in a collection.
    /// A fold returns the surviving row with removedIds and omits summary so the client reloads the page.
    /// </summary>
    [HttpPut("{collectionId:guid}/cards/{cardId:guid}")]
    [ProducesResponseType(typeof(CollectionCardChangedDto), StatusCodes.Status200OK,
        Description = "The edited row with summary (null for a deck). A fold returns the surviving row with removedIds (UUID array) and no summary.")]
    public async Task<ActionResult<CollectionCardDto>> UpdateCollectionCard(
        Guid collectionId,
        Guid cardId,
        [FromBody] UpdateCollectionCardRequest request, [FromServices] CollectionCardChanges cards, CancellationToken ct)
    {
        return Ok(OfferUndo(await cards.UpdateAsync(collectionId, cardId, UserId, request, ct)));
    }

    /// <summary>
    /// Remove a card from a collection by its ID. Answers with the removed id and the new
    /// collection summary, so the page updates without refetching (#115).
    /// </summary>
    [HttpDelete("{collectionId:guid}/cards/{cardId:guid}")]
    public async Task<ActionResult<CollectionCardsChangedDto>> RemoveCardFromCollection(Guid collectionId, Guid cardId,
        [FromQuery] RemoveCardQuery query, [FromServices] CollectionCardChanges cards, CancellationToken ct) =>
        Ok(OfferUndo(await cards.RemoveAsync(collectionId, cardId, UserId, query.SeenIn(Request), ct)));

    /// <summary>
    /// Move copies of a card into another collection. Omit the quantities to move the
    /// whole row. Errors surface through <see cref="AiExceptionHandler"/>: an unknown or
    /// unowned collection is a 404, an impossible move a 409.
    /// </summary>
    [HttpPost("{collectionId:guid}/cards/{cardId:guid}/move")]
    public async Task<ActionResult<MoveCardResultDto>> MoveCard(
        Guid collectionId,
        Guid cardId,
        [FromBody] MoveCardRequest request,
        [FromServices] CollectionCardChanges cards,
        CancellationToken ct)
    {
        return Ok(OfferUndo(await cards.MoveAsync(collectionId, cardId, UserId, request, ct)));
    }

    /// <summary>
    /// Move several whole card rows into another collection in one request.
    /// </summary>
    [HttpPost("{collectionId:guid}/cards/move")]
    public async Task<ActionResult<MoveCardsResultDto>> MoveCards(
        Guid collectionId,
        [FromBody] MoveCardsRequest request,
        [FromServices] CollectionCardChanges cards,
        CancellationToken ct)
    {
        return Ok(OfferUndo(await cards.MoveManyAsync(collectionId, UserId, request, ct)));
    }

    /// <summary>
    /// Merge another collection into this one, folding matching printings together. The
    /// response offers Undo, which also brings back a source the merge deleted.
    /// </summary>
    [HttpPost("{collectionId:guid}/merge")]
    public async Task<ActionResult<MergeCollectionsResultDto>> MergeCollections(
        Guid collectionId,
        [FromBody] MergeCollectionsRequest request,
        CancellationToken ct)
    {
        return Ok(OfferUndo(await _changes.MergeAsync(collectionId, UserId, request, ct)));
    }
}

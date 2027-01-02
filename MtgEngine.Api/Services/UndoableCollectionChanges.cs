using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>A collection or card change and the Undo the client may offer for it.</summary>
/// <param name="Change">The result and the undo token.</param>
/// <param name="Collections">Every collection the change touched; an Undo restores all of them.</param>
/// <param name="Kind">What the client calls the change on its Undo toast.</param>
public sealed record UndoOffer<T>(UndoableChange<T> Change, Guid[] Collections, string Kind);

/// <summary>
/// The changes a player can undo — a card added, edited, removed or moved, a collection or
/// deck deleted, two collections merged — each run inside
/// <see cref="CollectionMutationUndoService"/>'s snapshot, so the collection and deck
/// controllers make one call and only turn the offer into headers.
/// </summary>
/// <remarks>
/// Which rows an Undo has to cover is decided here, not by the caller: an edit, remove or
/// move first resolves the oracle ids of the rows it names (404 for a row that is not in the
/// collection), a move or merge covers both ends, and a delete or merge covers every card the
/// emptied collection held. An add and a CSV import are offered for an hour; the rest for five
/// seconds (see <see cref="CollectionMutationUndoService"/>).
/// </remarks>
public sealed class UndoableCollectionChanges(ICollectionService collections, CollectionMutationUndoService undo, CollectionImportService importer)
{
    /// <summary>Hides a collection (not a deck); 404 when it is not the owner's.</summary>
    public async Task<UndoOffer<bool>> DeleteCollectionAsync(Guid collectionId, string owner, CancellationToken ct)
    {
        var change = await undo.RunWholeCollectionAsync(owner, collectionId, null,
            async () => await collections.DeleteCollectionAsync(collectionId, owner, ct) ? true : throw new ResourceNotFoundException("Collection not found."), ct);
        return new(change, [collectionId], "delete");
    }

    /// <summary>Hides a deck with its forum discussion; 404 when it is not the owner's.</summary>
    public async Task<UndoOffer<bool>> DeleteDeckAsync(Guid deckId, string owner, CancellationToken ct)
    {
        var change = await undo.RunWholeCollectionAsync(owner, deckId, null,
            async () => await collections.DeleteDeckAsync(deckId, owner, ct) ? true : throw new ResourceNotFoundException("Deck not found."), ct);
        return new(change, [deckId], "delete");
    }

    /// <summary>Folds the request's source into the target; Undo also brings back a source the merge deleted.</summary>
    public async Task<UndoOffer<MergeCollectionsResultDto>> MergeAsync(
        Guid targetId, string owner, MergeCollectionsRequest request, CancellationToken ct)
    {
        CollectionFinishData.RefuseFinish(request.Finish);
        var change = await undo.RunWholeCollectionAsync(owner, request.SourceCollectionId, targetId,
            () => collections.MergeCollectionsAsync(targetId, owner, request, ct), ct);
        return new(change, [targetId, request.SourceCollectionId], "merge");
    }

    /// <summary>
    /// Imports the lines a CSV preview matched (#116) in one transaction. Undo puts every card the
    /// lines name back as it was, and is refused if any of them changed since.
    /// </summary>
    public async Task<UndoOffer<CollectionImportResultDto>> ImportAsync(
        Guid collectionId, string owner, CollectionImportRequest request, CancellationToken ct)
    {
        var plan = await importer.PlanAsync(collectionId, owner, request, ct);
        var change = await undo.RunImportAsync(owner, collectionId, plan.OracleIds, () => importer.ApplyAsync(plan, owner, ct), ct);
        return new(change, [collectionId], "import");
    }

    public async Task<UndoOffer<(CollectionCardDto Card, bool Created)>> AddAsync(
        Guid collectionId, string owner, AddCardToCollectionRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        await undo.CheckAddAsync(collectionId, owner, request.StorageLocationId, ct);
        var add = await collections.PrepareAddAsync(request, ct);
        var change = await undo.RunAsync(owner, ids, [add.Request.OracleId],
            () => collections.AddPreparedCardAsync(collectionId, owner, add, ct), addition: true, ct);
        return new(change, ids, "add");
    }

    public async Task<UndoOffer<CardUpdateDto>> UpdateAsync(
        Guid collectionId, Guid cardId, string owner, UpdateCollectionCardRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct);
        var apply = await collections.PrepareUpdateAsync(collectionId, cardId, owner, request, ct);
        var change = await undo.RunAsync(owner, ids, oracles, apply, addition: false, ct);
        return new(change, ids, "edit");
    }

    public async Task<UndoOffer<bool>> RemoveAsync(
        Guid collectionId, Guid cardId, string owner, SeenCollectionCard? seen, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct);
        var change = await undo.RunAsync(owner, ids, oracles,
            async () => await collections.RemoveCardFromCollectionAsync(collectionId, cardId, owner, seen, ct)
                ? true : throw new ResourceNotFoundException("Collection card not found"), addition: false, ct);
        return new(change, ids, "remove");
    }

    public async Task<UndoOffer<DeckBulkResultDto>> DeckBulkAsync(Guid deckId, string owner, DeckBulkRequest request, CancellationToken ct)
    {
        CollectionFinishData.RefuseFinish(request.Finish);
        if (request.Action == "move" && request.Board is null)
            throw new InvalidRequestException("Choose a board to move the cards to.");
        Guid[] ids = [deckId];
        var oracles = await undo.OraclesAsync(deckId, owner, request.CardIds, ct);
        var apply = await collections.PrepareDeckEditAsync(deckId, owner, request, ct);
        var change = await undo.RunAsync(owner, ids, oracles, apply, addition: false, ct);
        return new(change, ids, request.Action);
    }

    public async Task<UndoOffer<MoveCardResultDto>> MoveAsync(
        Guid collectionId, Guid cardId, string owner, MoveCardRequest request, CancellationToken ct)
    {
        CollectionFinishData.RefuseFinish(request.Finish);
        Guid[] ids = [collectionId, request.TargetCollectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct);
        await undo.IsDeckAsync(request.TargetCollectionId, owner, ct);
        var apply = await collections.PrepareMoveAsync(collectionId, cardId, owner, request, ct);
        var change = await undo.RunAsync(owner, ids, oracles, apply, addition: false, ct);
        return new(change, ids, "move");
    }

    public async Task<UndoOffer<MoveCardsResultDto>> MoveManyAsync(
        Guid collectionId, string owner, MoveCardsRequest request, CancellationToken ct)
    {
        CollectionFinishData.RefuseFinish(request.Finish);
        Guid[] ids = [collectionId, request.TargetCollectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, request.CardIds, ct);
        var change = await undo.RunAsync(owner, ids, oracles,
            () => collections.MoveCardsAsync(collectionId, owner, request, ct), addition: false, ct);
        return new(change, ids, "move");
    }
}

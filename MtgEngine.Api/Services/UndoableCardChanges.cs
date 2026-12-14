using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>A card change and the Undo the client may offer for it.</summary>
/// <param name="Change">The result and the undo token.</param>
/// <param name="Collections">Every collection the change touched; an Undo restores all of them.</param>
/// <param name="Kind">What the client calls the change on its Undo toast.</param>
public sealed record UndoOffer<T>(UndoableChange<T> Change, Guid[] Collections, string Kind);

/// <summary>
/// The card changes a player can undo — add, edit, remove, move — each run inside
/// <see cref="CollectionMutationUndoService"/>'s snapshot, so the collection and deck
/// controllers make one call and only turn the offer into headers.
/// </summary>
/// <remarks>
/// Which rows an Undo has to cover is decided here, not by the caller: an edit, remove or
/// move first resolves the oracle ids of the rows it names (404 for a row that is not in the
/// collection), and a move covers both ends. An add is the only change offered for an hour;
/// the rest for five seconds (see <see cref="CollectionMutationUndoService.RunAsync{T}"/>).
/// </remarks>
public sealed class UndoableCardChanges(ICollectionService collections, CollectionMutationUndoService undo)
{
    public async Task<UndoOffer<(CollectionCardDto Card, bool Created)>> AddAsync(
        Guid collectionId, string owner, AddCardToCollectionRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        var change = await undo.RunAsync(owner, ids, [request.OracleId],
            () => collections.AddCardToCollectionAsync(collectionId, owner, request, ct), addition: true, ct).ConfigureAwait(false);
        return new(change, ids, "add");
    }

    public async Task<UndoOffer<CollectionCardDto>> UpdateAsync(
        Guid collectionId, Guid cardId, string owner, UpdateCollectionCardRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct).ConfigureAwait(false);
        var change = await undo.RunAsync(owner, ids, oracles,
            () => collections.UpdateCollectionCardAsync(collectionId, cardId, owner, request), addition: false, ct).ConfigureAwait(false);
        return new(change, ids, "edit");
    }

    public async Task<UndoOffer<bool>> RemoveAsync(Guid collectionId, Guid cardId, string owner, CancellationToken ct)
    {
        Guid[] ids = [collectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct).ConfigureAwait(false);
        var change = await undo.RunAsync(owner, ids, oracles,
            () => collections.RemoveCardFromCollectionAsync(collectionId, cardId, owner), addition: false, ct).ConfigureAwait(false);
        return new(change, ids, "remove");
    }

    public async Task<UndoOffer<MoveCardResultDto>> MoveAsync(
        Guid collectionId, Guid cardId, string owner, MoveCardRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId, request.TargetCollectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, [cardId], ct).ConfigureAwait(false);
        var change = await undo.RunAsync(owner, ids, oracles,
            () => collections.MoveCardAsync(collectionId, cardId, owner, request, ct), addition: false, ct).ConfigureAwait(false);
        return new(change, ids, "move");
    }

    public async Task<UndoOffer<MoveCardsResultDto>> MoveManyAsync(
        Guid collectionId, string owner, MoveCardsRequest request, CancellationToken ct)
    {
        Guid[] ids = [collectionId, request.TargetCollectionId];
        var oracles = await undo.OraclesAsync(collectionId, owner, request.CardIds, ct).ConfigureAwait(false);
        var change = await undo.RunAsync(owner, ids, oracles,
            () => collections.MoveCardsAsync(collectionId, owner, request, ct), addition: false, ct).ConfigureAwait(false);
        return new(change, ids, "move");
    }
}

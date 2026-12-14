using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>
/// Card changes on a collection page (#115). Each runs the undoable change, then answers with
/// what the page needs to update in place: the changed rows, the removed row ids and the new
/// whole-collection summary. The client then sends one request per change instead of the
/// change plus a refetch of the page. Decks keep <see cref="UndoableCollectionChanges"/> alone.
/// </summary>
public sealed class CollectionCardChanges(UndoableCollectionChanges changes, CollectionReadService reads)
{
    /// <summary>Removes one row; 404 when the row or the collection is not the owner's.</summary>
    public async Task<UndoOffer<CollectionCardsChangedDto>> RemoveAsync(Guid collectionId, Guid cardId, string owner, CancellationToken ct)
    {
        var offer = await changes.RemoveAsync(collectionId, cardId, owner, ct);
        if (!offer.Change.Value)
            throw new ResourceNotFoundException("Collection card not found");
        ct.ThrowIfCancellationRequested();
        var summary = await reads.SummaryAsync(collectionId, owner, ct);
        return Rebind(offer, new CollectionCardsChangedDto([], [cardId], summary));
    }

    private static UndoOffer<TResult> Rebind<T, TResult>(UndoOffer<T> offer, TResult value) =>
        new(new UndoableChange<TResult>(value, offer.Change.Token, offer.Change.ExpiresAt), offer.Collections, offer.Kind);
}

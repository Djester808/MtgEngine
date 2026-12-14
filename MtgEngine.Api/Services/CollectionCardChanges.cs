using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>
/// Card changes on a collection page (#115). Each runs the undoable change, then answers with
/// what the page needs to update in place: the changed rows, the removed row ids and the new
/// whole-collection summary. The client then sends one request per change instead of the
/// change plus a refetch of the page. Decks keep <see cref="UndoableCollectionChanges"/> alone.
/// </summary>
public sealed class CollectionCardChanges(UndoableCollectionChanges changes, CollectionMetadataService metadata, CollectionReadService reads)
{
    /// <summary>Adds copies; the row comes back with the collection's new totals.</summary>
    public async Task<UndoOffer<(CollectionCardChangedDto Card, bool Created)>> AddAsync(
        Guid collectionId, string owner, AddCardToCollectionRequest request, CancellationToken ct)
    {
        var offer = await changes.AddAsync(collectionId, owner, request, ct);
        var (card, created) = offer.Change.Value;
        return Rebind(offer, (new CollectionCardChangedDto(card, await SummaryAsync(collectionId, owner, ct)), created));
    }

    /// <summary>Edits one row; the row comes back with the collection's new totals.</summary>
    public async Task<UndoOffer<CollectionCardChangedDto>> UpdateAsync(
        Guid collectionId, Guid cardId, string owner, UpdateCollectionCardRequest request, CancellationToken ct)
    {
        var offer = await changes.UpdateAsync(collectionId, cardId, owner, request, ct);
        return Rebind(offer, new CollectionCardChangedDto(offer.Change.Value, await SummaryAsync(collectionId, owner, ct)));
    }

    /// <summary>Removes one row; 404 when the row or the collection is not the owner's.</summary>
    public async Task<UndoOffer<CollectionCardsChangedDto>> RemoveAsync(Guid collectionId, Guid cardId, string owner, CancellationToken ct)
    {
        var offer = await changes.RemoveAsync(collectionId, cardId, owner, ct);
        if (!offer.Change.Value)
            throw new ResourceNotFoundException("Collection card not found");
        ct.ThrowIfCancellationRequested();
        return Rebind(offer, await reads.ChangedAsync(collectionId, owner, [], [cardId], ct));
    }

    /// <summary>A bulk edit or remove; the answer carries the rows it left and the new totals.</summary>
    public async Task<CollectionBulkResponse> BulkAsync(Guid collectionId, string owner, CollectionBulkRequest request, CancellationToken ct)
    {
        var result = await metadata.BulkAsync(collectionId, owner, request, ct);
        ct.ThrowIfCancellationRequested();
        var ids = request.CardIds.Distinct().ToArray();
        var changed = request.Action == "remove"
            ? await reads.ChangedAsync(collectionId, owner, [], ids, ct)
            : await reads.ChangedAsync(collectionId, owner, ids, [], ct);
        return result with { Changes = changed };
    }

    /// <summary>Moves copies of one row out; the answer carries the source's new totals.</summary>
    public async Task<UndoOffer<MoveCardResultDto>> MoveAsync(
        Guid collectionId, Guid cardId, string owner, MoveCardRequest request, CancellationToken ct)
    {
        var offer = await changes.MoveAsync(collectionId, cardId, owner, request, ct);
        return Rebind(offer, offer.Change.Value with { Summary = await SummaryAsync(collectionId, owner, ct) });
    }

    /// <summary>Moves whole rows out; the answer carries the source's new totals.</summary>
    public async Task<UndoOffer<MoveCardsResultDto>> MoveManyAsync(
        Guid collectionId, string owner, MoveCardsRequest request, CancellationToken ct)
    {
        var offer = await changes.MoveManyAsync(collectionId, owner, request, ct);
        return Rebind(offer, offer.Change.Value with { Summary = await SummaryAsync(collectionId, owner, ct) });
    }

    private Task<CollectionSummaryDto?> SummaryAsync(Guid collectionId, string owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reads.SummaryAsync(collectionId, owner, ct);
    }

    private static UndoOffer<TResult> Rebind<T, TResult>(UndoOffer<T> offer, TResult value) =>
        new(new UndoableChange<TResult>(value, offer.Change.Token, offer.Change.ExpiresAt), offer.Collections, offer.Kind);
}

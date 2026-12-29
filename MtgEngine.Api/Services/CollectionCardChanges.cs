using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>
/// Card changes on a collection page (#115). Each runs the undoable change, then answers with
/// what the page needs to update in place: the changed rows, the removed row ids and the new
/// whole-collection summary. An edit that removes a row omits the summary so the client
/// refetches the page. Decks keep <see cref="UndoableCollectionChanges"/> alone.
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

    /// <summary>Returns the edited row with new totals, or the survivor with the removed ids after a fold.</summary>
    public async Task<UndoOffer<CollectionCardDto>> UpdateAsync(
        Guid collectionId, Guid cardId, string owner, UpdateCollectionCardRequest request, CancellationToken ct)
    {
        var offer = await changes.UpdateAsync(collectionId, cardId, owner, request, ct);
        var edit = offer.Change.Value;
        CollectionCardDto result = edit.RemovedIds.Length > 0
            ? new CollectionCardFoldedDto(edit)
            : new CollectionCardChangedDto(edit, await SummaryAsync(collectionId, owner, ct));
        return Rebind(offer, result);
    }

    /// <summary>Removes one row; 404 when the row or the collection is not the owner's.</summary>
    public async Task<UndoOffer<CollectionCardsChangedDto>> RemoveAsync(
        Guid collectionId, Guid cardId, string owner, SeenCollectionCard? seen, CancellationToken ct)
    {
        var offer = await changes.RemoveAsync(collectionId, cardId, owner, seen, ct);
        return Rebind(offer, await reads.ChangedAsync(collectionId, owner, [], [cardId], ct));
    }

    /// <summary>A bulk edit or remove; the answer carries the rows it left and the new totals.</summary>
    public async Task<CollectionBulkResponse> BulkAsync(Guid collectionId, string owner, CollectionBulkRequest request, CancellationToken ct)
    {
        var result = await metadata.BulkAsync(collectionId, owner, request, ct);
        var ids = request.CardIds.Distinct().ToArray();
        // A remove of one finish (#1077) leaves some rows standing; without one every named row goes.
        var gone = result.CopiesRemoved is not null ? result.EmptiedIds : request.Action == "remove" ? ids : [];
        var changed = await reads.ChangedAsync(collectionId, owner, [.. ids.Except(gone)], gone, ct);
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

    private Task<CollectionSummaryDto?> SummaryAsync(Guid collectionId, string owner, CancellationToken ct) =>
        reads.SummaryAsync(collectionId, owner, ct);

    private static UndoOffer<TResult> Rebind<T, TResult>(UndoOffer<T> offer, TResult value) =>
        new(new UndoableChange<TResult>(value, offer.Change.Token, offer.Change.ExpiresAt), offer.Collections, offer.Kind);
}

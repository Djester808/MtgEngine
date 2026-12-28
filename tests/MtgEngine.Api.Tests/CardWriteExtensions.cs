using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Prepare and write in one step, for tests of the write itself. The app runs the two halves
/// around the undo transaction (<see cref="UndoableCollectionChanges"/>).
/// </summary>
internal static class CardWriteExtensions
{
    public static async Task<CardUpdateDto> UpdateCollectionCardAsync(this ICollectionService collections,
        Guid collectionId, Guid cardId, string userId, UpdateCollectionCardRequest request, CancellationToken ct = default) =>
        await (await collections.PrepareUpdateAsync(collectionId, cardId, userId, request, ct))();

    public static async Task<DeckBulkResultDto> EditDeckCardsAsync(this ICollectionService collections,
        Guid deckId, string userId, DeckBulkRequest request, CancellationToken ct = default) =>
        await (await collections.PrepareDeckEditAsync(deckId, userId, request, ct))();

    public static async Task<MoveCardResultDto> MoveCardAsync(this ICollectionService collections,
        Guid collectionId, Guid cardId, string userId, MoveCardRequest request, CancellationToken ct = default) =>
        await (await collections.PrepareMoveAsync(collectionId, cardId, userId, request, ct))();

    public static Task<bool> RemoveCardFromCollectionAsync(this ICollectionService collections,
        Guid collectionId, Guid cardId, string userId, CancellationToken ct = default) =>
        collections.RemoveCardFromCollectionAsync(collectionId, cardId, userId, null, ct);
}

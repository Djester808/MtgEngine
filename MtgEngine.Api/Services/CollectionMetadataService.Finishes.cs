using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
namespace MtgEngine.Api.Services;

public sealed partial class CollectionMetadataService
{
    private async Task UpdateFinishAsync(Collection collection, CollectionCard card, CollectionMetadataRequest request, string language, string? condition, string? currency, CancellationToken ct)
    {
        var finish = CollectionFinishData.Normalize(request.Finish!);
        var quantity = CollectionFinishData.Quantity(card, finish);
        if (quantity < 1)
            throw new InvalidRequestException("Add a copy in this finish before editing its details.");
        var previous = CollectionFinishData.Read(card, finish);
        var updated = previous with { Condition = condition, PurchasePrice = request.PurchasePrice, Currency = currency, Tags = NormalizeTags(request.Tags, previous.Tags) };
        if (language == card.Language)
        {
            CollectionFinishData.Write(card, finish, updated);
            ApplyLocation(card, request);
        }
        else
        {
            var target = await db.CollectionCards.FirstOrDefaultAsync(c => c.CollectionId == card.CollectionId && c.Id != card.Id && c.OracleId == card.OracleId && c.ScryfallId == card.ScryfallId && c.Board == card.Board && c.Language == language, ct).ConfigureAwait(false);
            if (target is not null && CollectionFinishData.Quantity(target, finish) > 0)
                throw new InvalidResourceStateException("This finish already has copies in that language. Edit those copies instead.");
            if (target is null)
            {
                target = new CollectionCard(card.CollectionId, card.OracleId, card.ScryfallId, 0, 0, card.Notes, card.Board) { Language = language, StorageLocationId = card.StorageLocationId, AddedAt = previous.AddedAt ?? card.AddedAt, PriceUsdAtAdd = card.PriceUsdAtAdd, PriceUsdFoilAtAdd = card.PriceUsdFoilAtAdd, PriceUsdEtchedAtAdd = card.PriceUsdEtchedAtAdd };
                db.CollectionCards.Add(target);
            }
            else
                // A card keeps one note (#121): the moved copies bring theirs along rather than lose it.
                target.Notes = MergeNote(target.Notes, card.Notes);
            CollectionFinishData.PreserveOwned(target);
            CollectionFinishData.SetQuantity(target, finish, quantity);
            CollectionFinishData.Write(target, finish, updated);
            ApplyLocation(target, request);
            CollectionFinishData.SetQuantity(card, finish, 0);
            CollectionFinishData.ClearEmpty(card);
            if (card.Quantity + card.QuantityFoil + card.QuantityEtched == 0)
                db.CollectionCards.Remove(card);
        }
        collection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // Adds text to a card note on its own line. The text is skipped only when it is the whole note or
    // one whole line of it (so a retry adds nothing); never on a substring, which would drop "NM"
    // next to "Bought NM copy". Imports and row transfers use the same rule. An unchanged
    // note can already exceed the limit after migration, so check only new text (#972).
    internal static string? MergeNote(string? note, string? addition)
    {
        if (string.IsNullOrWhiteSpace(addition))
            return note;
        var merged = addition;
        if (!string.IsNullOrWhiteSpace(note))
        {
            // Ignore edge spaces when comparing notes, but keep the original text when adding one.
            var text = addition.Trim();
            if (note.Trim() == text || note.Split('\n').Any(line => line.Trim() == text))
                return note;
            merged = note + "\n" + addition;
        }
        if (merged.Length > CardRowLimits.Notes)
            throw new InvalidRequestException("A card's note would pass 4,000 characters. Shorten it first.");
        return merged;
    }
}

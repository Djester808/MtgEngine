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
        var updated = previous with { Condition = condition, PurchasePrice = request.PurchasePrice, Currency = currency, Tags = NormalizeTags(request.Tags) };
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (language == card.Language)
            CollectionFinishData.Write(card, finish, updated);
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
            CollectionFinishData.SetQuantity(card, finish, 0);
            CollectionFinishData.ClearEmpty(card);
            if (card.Quantity + card.QuantityFoil + card.QuantityEtched == 0)
                db.CollectionCards.Remove(card);
        }
        collection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    // Until the client drops its "Notes for this finish" box (#121 PR 3), text sent there joins the
    // card's one note under the finish's name, as the MergeFinishNotes migration does.
    private static void FoldFinishNote(CollectionCard card, CollectionMetadataRequest request)
    {
        var label = request.Finish is null ? null : CollectionFinishData.Normalize(request.Finish) switch { "foil" => "Foil", "etched" => "Etched", _ => "Nonfoil" };
        var merged = MergeNote(card.Notes, request.Notes, label);
        if (merged is not null && merged.Length > CardRowLimits.Notes && !string.Equals(merged, card.Notes, StringComparison.Ordinal))
            throw new InvalidRequestException("The card's note would pass 4,000 characters. Shorten it first.");
        card.Notes = merged;
    }

    // Adds text to a card note on its own line. The text is skipped only when it is the whole note or
    // one whole line of it (so a retry adds nothing); never on a substring, which would drop "NM"
    // next to "Bought NM copy". The CSV import (#338) joins a file's notes the same way.
    internal static string? MergeNote(string? note, string? addition, string? label = null)
    {
        var text = addition?.Trim();
        if (string.IsNullOrEmpty(text))
            return note;
        // A note without a label is kept as typed, edge spaces included; they never decide a match.
        var line = label is null ? addition! : label + ": " + text;
        if (string.IsNullOrWhiteSpace(note))
            return line;
        var lines = note.Split('\n').Select(l => l.Trim()).ToArray();
        return note.Trim() == text || lines.Contains(text) || lines.Contains(line) ? note : note + "\n" + line;
    }
}

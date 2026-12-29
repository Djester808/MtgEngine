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
            // A card keeps one note (#121): the moved copies bring theirs along rather than lose it.
            else if (TryMergeNote(target.Notes, card.Notes, out var notes))
                target.Notes = notes;
            else
                throw NoteTooLong((await cards.GetLocalByOracleIdAsync(card.OracleId, ct).ConfigureAwait(false))?.Name);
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

    // Appends the lines of a second note that the card note does not already have, so a retry or a
    // row moved back and forth adds nothing. Whole lines are compared, never substrings, which would
    // drop "NM" next to "Bought NM copy". Imports and row transfers use the same rule. False when the
    // join would pass the limit; only a join is checked, so a single note moves as it is, even one a
    // migration left over it (#972).
    internal static bool TryMergeNote(string? note, string? addition, out string? merged)
    {
        merged = note;
        if (string.IsNullOrWhiteSpace(addition))
            return true;
        if (string.IsNullOrWhiteSpace(note))
        {
            merged = addition;
            return true;
        }
        var lines = NewLines(note, addition);
        if (lines.Length == 0)
            return true;
        merged = note + "\n" + lines;
        return merged.Length <= CardRowLimits.Notes;
    }

    // Edge spaces are ignored when comparing, but an added line keeps its text. Blank lines stay only
    // between two added lines that had nothing but blank lines between them.
    private static string NewLines(string note, string addition)
    {
        var held = note.Split('\n').Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
        var added = new List<string>();
        var blanks = new List<string>();
        var follows = false;
        foreach (var line in addition.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0)
            {
                blanks.Add(line);
                continue;
            }
            var isNew = !held.Contains(text);
            if (isNew)
            {
                if (follows)
                    added.AddRange(blanks);
                added.Add(line);
            }
            follows = isNew;
            blanks.Clear();
        }
        // A line cut from a CRLF note must not leave its carriage return at the end.
        return string.Join('\n', added).TrimEnd('\r');
    }

    internal static InvalidRequestException NoteTooLong(string? card) =>
        new($"The joined note of {card ?? "this card"} is longer than 4,000 characters. Shorten one of the two notes.");

    internal static InvalidRequestException TooManyTags(string? card, string finish) =>
        new($"{card ?? "This card"} would have more than 20 {finish} tags. Remove some first.");

    // A commit line carries no line number, so the reader is sent to the file.
    internal static InvalidRequestException TooManyFileTags(string card, string finish) =>
        new($"{card} would have more than 20 {finish} tags in this file. Edit the file to remove some, then import again.");

    private const string RemoveTagStep = "Remove some with the Remove tag bulk action first.";

    internal static InvalidRequestException NewFinishTooManyTags(string? card, string finish, int held) =>
        new($"{card ?? "This card"} has {held} tags, and a new {finish} finish takes at most 20. {RemoveTagStep}");

    // The row's own list is full while the finishes may show none of it.
    internal static InvalidRequestException RowTooManyTags(string? card, int held) =>
        new($"{card ?? "This card"} has {held} tags, and a card takes at most 20. {RemoveTagStep}");
}

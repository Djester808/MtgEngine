using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed partial class CollectionMetadataService(MtgEngineDbContext db, TimeProvider clock, ICardHistoryService history, ICardLookup cards)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    /// <summary>Every language a card can be in, for the client's picker (#121): the import's codes, named as the export names them.</summary>
    public static IReadOnlyList<CardLanguageDto> Languages { get; } =
        [.. CollectionImportFormat.LanguageCodes.Select(code => new CardLanguageDto(code, CollectionExportPresets.Word(code)))];

    /// <summary>A language code or one of its aliases (<c>jp</c>, <c>Japanese</c>, <c>zh_CN</c> …) as its Scryfall code; anything else is a 400.</summary>
    internal static string NormalizeLanguage(string value) =>
        CollectionImportFormat.CanonicalLanguage(value) ?? throw new InvalidRequestException("Choose one of the listed card languages.");
    private static string? NormalizeCondition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var condition = value.ToUpperInvariant();
        return condition is "NM" or "LP" or "MP" or "HP" or "DMG" ? condition : throw new InvalidRequestException("Choose NM, LP, MP, HP or DMG.");
    }
    internal static string[] Tags(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];
    internal static string[] NormalizeTags(IEnumerable<string>? tags, string[]? stored = null)
    {
        // Cap the raw request before sorting, even if it contains duplicate or blank entries.
        if (tags is string[] submitted && submitted.Length > Math.Max(20, stored?.Length ?? 0))
            throw new InvalidRequestException("Use at most 20 tags, each up to 64 characters.");
        var values = (tags ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        if (values.Any(t => t.Length > 64) || (values.Length > 20 && values.Except(stored ?? [], StringComparer.OrdinalIgnoreCase).Any()))
            throw new InvalidRequestException("Use at most 20 tags, each up to 64 characters.");
        return values;
    }
    private async Task<Collection> OwnAsync(Guid id, string userId, CancellationToken ct) =>
        await db.Collections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId && !c.IsDeck, ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Collection not found.");

    public async Task<CollectionMetadataRequest> GetAsync(Guid collectionId, Guid rowId, string owner, CancellationToken ct, string? finish = null)
    {
        await OwnAsync(collectionId, owner, ct).ConfigureAwait(false);
        var card = await db.CollectionCards.AsNoTracking().FirstOrDefaultAsync(c => c.Id == rowId && c.CollectionId == collectionId, ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Card not found in this collection.");
        if (finish is not null)
        {
            var selected = CollectionFinishData.Normalize(finish);
            var value = CollectionFinishData.Read(card, selected);
            return new(card.Language, value.Condition, value.PurchasePrice, value.Currency, value.Tags ?? [], selected, StorageLocationId: card.StorageLocationId);
        }
        return new(card.Language, card.Condition, card.PurchasePrice, card.PurchaseCurrency, Tags(card.TagsJson), StorageLocationId: card.StorageLocationId);
    }

    public async Task UpdateAsync(Guid collectionId, Guid rowId, string owner, CollectionMetadataRequest request, CancellationToken ct)
    {
        // Read the allowance and save under the same transaction so a stale edit cannot restore removed tags.
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var collection = await OwnAsync(collectionId, owner, ct).ConfigureAwait(false);
        var card = await db.CollectionCards.FirstOrDefaultAsync(c => c.CollectionId == collectionId && c.Id == rowId, ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Card not found in this collection.");
        var language = NormalizeLanguage(request.Language);
        var condition = NormalizeCondition(request.Condition);
        var currency = string.IsNullOrWhiteSpace(request.Currency) ? null : request.Currency.Trim().ToUpperInvariant();
        if (currency is not null && (currency.Length != 3 || currency.Any(c => !char.IsAsciiLetter(c))))
            throw new InvalidRequestException("Use a three-letter currency code.");
        if (request.PurchasePrice.HasValue && currency is null)
            throw new InvalidRequestException("Choose the purchase currency.");
        await StorageLocationService.EnsureCanFileAsync(db, owner, collectionId, request.StorageLocationId, ct).ConfigureAwait(false);
        if (request.Finish is not null)
        {
            await UpdateFinishAsync(collection, card, request, language, condition, currency, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }
        if (await db.CollectionCards.AnyAsync(c => c.Id != rowId && c.CollectionId == collectionId && c.OracleId == card.OracleId && c.ScryfallId == card.ScryfallId && c.Board == card.Board && c.Language == language, ct).ConfigureAwait(false))
            throw new InvalidResourceStateException("That printing already has a row in this language. Edit that row instead.");
        card.Language = language;
        card.Condition = condition;
        card.PurchasePrice = request.PurchasePrice;
        card.PurchaseCurrency = currency;
        card.TagsJson = JsonSerializer.Serialize(NormalizeTags(request.Tags));
        ApplyLocation(card, request);
        CollectionFinishData.ApplyLegacy(card);
        collection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static void ApplyLocation(CollectionCard row, CollectionMetadataRequest request)
    {
        if (request.UpdateLocation || request.StorageLocationId.HasValue)
            row.StorageLocationId = request.StorageLocationId;
    }

    public async Task<CollectionBulkResponse> BulkAsync(Guid collectionId, string owner, CollectionBulkRequest request, CancellationToken ct)
    {
        var ids = request.CardIds.Distinct().ToArray();
        if (ids.Length is < 1 or > 500)
            throw new InvalidRequestException("Select between 1 and 500 card rows.");
        if (request.Action is not ("tag" or "untag" or "condition" or "location" or "remove"))
            throw new InvalidRequestException("Choose a valid bulk action.");
        var tag = request.Tag?.Trim();
        if (request.Action is "tag" or "untag" && (string.IsNullOrEmpty(tag) || tag.Length > 64))
            throw new InvalidRequestException("Enter a tag up to 64 characters.");
        var condition = NormalizeCondition(request.Condition);
        if (request.Action != "remove")
            CollectionFinishData.RefuseFinish(request.Finish);
        var finish = request.Finish is null ? null : CollectionFinishData.Normalize(request.Finish);
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var seen = request.Action == "remove" ? request.Seen : null;
        if (seen is not null)
            CollectionService.ForgetStoredRows(db, collectionId);
        var collection = await OwnAsync(collectionId, owner, ct).ConfigureAwait(false);
        var rows = await db.CollectionCards.Where(c => c.CollectionId == collectionId && ids.Contains(c.Id)).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count != ids.Length)
            throw new ResourceNotFoundException("One or more selected cards are no longer in this collection.");
        if (seen is not null)
            CollectionService.CheckBulkSeen(rows, request.CardIds, seen);
        // The client names rows it showed with a copy in this finish, so a row without one has changed.
        if (finish is not null && rows.Any(row => CollectionFinishData.Quantity(row, finish) == 0))
            throw new InvalidResourceStateException("Some selected cards have no copy in that finish. Reload and try again.");
        var copies = finish is null ? (int?)null : rows.Sum(row => CollectionFinishData.Quantity(row, finish));
        var emptied = new List<Guid>();
        var before = Serialize(rows.Select(Snapshot.From));
        if (request.Action == "location")
            await SetLocationAsync(collectionId, owner, ids, request.LocationId, ct).ConfigureAwait(false);
        foreach (var row in rows)
            CollectionFinishData.PreserveOwned(row);
        foreach (var row in rows.Where(_ => request.Action != "location"))
        {
            ct.ThrowIfCancellationRequested();
            if (request.Action != "remove" && CollectionFinishData.Bulk(row, request.Action, tag, condition) is { } full)
                throw TooManyTags((await cards.GetLocalByOracleIdAsync(row.OracleId, ct).ConfigureAwait(false))?.Name, full);
            // A tag the row's own list already holds adds nothing, however long the list is.
            if (request.Action == "tag")
            {
                var own = Tags(row.TagsJson);
                if (!own.Contains(tag!, StringComparer.OrdinalIgnoreCase))
                    row.TagsJson = own.Length < 20
                        ? JsonSerializer.Serialize(NormalizeTags(own.Append(tag!)))
                        : throw RowTooManyTags((await cards.GetLocalByOracleIdAsync(row.OracleId, ct).ConfigureAwait(false))?.Name, own.Length);
            }
            else if (request.Action == "untag")
                row.TagsJson = JsonSerializer.Serialize(Tags(row.TagsJson).Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)).ToArray());
            else if (request.Action == "condition")
                row.Condition = condition;
            else if (finish is not null && row.Quantity + row.QuantityFoil + row.QuantityEtched > CollectionFinishData.Quantity(row, finish))
                RemoveFinish(collection, row, finish);
            else
            {
                Record(collection, row, CollectionCardEventType.Removed, -row.Quantity, -row.QuantityFoil, 0, 0);
                db.CollectionCards.Remove(row);
                emptied.Add(row.Id);
            }
        }
        collection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // Fingerprint the persisted representation: SQLite normalizes decimal scales and timestamps.
        var persisted = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == collectionId && ids.Contains(c.Id)).ToArrayAsync(ct).ConfigureAwait(false);
        var after = Serialize(persisted.Select(Snapshot.From));
        var undo = new CollectionUndo { UserId = owner, CollectionId = collectionId, BeforeJson = before, AfterHash = Hash(after), ExpiresAt = Now.AddSeconds(5) };
        db.CollectionUndos.Add(undo);
        collection.UpdatedAt = Now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new(undo.Id, undo.ExpiresAt, ids.Length) { CopiesRemoved = copies, EmptiedIds = [.. emptied] };
    }

    /// <summary>Takes one finish's copies and details from a row that holds another finish (#1077).</summary>
    private void RemoveFinish(Collection collection, CollectionCard row, string finish)
    {
        var (regular, foil, etched) = (row.Quantity, row.QuantityFoil, row.QuantityEtched);
        CollectionFinishData.SetQuantity(row, finish, 0);
        CollectionFinishData.ClearEmpty(row);
        history.RecordFinishes(collection, row, CollectionCardEventType.QuantityChanged, row.Quantity - regular, row.QuantityFoil - foil,
            row.Quantity, row.QuantityFoil, quantityEtchedDelta: row.QuantityEtched - etched, quantityEtchedAfter: row.QuantityEtched);
    }

    /// <summary>Points the selected rows at one of the owner's storage locations, or clears it (#122).
    /// One UPDATE; the tracked rows never write this column, so SaveChanges cannot undo it.</summary>
    private async Task SetLocationAsync(Guid collectionId, string owner, Guid[] ids, Guid? locationId, CancellationToken ct)
    {
        await StorageLocationService.EnsureCanFileAsync(db, owner, collectionId, locationId, ct).ConfigureAwait(false);
        await db.CollectionCards
            .Where(c => c.CollectionId == collectionId && ids.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.StorageLocationId, locationId), ct).ConfigureAwait(false);
    }

    public async Task UndoAsync(Guid token, string owner, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var undo = await db.CollectionUndos.FirstOrDefaultAsync(u => u.Id == token && u.UserId == owner, ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Undo is not available.");
        if (undo.UsedAt.HasValue || undo.ExpiresAt <= Now)
            throw new InvalidResourceStateException("The undo window has ended.");
        var collection = await OwnAsync(undo.CollectionId, owner, ct).ConfigureAwait(false);
        var before = JsonSerializer.Deserialize<Snapshot[]>(undo.BeforeJson)!;
        var ids = before.Select(c => c.Id).ToArray();
        var current = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == undo.CollectionId && ids.Contains(c.Id)).ToArrayAsync(ct).ConfigureAwait(false);
        if (Hash(Serialize(current.Select(Snapshot.From))) != undo.AfterHash)
            throw new InvalidResourceStateException("These cards changed after the bulk edit. Undo would overwrite newer work.");
        var existing = await db.CollectionCards.Where(c => c.CollectionId == undo.CollectionId && ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        // A location deleted since the edit cannot be put back: those rows come back with none.
        var locations = await db.StorageLocations.AsNoTracking().Where(l => l.UserId == owner).Select(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        foreach (var snapshot in before)
        {
            var restored = snapshot.ToCard();
            if (restored.StorageLocationId is { } locationId && !locations.Contains(locationId))
                restored.StorageLocationId = null;
            if (existing.TryGetValue(snapshot.Id, out var row))
            {
                // Only a remove of one finish (#1077) leaves a row with fewer copies to give back.
                var (regular, foil, etched) = (restored.Quantity - row.Quantity, restored.QuantityFoil - row.QuantityFoil, restored.QuantityEtched - row.QuantityEtched);
                db.Entry(row).CurrentValues.SetValues(restored);
                db.Entry(row).State = EntityState.Modified;
                if (regular != 0 || foil != 0 || etched != 0)
                    history.RecordFinishes(collection, row, CollectionCardEventType.QuantityChanged, regular, foil,
                        row.Quantity, row.QuantityFoil, quantityEtchedDelta: etched, quantityEtchedAfter: row.QuantityEtched);
            }
            else
            { db.CollectionCards.Add(restored); Record(collection, restored, CollectionCardEventType.Added, restored.Quantity, restored.QuantityFoil, restored.Quantity, restored.QuantityFoil); }
        }
        undo.UsedAt = Now;
        collection.UpdatedAt = Now;
        try
        { await db.SaveChangesAsync(ct).ConfigureAwait(false); }
        catch (DbUpdateException) { throw new InvalidResourceStateException("These printings changed after removal. Undo could not restore them safely."); }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private void Record(Collection collection, CollectionCard row, CollectionCardEventType kind, int regular, int foil, int after, int afterFoil) =>
        history.RecordFinishes(collection, row, kind, regular, foil, after, afterFoil, quantityEtchedDelta: kind == CollectionCardEventType.Removed ? -row.QuantityEtched : kind == CollectionCardEventType.Added ? row.QuantityEtched : 0, quantityEtchedAfter: kind == CollectionCardEventType.Removed ? 0 : row.QuantityEtched);
    private static string Serialize(IEnumerable<Snapshot> rows) => JsonSerializer.Serialize(rows.OrderBy(r => r.Id));
    private static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}

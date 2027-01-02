using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed record UndoableChange<T>(T Value, Guid Token, DateTime ExpiresAt);
public sealed class CollectionMutationUndoService(MtgEngineDbContext db, TimeProvider clock, ICardHistoryService history)
{
    private sealed record Commanders(string? Primary, string? Secondary)
    {
        public static Commanders From(Collection deck) => new(deck.CommanderOracleId, deck.SecondaryCommanderOracleId);
    }
    private sealed record CommanderChange(Guid DeckId, Commanders Before, Commanders After);
    /// <param name="Restore">The collection the change hid (delete, or merge that deletes its source); Undo un-hides it first.</param>
    /// <param name="CommanderChanges">Only changed pairs. Older version 2 snapshots have none.</param>
    private sealed record State(int Version, Guid[] Collections, string[] Oracles, Snapshot[] Before,
        Guid? Restore = null, CommanderChange[]? CommanderChanges = null);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static string Serialize(IEnumerable<Snapshot> rows) => JsonSerializer.Serialize(rows.OrderBy(r => r.Id));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private async Task<Collection[]> OwnAsync(string owner, Guid[] ids, CancellationToken ct)
    {
        var collections = await db.Collections.Where(c => ids.Contains(c.Id) && c.UserId == owner).ToArrayAsync(ct).ConfigureAwait(false);
        if (collections.Length != ids.Length)
            throw new ResourceNotFoundException("Collection not found.");
        return collections;
    }
    // Unfiltered: the fingerprint of a deleted collection is taken while it is hidden.
    private async Task<Snapshot[]> RowsAsync(Guid[] ids, string[] oracles, CancellationToken ct) =>
        [.. (await db.CollectionCards.IgnoreQueryFilters().AsNoTracking().Where(c => ids.Contains(c.CollectionId) && oracles.Contains(c.OracleId)).ToArrayAsync(ct).ConfigureAwait(false)).Select(Snapshot.From)];
    // Preflight runs before the write lock. OwnAsync must load fresh commanders inside it.
    internal async Task<bool> IsDeckAsync(Guid collectionId, string owner, CancellationToken ct) =>
        await db.Collections.AsNoTracking().Where(c => c.Id == collectionId && c.UserId == owner)
            .Select(c => (bool?)c.IsDeck).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Collection not found.");
    internal async Task CheckAddAsync(Guid collectionId, string owner, Guid? locationId, CancellationToken ct)
    {
        await IsDeckAsync(collectionId, owner, ct).ConfigureAwait(false);
        await StorageLocationService.EnsureCanFileAsync(db, owner, collectionId, locationId, ct).ConfigureAwait(false);
    }
    public async Task<string[]> OraclesAsync(Guid collectionId, string owner, Guid[] rowIds, CancellationToken ct)
    {
        var isDeck = await IsDeckAsync(collectionId, owner, ct);
        var rows = await db.CollectionCards.Where(c => c.CollectionId == collectionId && rowIds.Contains(c.Id))
            .Select(c => c.OracleId).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length != rowIds.Distinct().Count())
            throw new ResourceNotFoundException(isDeck && rowIds.Length == 1
                ? "Collection card not found" : "One or more cards no longer exist.");
        var oracles = rows.Distinct().ToArray();
        CheckScope(1, oracles.Length);
        return oracles;
    }
    private static void CheckScope(int collections, int oracles)
    {
        if (collections is < 1 or > 2 || oracles is < 1 or > 500)
            throw new InvalidRequestException("Choose a valid set of cards.");
    }
    public async Task<UndoableChange<T>> RunAsync<T>(string owner, Guid[] collectionIds, string[] oracleIds, Func<Task<T>> mutate, bool addition, CancellationToken ct)
    {
        var ids = collectionIds.Distinct().ToArray();
        var oracles = oracleIds.Distinct().ToArray();
        CheckScope(ids.Length, oracles.Length);
        return await RecordAsync(owner, ids, () => Task.FromResult(oracles), mutate, null, addition ? Now.AddHours(1) : Now.AddSeconds(5), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a CSV import (#116) into one collection. The undo covers every card the import names,
    /// with no cap, because the server checked them against the catalogue, and it is offered for an
    /// hour, like any other addition.
    /// </summary>
    public Task<UndoableChange<T>> RunImportAsync<T>(string owner, Guid collectionId, string[] oracleIds, Func<Task<T>> mutate, CancellationToken ct) =>
        RecordAsync(owner, [collectionId], () => Task.FromResult(oracleIds), mutate, null, Now.AddHours(1), ct);

    /// <summary>
    /// Runs a change that takes every card out of <paramref name="source"/>: deleting it
    /// (<paramref name="target"/> null) or merging it into <paramref name="target"/>. The undo
    /// covers every card the source held, with no cap, because the server chose them rather
    /// than the caller. When the change hid the source, Undo un-hides it.
    /// </summary>
    public Task<UndoableChange<T>> RunWholeCollectionAsync<T>(string owner, Guid source, Guid? target, Func<Task<T>> mutate, CancellationToken ct) =>
        RecordAsync(owner, target is { } t && t != source ? [t, source] : [source],
            () => db.CollectionCards.Where(c => c.CollectionId == source).Select(c => c.OracleId).Distinct().ToArrayAsync(ct),
            mutate, source, Now.AddSeconds(5), ct);

    private async Task<UndoableChange<T>> RecordAsync<T>(string owner, Guid[] ids, Func<Task<string[]>> oraclesOf, Func<Task<T>> mutate, Guid? hides, DateTime expires, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var collections = await OwnAsync(owner, ids, ct).ConfigureAwait(false);
        var decks = collections.Where(c => c.IsDeck).Select(c => (Deck: c, Before: Commanders.From(c))).ToArray();
        var oracles = await oraclesOf().ConfigureAwait(false);
        var before = await RowsAsync(ids, oracles, ct).ConfigureAwait(false);
        var result = await mutate().ConfigureAwait(false);
        var after = await RowsAsync(ids, oracles, ct).ConfigureAwait(false);
        var hidden = hides is { } id && await db.Collections.IgnoreQueryFilters().AnyAsync(c => c.Id == id && c.DeletedAt != null, ct).ConfigureAwait(false) ? hides : null;
        var changes = decks.Select(d => new CommanderChange(d.Deck.Id, d.Before, Commanders.From(d.Deck)))
            .Where(change => change.Before != change.After).ToArray();
        var state = new State(2, ids, oracles, before, hidden, changes);
        var undo = new CollectionUndo { UserId = owner, CollectionId = ids[0], BeforeJson = JsonSerializer.Serialize(state), AfterHash = Hash(Serialize(after)), ExpiresAt = expires };
        db.CollectionUndos.Add(undo);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new(result, undo.Id, undo.ExpiresAt);
    }
    public async Task<bool> TryUndoAsync(Guid token, string owner, CancellationToken ct)
    {
        var undo = await db.CollectionUndos.AsNoTracking().FirstOrDefaultAsync(u => u.Id == token && u.UserId == owner, ct).ConfigureAwait(false);
        if (undo is null || !undo.BeforeJson.StartsWith('{'))
            return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var claimed = await db.CollectionUndos.Where(u => u.Id == token && u.UserId == owner && u.UsedAt == null && u.ExpiresAt > Now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.UsedAt, Now), ct).ConfigureAwait(false);
        if (claimed != 1)
            throw new InvalidResourceStateException("The undo window has ended.");
        var state = JsonSerializer.Deserialize<State>(undo.BeforeJson) ?? throw new InvalidResourceStateException("Undo data is unavailable.");
        if (state.Version != 2)
            throw new InvalidResourceStateException("Undo data is unavailable.");
        foreach (var deckId in state.Collections)
            await DeckHistory.CaptureAsync(db, new() { DeckId = deckId, Kind = DeckChange.Undo }, ct);
        if (state.Restore is { } hidden && await db.Collections.IgnoreQueryFilters().Where(c => c.Id == hidden && c.UserId == owner && c.DeletedAt != null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.DeletedAt, (DateTime?)null), ct).ConfigureAwait(false) != 1)
            throw new InvalidResourceStateException("This collection can no longer be restored.");
        var collections = (await OwnAsync(owner, state.Collections, ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        foreach (var change in state.CommanderChanges ?? [])
        {
            var deck = collections[change.DeckId];
            if (Commanders.From(deck) != change.After)
                throw new InvalidResourceStateException("The deck's commanders changed after the action.");
            deck.CommanderOracleId = change.Before.Primary;
            deck.SecondaryCommanderOracleId = change.Before.Secondary;
        }
        var current = await RowsAsync(state.Collections, state.Oracles, ct).ConfigureAwait(false);
        if (Hash(Serialize(current)) != undo.AfterHash)
            throw new InvalidResourceStateException("These cards changed after the action. Undo would overwrite newer work.");
        var live = await db.CollectionCards.Where(c => state.Collections.Contains(c.CollectionId) && state.Oracles.Contains(c.OracleId)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var original = state.Before.ToDictionary(c => c.Id);
        var categories = await db.DeckCategories.Where(c => state.Collections.Contains(c.DeckId))
            .Select(c => c.Id).ToHashSetAsync(ct);
        // A location deleted since the action cannot be put back: those rows come back with none.
        var locations = await db.StorageLocations.AsNoTracking().Where(l => l.UserId == owner).Select(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        // A deleted collection kept its rows; the delete recorded them as removed, so they come back as added.
        foreach (var row in live.Values.Where(c => c.CollectionId == state.Restore))
            history.RecordFinishes(collections[row.CollectionId], row, CollectionCardEventType.Added, row.Quantity, row.QuantityFoil, row.Quantity, row.QuantityFoil, quantityEtchedDelta: row.QuantityEtched, quantityEtchedAfter: row.QuantityEtched);
        foreach (var row in live.Values.Where(c => !original.ContainsKey(c.Id)))
        {
            history.RecordFinishes(collections[row.CollectionId], row, CollectionCardEventType.Removed, -row.Quantity, -row.QuantityFoil, 0, 0, quantityEtchedDelta: -row.QuantityEtched, quantityEtchedAfter: 0);
            db.CollectionCards.Remove(row);
        }
        foreach (var snapshot in state.Before)
        {
            var restored = snapshot.ToCard();
            restored.CategoryIds = [.. restored.CategoryIds.Where(categories.Contains)];
            if (restored.StorageLocationId is { } locationId && !locations.Contains(locationId))
                restored.StorageLocationId = null;
            if (live.TryGetValue(snapshot.Id, out var row))
            {
                var etchedChange = restored.QuantityEtched - row.QuantityEtched;
                var normal = restored.Quantity - row.Quantity;
                var foil = restored.QuantityFoil - row.QuantityFoil;
                var undone = row.ScryfallId;
                db.Entry(row).CurrentValues.SetValues(restored);
                // As in the edit it undoes: the copies change printing first, then their count changes.
                if (undone != row.ScryfallId)
                    history.RecordFinishes(collections[row.CollectionId], row, CollectionCardEventType.PrintingChanged, 0, 0, row.Quantity - normal, row.QuantityFoil - foil, quantityEtchedAfter: row.QuantityEtched - etchedChange, previousScryfallId: undone);
                if (normal != 0 || foil != 0 || etchedChange != 0)
                    history.RecordFinishes(collections[row.CollectionId], row, CollectionCardEventType.QuantityChanged, normal, foil, restored.Quantity, restored.QuantityFoil, quantityEtchedDelta: etchedChange, quantityEtchedAfter: row.QuantityEtched);
            }
            else
            {
                db.CollectionCards.Add(restored);
                history.RecordFinishes(collections[restored.CollectionId], restored, CollectionCardEventType.Added, restored.Quantity, restored.QuantityFoil, restored.Quantity, restored.QuantityFoil, quantityEtchedDelta: restored.QuantityEtched, quantityEtchedAfter: restored.QuantityEtched);
            }
        }
        foreach (var collection in collections.Values)
            collection.UpdatedAt = Now;
        try
        { await db.SaveChangesAsync(ct).ConfigureAwait(false); }
        catch (DbUpdateException) { throw new InvalidResourceStateException("The cards changed. Undo could not restore them safely."); }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }
}

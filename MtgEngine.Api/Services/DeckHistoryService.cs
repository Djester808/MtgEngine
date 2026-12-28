using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed record DeckHistoryDto(long Id, DateTime CreatedAt, DeckChange Kind, string? CardName, int Count, string? From, string? To);
public sealed record RestoreDeckRequest([RangeAttribute(typeof(long), "1", "9223372036854775807", ErrorMessage = "Choose the latest revision.")] long Seen);

public sealed class DeckHistoryService(MtgEngineDbContext db, ICardLookup cards)
{
    private IQueryable<Collection> Owned(string owner, Guid id) =>
        db.Collections.Where(d => d.Id == id && d.UserId == owner && d.IsDeck);

    public async Task<DeckHistoryDto[]> ListAsync(string owner, Guid id, string? page, string? pageSize, CancellationToken ct)
    {
        if (page is null || page.Length > 5 || !int.TryParse(page, out var number) || number is < 1 or > 10000 ||
            pageSize is null || pageSize.Length > 3 || !int.TryParse(pageSize, out var size) || size is < 1 or > 100)
            throw new InvalidRequestException("Choose page 1 to 10000 and size 1 to 100.");
        if (!await Owned(owner, id).AnyAsync(ct))
            throw new ResourceNotFoundException("Deck not found");
        var rows = await db.DeckHistory.Where(h => h.DeckId == id).OrderByDescending(h => h.Id)
            .Skip((number - 1) * size).Take(size)
            .Select(h => new { h.Id, h.CreatedAt, h.Kind, h.CardName, h.OracleId, h.Count, h.From, h.To }).ToArrayAsync(ct);
        var result = new List<DeckHistoryDto>();
        foreach (var row in rows)
        {
            var name = row.CardName;
            if (name is null && row.OracleId is { } oracle)
                name = DeckHistory.Label((await cards.GetLocalByOracleIdAsync(oracle, ct))?.Name);
            result.Add(new(row.Id, row.CreatedAt, row.Kind, name, row.Count, row.From, row.To));
        }
        return [.. result];
    }

    public async Task RestoreAsync(string owner, Guid id, long entryId, long seen, CancellationToken ct)
    {
        if (!await Owned(owner, id).AnyAsync(ct))
            throw new ResourceNotFoundException("Deck not found");
        try
        {
            await AiBuildService.WithDeckLockAsync(id, () => RestoreLockedAsync(owner, id, entryId, seen, ct), ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
        {
            throw new InvalidResourceStateException("The deck could not be restored.");
        }
    }

    private async Task<bool> RestoreLockedAsync(string owner, Guid id, long entryId, long seen, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deck = await Owned(owner, id).SingleOrDefaultAsync(ct) ?? throw new ResourceNotFoundException("Deck not found");
        var entries = db.DeckHistory.Where(h => h.DeckId == id);
        var bytes = await entries.Where(h => h.Id == entryId).Select(h => h.Before).SingleOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Deck not found");
        if (seen != await entries.MaxAsync(h => h.Id, ct))
            throw new InvalidResourceStateException("The deck changed. Reload its history.");
        var state = DeckHistory.Read(bytes);
        var locations = await db.StorageLocations.Where(l => l.UserId == owner).Select(l => l.Id).ToHashSetAsync(ct);
        await DeckHistory.CaptureAsync(db, new() { DeckId = id, Kind = DeckChange.Restore, Count = state.Rows.Length }, ct);
        // Replace both sets under the write lock to allow unique printing and category key swaps.
        await db.CollectionCards.Where(c => c.CollectionId == id).ExecuteDeleteAsync(ct);
        await db.DeckCategories.Where(c => c.DeckId == id).ExecuteDeleteAsync(ct);
        db.Entry(deck).CurrentValues.SetValues(state);
        deck.UpdatedAt = DateTime.UtcNow;
        db.DeckCategories.AddRange(state.Categories);
        foreach (var snapshot in state.Rows)
        {
            ct.ThrowIfCancellationRequested();
            var row = snapshot.ToCard();
            if (row.StorageLocationId is { } location && !locations.Contains(location))
                row.StorageLocationId = null;
            db.CollectionCards.Add(row);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

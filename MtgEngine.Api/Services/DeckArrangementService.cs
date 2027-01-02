using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed class DeckArrangementService(MtgEngineDbContext db)
{
    private static readonly JsonSerializerOptions _json = JsonSerializerOptions.Web;

    private async Task<DeckArrangement?> ReadAsync(string owner, Guid deckId, CancellationToken ct)
    {
        if (!await db.Collections.AnyAsync(d => d.Id == deckId && d.UserId == owner && d.IsDeck, ct))
            throw new ResourceNotFoundException("Deck not found");
        return await db.DeckArrangements.SingleOrDefaultAsync(a => a.DeckId == deckId, ct);
    }

    // Each occurrence is a copy. Only the client reconciles counts and places new copies.
    private async Task<DeckColumnDto[]> CurrentRowsAsync(Guid deckId, DeckColumnDto[] columns, CancellationToken ct)
    {
        var ids = columns.SelectMany(c => c.CardIds).Distinct().ToArray();
        var rows = await db.CollectionCards.Where(c => c.CollectionId == deckId && ids.Contains(c.Id))
            .Select(c => c.Id).ToHashSetAsync(ct);
        return [.. columns.Select(c => c with { CardIds = [.. c.CardIds.Where(rows.Contains)] })];
    }

    public async Task<DeckArrangementDto> GetAsync(string owner, Guid deckId, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginReadSnapshotAsync(ct);
        var saved = await ReadAsync(owner, deckId, ct);
        if (saved is null)
            return new(0, []);
        var columns = JsonSerializer.Deserialize<DeckColumnDto[]>(saved.ColumnsJson, _json)!;
        return new(saved.Version, await CurrentRowsAsync(deckId, columns, ct));
    }

    public async Task<DeckArrangementVersionDto> SaveAsync(string owner, Guid deckId, SaveArrangementRequest request, CancellationToken ct)
    {
        // Take SQLite's write lock before checking ownership, version or row membership.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saved = await ReadAsync(owner, deckId, ct);
        var json = JsonSerializer.Serialize(await CurrentRowsAsync(deckId, request.Columns, ct), _json);
        // A retry after a lost response still carries the previous version.
        if (saved is not null && saved.ColumnsJson == json)
            return new(saved.Version);
        if ((saved?.Version ?? 0) != request.Version)
            throw new InvalidResourceStateException("This arrangement was changed somewhere else. Load it again.");

        if (saved is null)
            saved = db.DeckArrangements.Add(new DeckArrangement { DeckId = deckId, ColumnsJson = json }).Entity;
        else
            saved.ColumnsJson = json;
        saved.Version++;
        saved.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(saved.Version);
    }
}

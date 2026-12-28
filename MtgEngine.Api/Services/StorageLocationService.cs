using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>A user's storage locations (#122): create, rename, delete and list. Names are unique per
/// user without case; every write is safe to retry.</summary>
public sealed class StorageLocationService(MtgEngineDbContext db, TimeProvider clock)
{
    public async Task<StorageLocationDto[]> ListAsync(string userId, CancellationToken ct) =>
        await db.StorageLocations.AsNoTracking()
            .Where(l => l.UserId == userId)
            .OrderBy(l => l.Name)
            .Select(l => new StorageLocationDto(l.Id, l.Name))
            .ToArrayAsync(ct).ConfigureAwait(false);

    /// <summary>Creates the location, or returns the one that already has this name.</summary>
    public async Task<StorageLocationCreated> CreateAsync(string userId, StorageLocationRequest request, CancellationToken ct)
    {
        var name = CleanName(request.Name);
        var createdAt = clock.GetUtcNow().UtcDateTime;
        // SQLite takes the write lock at BEGIN IMMEDIATE. The lookup, limit and insert
        // share that lock with other writers, including collection imports.
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var existing = await FindByNameAsync(userId, name, ct).ConfigureAwait(false);
        if (existing is not null)
            return new(existing, false);
        if (await db.StorageLocations.CountAsync(l => l.UserId == userId, ct).ConfigureAwait(false) >= StorageLocation.MaxPerUser)
            throw new InvalidResourceStateException(StorageLocationNames.CapDetail);
        var location = new StorageLocation { UserId = userId, Name = name, CreatedAt = createdAt };
        db.StorageLocations.Add(location);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new(new(location.Id, location.Name), true);
    }

    public async Task<StorageLocationDto> RenameAsync(string userId, Guid locationId, StorageLocationRequest request, CancellationToken ct)
    {
        var name = CleanName(request.Name);
        var location = await db.StorageLocations.FirstOrDefaultAsync(l => l.Id == locationId && l.UserId == userId, ct).ConfigureAwait(false)
            ?? throw new ResourceNotFoundException("Location not found");
        if (await db.StorageLocations.AnyAsync(l => l.UserId == userId && l.Id != locationId && l.Name == name, ct).ConfigureAwait(false))
            throw new InvalidResourceStateException("Another location already has that name.");
        location.Name = name;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new(location.Id, location.Name);
    }

    /// <summary>The cards a delete would take this location from: every finish of every row that names it, in
    /// the user's collections that are not deleted. Read on demand so the count is never a stale list's.</summary>
    public async Task<StorageLocationUsageDto> UsageAsync(string userId, Guid locationId, CancellationToken ct)
    {
        await EnsureOwnedAsync(db, userId, locationId, ct).ConfigureAwait(false);
        var cards = await db.CollectionCards.AsNoTracking()
            .Where(c => c.StorageLocationId == locationId && c.Collection.UserId == userId)
            .SumAsync(c => c.Quantity + c.QuantityFoil + c.QuantityEtched, ct).ConfigureAwait(false);
        return new(cards);
    }

    /// <summary>Deletes the location and clears it from every card row that named it, in one transaction.</summary>
    public async Task DeleteAsync(string userId, Guid locationId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        // The page read caches a collection by its UpdatedAt, so every collection that loses the
        // location gets a new one; otherwise its cached rows would still name the deleted location.
        var now = clock.GetUtcNow().UtcDateTime;
        var decks = await db.Collections.IgnoreQueryFilters().Where(d => d.IsDeck && d.UserId == userId
            && d.Cards.Any(c => c.StorageLocationId == locationId)).Select(d => d.Id).ToArrayAsync(ct);
        foreach (var id in decks)
            await DeckHistory.CaptureAsync(db, new() { DeckId = id, Kind = DeckChange.Bulk }, ct);
        await db.Collections.IgnoreQueryFilters()
            .Where(c => c.UserId == userId && c.Cards.Any(card => card.StorageLocationId == locationId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, now), ct).ConfigureAwait(false);
        // IgnoreQueryFilters: rows in a hidden (undoable) collection must lose the location too.
        await db.CollectionCards.IgnoreQueryFilters()
            .Where(c => c.StorageLocationId == locationId && c.Collection.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.StorageLocationId, (Guid?)null), ct).ConfigureAwait(false);
        var deleted = await db.StorageLocations
            .Where(l => l.Id == locationId && l.UserId == userId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        if (deleted == 0)
            throw new ResourceNotFoundException("Location not found");
        if (decks.Length > 0)
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Throws 404 unless <paramref name="locationId"/> is null or one of the user's locations.
    /// Every path that points a card row at a location calls this first.</summary>
    internal static async Task EnsureOwnedAsync(MtgEngineDbContext db, string userId, Guid? locationId, CancellationToken ct)
    {
        if (locationId is { } id && !await db.StorageLocations.AnyAsync(l => l.Id == id && l.UserId == userId, ct).ConfigureAwait(false))
            throw new ResourceNotFoundException("Location not found");
    }

    /// <summary>What a user sees when a wishlist row is given a location: wanted cards are not on any shelf.</summary>
    public const string WishlistDetail = "A wishlist holds cards you want, so they have no storage location.";

    /// <summary>
    /// <see cref="EnsureOwnedAsync"/>, and a wishlist refuses any location too: its cards are wanted, not
    /// owned, so they have no place and no row of one counts toward a location.
    /// </summary>
    internal static async Task EnsureCanFileAsync(MtgEngineDbContext db, string userId, Guid collectionId, Guid? locationId, CancellationToken ct)
    {
        if (locationId is null)
            return;
        await EnsureOwnedAsync(db, userId, locationId, ct).ConfigureAwait(false);
        if (await db.Collections.AnyAsync(c => c.Id == collectionId && c.Kind == CollectionKinds.Wishlist, ct).ConfigureAwait(false))
            throw new InvalidRequestException(WishlistDetail);
    }

    private Task<StorageLocationDto?> FindByNameAsync(string userId, string name, CancellationToken ct) =>
        db.StorageLocations.AsNoTracking()
            .Where(l => l.UserId == userId && l.Name == name)
            .Select(l => new StorageLocationDto(l.Id, l.Name))
            .FirstOrDefaultAsync(ct);

    private static string CleanName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > StorageLocation.NameMaxLength)
            throw new InvalidRequestException($"Enter a location name up to {StorageLocation.NameMaxLength} characters.");
        return trimmed;
    }
}

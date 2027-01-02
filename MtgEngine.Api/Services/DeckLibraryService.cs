using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>Owner-only folder, order and copy operations. SQLite write transactions cover the
/// membership checks as well as the changes, including the per-account folder limit.</summary>
public sealed class DeckLibraryService(MtgEngineDbContext db, ICardHistoryService history)
{
    private IQueryable<DeckFolder> Folders(string owner) => db.DeckFolders.Where(f => f.UserId == owner);

    internal static async Task EnsureFolderAsync(MtgEngineDbContext db, string owner, Guid? id, CancellationToken ct)
    {
        if (id.HasValue && !await db.DeckFolders.AnyAsync(f => f.UserId == owner && f.Id == id, ct))
            throw new ResourceNotFoundException("Folder not found");
    }

    public Task<DeckFolderDto[]> ListAsync(string owner, CancellationToken ct) =>
        Folders(owner).OrderBy(f => f.Position).Select(f => new DeckFolderDto(f.Id, f.Name)).ToArrayAsync(ct);

    public async Task<DeckFolderDto> SaveAsync(string owner, Guid? id, DeckFolderRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var folders = await Folders(owner).OrderBy(f => f.Position).ToListAsync(ct);
        var name = request.Name;
        var key = name.ToUpperInvariant();
        var folder = folders.SingleOrDefault(f => f.Id == id);
        if (id.HasValue && folder is null)
            throw new ResourceNotFoundException("Folder not found");
        if (folders.Any(f => f.Id != id && f.NameKey == key))
            throw new InvalidResourceStateException("A folder already has that name.");
        if (folder is null)
        {
            if (folders.Count >= DeckFolder.MaxPerUser)
                throw new InvalidResourceStateException("You can keep up to 100 deck folders.");
            folder = new DeckFolder
            {
                UserId = owner,
                Name = name,
                NameKey = key,
                Position = (folders.LastOrDefault()?.Position ?? -1) + 1,
            };
            db.DeckFolders.Add(folder);
        }
        else
        {
            folder.Name = name;
            folder.NameKey = key;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(folder.Id, folder.Name);
    }

    public async Task DeleteAsync(string owner, Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Hidden decks can come back on Undo. They must lose the old rank as well as the folder.
        await db.Collections.IgnoreQueryFilters().Where(d => d.UserId == owner && d.FolderId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.FolderId, (Guid?)null)
                .SetProperty(d => d.DeckOrder, (int?)null), ct);
        if (await Folders(owner).Where(f => f.Id == id).ExecuteDeleteAsync(ct) == 0)
            throw new ResourceNotFoundException("Folder not found");
        await tx.CommitAsync(ct);
    }

    private static bool Complete(Guid[] current, Guid[] requested) =>
        current.Length == requested.Length && current.ToHashSet().SetEquals(requested);

    public async Task OrderFoldersAsync(string owner, Guid[] ids, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var current = await Folders(owner).Select(f => f.Id).ToArrayAsync(ct);
        if (!Complete(current, ids))
            throw new InvalidResourceStateException("The folders changed. Reload the list.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE DeckFolders SET Position = j.key
            FROM json_each({JsonSerializer.Serialize(ids)}) AS j
            WHERE DeckFolders.UserId = {owner} AND DeckFolders.Id = upper(j.value)
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static IOrderedQueryable<Collection> Ordered(IQueryable<Collection> decks) =>
        decks.OrderBy(d => d.Folder!.Position).ThenBy(d => d.DeckOrder)
            .ThenByDescending(d => d.DeckOrder == null ? d.UpdatedAt : (DateTime?)null).ThenBy(d => d.Id);

    public async Task OrderDecksAsync(string owner, DeckOrderRequest order, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await EnsureFolderAsync(db, owner, order.FolderId, ct);
        var current = await Ordered(db.Collections.Where(d => d.UserId == owner && d.IsDeck && d.FolderId == order.FolderId))
            .Select(d => new { d.Id, d.DeckOrder }).ToArrayAsync(ct);
        var ids = current.Select(d => d.Id).ToArray();
        var ranked = current.Where(d => d.DeckOrder.HasValue).Select(d => d.Id).ToArray();
        if (!Complete(ids, order.Seen) || !Complete(ids, order.DeckIds) || !order.Seen.Intersect(ranked).SequenceEqual(ranked))
            throw new InvalidResourceStateException("The decks changed. Reload the list.");
        // A single parameterized update also works for lists larger than SQLite's parameter limit.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE Collections SET DeckOrder = j.key
            FROM json_each({JsonSerializer.Serialize(order.DeckIds)}) AS j
            WHERE Collections.UserId = {owner} AND Collections.Id = upper(j.value)
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static string CopyName(string name)
    {
        const string suffix = " (Copy)";
        var length = Math.Min(name.Length, Collection.DeckNameLimit - suffix.Length);
        if (length > 0 && char.IsHighSurrogate(name[length - 1]))
            length--;
        return name[..length] + suffix;
    }

    internal static Dictionary<Guid, DeckCategory> CopyCategories(Collection source, Guid deckId) =>
        source.Categories.ToDictionary(c => c.Id, c => new DeckCategory
        {
            DeckId = deckId,
            Name = c.Name,
            NameKey = c.NameKey,
            Position = c.Position,
        });

    public async Task<DuplicateDeckDto> DuplicateAsync(string owner, Guid deckId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var source = await DeckCategoryService.ReadWithCardsAsync(db,
            db.Collections.Where(d => d.Id == deckId && d.IsDeck && d.UserId == owner), ct)
            ?? throw new ResourceNotFoundException("Deck not found");
        var copy = new Collection(owner, CopyName(source.Name), source.Description, true, source.CoverUri)
        {
            Format = source.Format,
            FolderId = source.FolderId,
            CommanderOracleId = source.CommanderOracleId,
            SecondaryCommanderOracleId = source.SecondaryCommanderOracleId,
            Notes = source.Notes,
            Tags = [.. source.Tags],
        };
        var categories = CopyCategories(source, copy.Id);
        copy.Categories = [.. categories.Values];
        foreach (var row in source.Cards)
        {
            ct.ThrowIfCancellationRequested();
            var clone = (Snapshot.From(row) with { Id = Guid.NewGuid(), CollectionId = copy.Id }).ToCard();
            clone.StorageLocationId = null;
            clone.CategoryIds = [.. row.CategoryIds.Select(id => categories[id].Id)];
            copy.Cards.Add(clone);
            history.RecordFinishes(copy, clone, CollectionCardEventType.Added, clone.Quantity, clone.QuantityFoil,
                clone.Quantity, clone.QuantityFoil, quantityEtchedDelta: clone.QuantityEtched, quantityEtchedAfter: clone.QuantityEtched);
        }
        using var action = new DeckHistory(DeckChange.Copy);
        db.Collections.Add(copy);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new InvalidResourceStateException("The deck could not be copied.");
        }
        await tx.CommitAsync(ct);
        return new(copy.Id, copy.Name, copy.FolderId);
    }
}

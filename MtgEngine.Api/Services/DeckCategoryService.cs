using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>Like folder writes, take the SQLite write lock before reading ownership, names or membership.</summary>
public sealed class DeckCategoryService(MtgEngineDbContext db)
{
    private const string Missing = "Category not found";

    private async Task<Collection> OwnedAsync(string owner, Guid deckId, CancellationToken ct) =>
        await db.Collections.Include(d => d.Categories)
            .SingleOrDefaultAsync(d => d.Id == deckId && d.UserId == owner && d.IsDeck, ct)
            ?? throw new ResourceNotFoundException("Deck not found");

    internal static DeckCategoryDto[] Ordered(Collection deck) =>
        [.. deck.Categories.OrderBy(c => c.Position).Select(c => new DeckCategoryDto(c.Id, c.Name))];

    // Read both lists consistently without a cards × categories join or holding a lock during catalogue lookups.
    internal static async Task<Collection?> ReadWithCardsAsync(MtgEngineDbContext db, IQueryable<Collection> decks, CancellationToken ct)
    {
        await using var snapshot = db.Database.CurrentTransaction is null && db.Database.IsSqlite()
            ? await db.Database.BeginReadSnapshotAsync(ct) : null;
        return await decks.AsNoTracking().AsSplitQuery().Include(d => d.Cards).Include(d => d.Categories).SingleOrDefaultAsync(ct);
    }

    public async Task<DeckCategoryDto[]> ListAsync(string owner, Guid deckId, CancellationToken ct) =>
        Ordered(await OwnedAsync(owner, deckId, ct));

    private async Task SaveDeckAsync(Collection deck, CancellationToken ct)
    {
        deck.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<DeckCategoryDto> SaveAsync(string owner, Guid deckId, Guid? id, DeckCategoryRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deck = await OwnedAsync(owner, deckId, ct);
        var category = deck.Categories.SingleOrDefault(c => c.Id == id);
        if (id.HasValue && category is null)
            throw new ResourceNotFoundException(Missing);
        var name = request.Name;
        var key = name.ToUpperInvariant();
        if (deck.Categories.Any(c => c.Id != id && c.NameKey == key))
            throw new InvalidResourceStateException("A category already has that name.");
        if (category is null)
        {
            if (deck.Categories.Count >= DeckCategory.MaxPerDeck)
                throw new InvalidResourceStateException("You can keep up to 40 deck categories.");
            category = new DeckCategory
            {
                DeckId = deckId,
                Name = name,
                NameKey = key,
                Position = (deck.Categories.Max(c => (int?)c.Position) ?? -1) + 1,
            };
            db.DeckCategories.Add(category);
        }
        else
        {
            category.Name = name;
            category.NameKey = key;
        }
        await SaveDeckAsync(deck, ct);
        await tx.CommitAsync(ct);
        return new(category.Id, name);
    }

    public async Task OrderAsync(string owner, Guid deckId, Guid[] ids, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deck = await OwnedAsync(owner, deckId, ct);
        if (deck.Categories.Count != ids.Length || !deck.Categories.Select(c => c.Id).ToHashSet().SetEquals(ids))
            throw new InvalidResourceStateException("The categories changed. Reload the deck.");
        foreach (var category in deck.Categories)
            category.Position = Array.IndexOf(ids, category.Id);
        await SaveDeckAsync(deck, ct);
        await tx.CommitAsync(ct);
    }

    public async Task DeleteAsync(string owner, Guid deckId, Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deck = await OwnedAsync(owner, deckId, ct);
        var category = deck.Categories.SingleOrDefault(c => c.Id == id) ?? throw new ResourceNotFoundException(Missing);
        // Remove exactly one array entry in place, promoting the next id if the main one was deleted.
        await DeckHistory.CaptureAsync(db, new() { DeckId = deckId, Kind = DeckChange.Categories }, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE CollectionCards SET CategoryIds = json_remove(CategoryIds,
                (SELECT fullkey FROM json_each(CategoryIds) WHERE upper(value) = {id}))
            WHERE CollectionId = {deckId} AND instr(upper(CategoryIds), {id}) > 0
            """, ct);
        db.DeckCategories.Remove(category);
        await SaveDeckAsync(deck, ct);
        await tx.CommitAsync(ct);
    }

    internal static Guid[] Combine(Guid[] current, Guid[] added)
    {
        var result = current.Union(added).ToArray();
        if (result.Length > DeckCategory.MaxPerCard)
            throw new InvalidResourceStateException("A card can have up to 10 categories.");
        return result;
    }

    public async Task AssignAsync(string owner, Guid deckId, CardCategoriesRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deck = await OwnedAsync(owner, deckId, ct);
        var ids = request.CategoryIds;
        if (ids.Distinct().Count() != ids.Length)
            throw new InvalidRequestException("Choose each category only once.");
        if (ids.Except(deck.Categories.Select(c => c.Id)).Any())
            throw new ResourceNotFoundException(Missing);
        var rows = await db.CollectionCards.Where(c => c.CollectionId == deckId && request.CardIds.Contains(c.Id))
            .Select(c => new { c.Id, c.CategoryIds }).ToListAsync(ct);
        if (rows.Count != request.CardIds.Distinct().Count())
            throw new ResourceNotFoundException("One or more cards no longer exist.");
        var changes = new Dictionary<Guid, Guid[]>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            changes[row.Id] = request.Action switch
            {
                "add" => Combine(row.CategoryIds, ids),
                "remove" => [.. row.CategoryIds.Except(ids)],
                _ => ids,
            };
        }
        await DeckHistory.CaptureAsync(db, new() { DeckId = deckId, Kind = DeckChange.Categories }, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE CollectionCards SET CategoryIds = j.value
            FROM json_each({JsonSerializer.Serialize(changes)}) AS j
            WHERE CollectionCards.CollectionId = {deckId} AND CollectionCards.Id = upper(j.key)
            """, ct);
        await SaveDeckAsync(deck, ct);
        await tx.CommitAsync(ct);
    }
}

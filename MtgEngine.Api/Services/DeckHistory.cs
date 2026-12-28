using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;
using Snapshot = MtgEngine.Api.Services.CollectionMetadataService.Snapshot;

namespace MtgEngine.Api.Services;

/// <summary>One action may span several saves, including independently committed AI swaps.
/// Only continue a batch while its entry is still the latest committed change.</summary>
internal sealed class DeckHistory : IDisposable
{
    private static readonly AsyncLocal<DeckHistory?> _current = new();
    private readonly DeckHistory? _parent = _current.Value;
    private readonly DeckChange _kind;
    private DeckHistoryEntry? _last;
    private readonly Guid? _row;
    private readonly string? _name, _from, _to;

    internal static string? Label(string? text) => text is { Length: > 200 } ? text[..(char.IsHighSurrogate(text[199]) ? 199 : 200)] : text;
    private static string? Commanders(Collection deck) => deck.SecondaryCommanderOracleId is { } partner
        ? $"{deck.CommanderOracleId} / {partner}" : deck.CommanderOracleId;
    internal static DeckHistory? SingleSwap() => _current.Value is null ? new(DeckChange.Swaps) : null;

    internal DeckHistory(DeckChange kind, Guid? row = null, string? name = null, string? from = null, string? to = null)
    {
        _kind = kind;
        (_row, _name, _from, _to) = (row, name, from, to);
        _current.Value = this;
    }

    public void Dispose() => _current.Value = _parent;

    internal sealed record State(string Name, string? Format, string? CommanderOracleId, string? SecondaryCommanderOracleId,
        string? Notes, string? Description, string? CoverUri, List<string> Tags, DeckCategory[] Categories, Snapshot[] Rows);

    private static byte[] Pack(Collection deck, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rows = deck.Cards.Select(c =>
            {
                ct.ThrowIfCancellationRequested();
                return Snapshot.From(c);
            }).ToArray();
            JsonSerializer.Serialize(zip, new State(deck.Name, deck.Format, deck.CommanderOracleId, deck.SecondaryCommanderOracleId,
                deck.Notes, deck.Description, deck.CoverUri, deck.Tags, [.. deck.Categories.OrderBy(c => c.Position)], rows));
        }
        return buffer.ToArray();
    }

    internal static State Read(byte[] bytes)
    {
        using var zip = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<State>(zip)!;
    }

    // SQL writers stage their snapshot before running SQL. Discover all other writers from
    // the change tracker, including a row-only edit that doesn't touch the parent at all.
    internal static DeckHistoryEntry[] Tracked(MtgEngineDbContext db)
    {
        var changes = db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        var staged = changes.Select(e => e.Entity).OfType<DeckHistoryEntry>().Select(e => e.DeckId).ToHashSet();
        var result = new Dictionary<Guid, DeckHistoryEntry>();
        foreach (var e in changes)
        {
            if (e.Entity is Collection { IsDeck: false } binder)
                staged.Add(binder.Id);
            if (e.Entity is Collection { IsDeck: true } deck && e.State != EntityState.Deleted)
            {
                var kind = e.State == EntityState.Added ? DeckChange.Create
                    : e.Property(nameof(deck.DeletedAt)).IsModified ? DeckChange.Delete
                    : e.Property(nameof(deck.Format)).IsModified ? DeckChange.Format
                    : e.Property(nameof(deck.Name)).IsModified ? DeckChange.Name
                    : e.Property(nameof(deck.CommanderOracleId)).IsModified || e.Property(nameof(deck.SecondaryCommanderOracleId)).IsModified
                        ? DeckChange.Commander : DeckChange.Details;
                if (kind == DeckChange.Details && !e.Properties.Any(p => p.IsModified && p.Metadata.Name is not ("UpdatedAt" or "FolderId" or "DeckOrder")))
                    continue;
                var to = kind == DeckChange.Format ? deck.Format : kind == DeckChange.Commander ? Commanders(deck) : deck.Name;
                result[deck.Id] = new() { DeckId = deck.Id, Kind = kind, To = to };
            }
        }
        foreach (var e in changes)
        {
            if (e.Entity is DeckCategory category)
                result.TryAdd(category.DeckId, new() { DeckId = category.DeckId, Kind = DeckChange.Categories });
            if (e.Entity is not CollectionCard row)
                continue;
            var id = row.CollectionId;
            var board = (string?)e.Property(nameof(row.Board)).OriginalValue;
            var kind = e.State == EntityState.Deleted ? DeckChange.Remove : e.State == EntityState.Added ? DeckChange.Add
                : board != row.Board ? DeckChange.Move : DeckChange.Edit;
            if (!result.TryGetValue(id, out var entry))
                result[id] = entry = new()
                {
                    DeckId = id,
                    Kind = kind,
                    RowId = row.Id,
                    OracleId = row.OracleId,
                    From = kind == DeckChange.Add ? null : board,
                    To = kind == DeckChange.Remove ? null : row.Board,
                };
            entry.Count += (_current.Value?._kind ?? entry.Kind) == DeckChange.Edit ? row.Quantity + row.QuantityFoil + row.QuantityEtched : 1;
        }
        return [.. result.Values.Where(e => !staged.Contains(e.DeckId))];
    }

    internal static async Task JoinAsync(MtgEngineDbContext db, DeckHistoryEntry change, CancellationToken ct)
    {
        if (change.RowId is null)
            return;
        var last = await db.DeckHistory.AsNoTracking().Where(h => h.DeckId == change.DeckId && h.Id != change.Id)
            .OrderByDescending(h => h.Id).FirstOrDefaultAsync(ct);
        if (last is null || last.Kind != change.Kind || last.RowId != change.RowId ||
            last.CreatedAt < change.CreatedAt.AddSeconds(-60))
            return;
        change.Before = last.Before;
        change.From = last.From;
        if (change.Kind == DeckChange.Add)
            change.Count += last.Count;
        await db.DeckHistory.Where(h => h.Id == last.Id).ExecuteDeleteAsync(ct);
    }

    internal static async Task<DeckHistoryEntry?> CaptureAsync(MtgEngineDbContext db, DeckHistoryEntry change, CancellationToken ct)
    {
        db.DiscardHistory(staleOnly: true);
        var id = change.DeckId;
        var originalKind = change.Kind;
        var group = _current.Value;
        change.CreatedAt = db.Clock.GetUtcNow().UtcDateTime;
        change.Kind = group?._kind ?? change.Kind;
        if (group is not null)
        {
            change.From = group._from;
            if (originalKind != DeckChange.Create)
                change.To = group._to;
            change.CardName = Label(group._name);
            change.RowId = group._row;
            change.OracleId = group._row is null ? null : change.OracleId;
        }
        var previous = group?._last;
        if (previous is not null && previous.DeckId == id && previous.Id != 0 &&
            await db.DeckHistory.Where(h => h.DeckId == id).MaxAsync(h => (long?)h.Id, ct) == previous.Id)
        {
            // Reissue the id so a restore based on an earlier page sees a stale revision.
            await db.DeckHistory.Where(h => h.Id == previous.Id).ExecuteDeleteAsync(ct);
            change.Before = previous.Before;
            change.Count = previous.Count + (change.Kind == DeckChange.Swaps && originalKind != DeckChange.Add ? 0 : change.Count);
        }
        else
        {
            var deck = originalKind == DeckChange.Create ? new Collection { Name = change.To! } :
                await db.Collections.IgnoreQueryFilters().AsNoTracking().AsSplitQuery().Include(d => d.Cards).Include(d => d.Categories)
                    .SingleOrDefaultAsync(d => d.Id == id && d.IsDeck, ct);
            if (deck is null)
                return null;
            change.Before = Pack(deck, ct);
            if (change.Kind is DeckChange.Commander or DeckChange.Name or DeckChange.Format)
                change.From = change.Kind == DeckChange.Name ? deck.Name : change.Kind == DeckChange.Format ? deck.Format : Commanders(deck);
        }
        if (group is not null)
            group._last = change;
        change.From = Label(change.From);
        change.To = Label(change.To);
        if (change.Kind is DeckChange.Edit or DeckChange.Move)
            await JoinAsync(db, change, ct);
        db.DeckHistory.Add(change);
        db.HistoryStagedIn = db.Database.CurrentTransaction?.TransactionId;
        return change;
    }
}

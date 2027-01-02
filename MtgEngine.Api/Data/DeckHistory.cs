using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Data;

/// <summary>One action may span several saves, including independently committed AI swaps.
/// Only continue a batch while its entry is still the latest committed change.</summary>
internal sealed class DeckHistory : IDisposable
{
    internal const int EntryLimit = 200;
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

    // Several saves can share one transaction. On failure return to the preceding commit:
    // SQLite can immediately give the rolled-back revision id to an unrelated writer.
    internal sealed class BatchStep(MtgEngineDbContext db) : IDisposable
    {
        private readonly DeckHistory? _group = _current.Value;
        private readonly DeckHistoryEntry? _previous = _current.Value?._last;
        private bool _committed;

        internal void Committed() => _committed = true;

        public void Dispose()
        {
            if (_committed)
                return;
            if (_group is not null)
                _group._last = _previous;
            // The build loop keeps writing after a failed add. Don't retry its pending
            // card or event on the next save. Swaps clear their tracker on rollback.
            if (_group?._kind == DeckChange.Build)
                db.ChangeTracker.Clear();
        }
    }

    internal DeckHistory(DeckChange kind, Guid? row = null, string? name = null, string? from = null, string? to = null)
    {
        _kind = kind;
        (_row, _name, _from, _to) = (row, name, from, to);
        _current.Value = this;
    }

    public void Dispose() => _current.Value = _parent;

    internal sealed record State(string Name, string? Format, string? CommanderOracleId, string? SecondaryCommanderOracleId,
        string? Notes, string? Description, string? CoverUri, List<string> Tags, DeckCategory[] Categories, Snapshot[] Rows,
        string? CommanderColor = null);

    // Read the stored rows even for a tracked edit: the tracker already has the new counts.
    // Undo can capture a hidden deck. Restore has already checked ownership under the lock.
    internal sealed record Contents(Collection Deck, CollectionCard[] Cards, DeckCategory[] Categories);

    internal static async Task<Contents> LoadContentsAsync(MtgEngineDbContext db, Collection deck, CancellationToken ct)
    {
        var cards = await db.CollectionCards.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.CollectionId == deck.Id).ToArrayAsync(ct);
        var categories = await db.DeckCategories.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.DeckId == deck.Id).OrderBy(c => c.Position).ToArrayAsync(ct);
        return new(deck, cards, categories);
    }

    private static async Task<Contents?> LoadAsync(MtgEngineDbContext db, Guid id, CancellationToken ct)
    {
        var deck = await db.Collections.IgnoreQueryFilters().AsNoTracking().Where(d => d.Id == id && d.IsDeck)
            .Select(d => new Collection
            {
                Id = d.Id,
                Name = d.Name,
                Format = d.Format,
                CommanderOracleId = d.CommanderOracleId,
                SecondaryCommanderOracleId = d.SecondaryCommanderOracleId,
                CommanderColor = d.CommanderColor,
                Notes = d.Notes,
                Description = d.Description,
                CoverUri = d.CoverUri,
                Tags = d.Tags,
            }).SingleOrDefaultAsync(ct);
        return deck is null ? null : await LoadContentsAsync(db, deck, ct);
    }

    private static byte[] Pack(Contents contents, CancellationToken ct)
    {
        var deck = contents.Deck;
        using var buffer = new MemoryStream();
        using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var rows = contents.Cards.Select(c =>
            {
                ct.ThrowIfCancellationRequested();
                return Snapshot.From(c);
            }).ToArray();
            JsonSerializer.Serialize(zip, new State(
                deck.Name,
                deck.Format,
                deck.CommanderOracleId,
                deck.SecondaryCommanderOracleId,
                deck.Notes,
                deck.Description,
                deck.CoverUri,
                deck.Tags,
                contents.Categories,
                rows,
                deck.CommanderColor));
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

    // The (DeckId, Id) index bounds the scan to this deck. A pending insert needs one
    // free slot. SQL adds already have an id by the time we know which row they joined.
    internal static Task TrimAsync(MtgEngineDbContext db, DeckHistoryEntry change, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM DeckHistory WHERE Id IN (
                SELECT Id FROM DeckHistory WHERE DeckId = {change.DeckId}
                ORDER BY Id DESC LIMIT -1 OFFSET {(change.Id == 0 ? EntryLimit - 1 : EntryLimit)})
            """, ct);

    internal static async Task<bool> JoinAsync(MtgEngineDbContext db, DeckHistoryEntry change, CancellationToken ct)
    {
        if (change.RowId is null)
            return false;
        var last = await db.DeckHistory.Where(h => h.DeckId == change.DeckId && h.Id != change.Id)
            .OrderByDescending(h => h.Id).Select(h => new { h.Id, h.Kind, h.RowId, h.CreatedAt, h.From, h.To, h.Count })
            .FirstOrDefaultAsync(ct);
        if (last is null || last.Kind != change.Kind || last.RowId != change.RowId ||
            (change.Kind == DeckChange.Move && (last.To != change.From || last.From == change.To)) ||
            last.CreatedAt < change.CreatedAt.AddSeconds(-60))
            return false;
        var previous = db.DeckHistory.Where(h => h.Id == last.Id);
        change.Before = await previous.Select(h => h.Before).SingleAsync(ct);
        change.From = last.From;
        if (change.Kind == DeckChange.Add)
            change.Count += last.Count;
        await previous.ExecuteDeleteAsync(ct);
        return true;
    }

    internal static Task<DeckHistoryEntry?> CaptureAsync(MtgEngineDbContext db, DeckHistoryEntry change, CancellationToken ct) =>
        CaptureAsync(db, change, null, ct);

    internal static async Task<DeckHistoryEntry?> CaptureAsync(MtgEngineDbContext db, DeckHistoryEntry change, Contents? before, CancellationToken ct)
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
            if (group._row is null && change.Kind != DeckChange.Move)
                change.OracleId = null;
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
        else if (change.Kind is not (DeckChange.Edit or DeckChange.Move) || !await JoinAsync(db, change, ct))
        {
            before ??= originalKind == DeckChange.Create
                ? new Contents(new Collection { Name = change.To! }, [], [])
                : await LoadAsync(db, id, ct);
            if (before is null)
                return null;
            var deck = before.Deck;
            change.Before = Pack(before, ct);
            if (change.Kind is DeckChange.Commander or DeckChange.Name or DeckChange.Format)
                change.From = change.Kind == DeckChange.Name ? deck.Name : change.Kind == DeckChange.Format ? deck.Format : Commanders(deck);
        }
        if (group is not null)
            group._last = change;
        change.From = Label(change.From);
        change.To = Label(change.To);
        if (originalKind != DeckChange.Create && !(change.Kind == DeckChange.Add && change.RowId is null))
            await TrimAsync(db, change, ct);
        db.DeckHistory.Add(change);
        db.HistoryStagedIn = db.Database.CurrentTransaction?.TransactionId;
        return change;
    }
}

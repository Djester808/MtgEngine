using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using Xunit.Abstractions;

namespace MtgEngine.Api.Tests;

public sealed class BulkAndImportSeenTests(ITestOutputHelper output)
{
    private const string Owner = "owner";

    // Like DeckHistoryTests, commit the other tab's change just before SQLite takes the
    // write lock. Start with the original entities still tracked in the reader.
    private sealed class BeforeLock : DbTransactionInterceptor
    {
        public Func<MtgEngineDbContext, Task>? Write { get; set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Write is { } write)
            {
                Write = null;
                await using var other = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
                await write(other);
            }
            return result;
        }
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Count++;
            return result;
        }
    }

    private static MtgEngineDbContext Database(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite("Data Source=:memory:").AddInterceptors(interceptors).Options);

    private static async Task SeedAsync(MtgEngineDbContext db, Collection collection, params CollectionCard[] rows)
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.Add(collection);
        db.CollectionCards.AddRange(rows);
        await db.SaveChangesAsync();
    }

    // Bind the wire shape so these tests can also run on the pre-change server.
    private static T Request<T>(object body) =>
        JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web).Deserialize<T>(JsonSerializerOptions.Web)!;

    private sealed class Writer
    {
        private readonly CollectionImportService _importer;
        public CollectionMutationUndoService Undo { get; }
        public CollectionMetadataService Metadata { get; }
        public UndoableCollectionChanges Changes { get; }

        public Writer(MtgEngineDbContext db, ImportCatalog catalog)
        {
            var clock = new ManualClock();
            var history = new CardHistoryService(db);
            _importer = new(db, catalog, history, clock, NullLogger<CollectionImportService>.Instance);
            Undo = new(db, clock, history);
            Metadata = new(db, clock, history, catalog);
            Changes = new(new CollectionService(db, catalog, history), Undo, _importer);
        }

        public async Task<Guid> RemoveAsync(Collection collection, Guid[] cardIds, SeenCollectionCard?[]? seen)
        {
            var body = new { cardIds, action = "remove", seen };
            if (collection.IsDeck)
                return (await Changes.DeckBulkAsync(collection.Id, Owner, Request<DeckBulkRequest>(body), default)).Change.Token;
            return (await Metadata.BulkAsync(collection.Id, Owner, Request<CollectionBulkRequest>(body), default)).UndoToken;
        }

        public async Task<CollectionImportRequest> PreviewAsync(Guid id, string file)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(file));
            var preview = await _importer.PreviewAsync(id, Owner, stream, stream.Length, null, default);
            Assert.NotEmpty(preview.Rows);
            Assert.Equal(preview.Rows.Length, preview.Matched);
            return Request<CollectionImportRequest>(new
            {
                lines = preview.Rows.Select(r => new
                {
                    r.Match!.ScryfallId,
                    r.Language,
                    r.Board,
                    r.Finish,
                    r.Quantity,
                    seen = r.Match!.Owned,
                }),
            });
        }
    }

    [Theory]
    [InlineData(true, "regular")]
    [InlineData(false, "regular")]
    [InlineData(true, "foil")]
    [InlineData(false, "foil")]
    [InlineData(true, "etched")]
    [InlineData(false, "etched")]
    [InlineData(true, "board")]
    [InlineData(false, "board")]
    [InlineData(true, "printing")]
    public async Task One_changed_row_at_the_lock_refuses_the_whole_removal(bool deck, string change)
    {
        var race = new BeforeLock();
        await using var db = Database(race);
        var collection = new Collection(Owner, "Cards", isDeck: deck);
        var a = new CollectionCard(collection.Id, "a");
        var b = new CollectionCard(collection.Id, "b", quantity: 2, quantityFoil: 3) { QuantityEtched = 4 };
        await SeedAsync(db, collection, a, b);
        var writer = new Writer(db, ImportCatalog.Samples());
        race.Write = other =>
        {
            var target = other.CollectionCards.Where(c => c.Id == b.Id);
            return change switch
            {
                "regular" => target.ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 3)),
                "foil" => target.ExecuteUpdateAsync(s => s.SetProperty(c => c.QuantityFoil, 4)),
                "etched" => target.ExecuteUpdateAsync(s => s.SetProperty(c => c.QuantityEtched, 5)),
                "printing" => target.ExecuteUpdateAsync(s => s.SetProperty(c => c.ScryfallId, "pin")),
                _ => target.ExecuteUpdateAsync(s => s.SetProperty(c => c.Board, "side")),
            };
        };

        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            writer.RemoveAsync(collection, [a.Id, b.Id], [new("main", 1, 0, 0), new("main", 2, 3, 4)]));
        Assert.Equal("Some cards changed. Reload and try again.", error.Message);
        var saved = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
        Assert.Equal(1, saved[a.Id].Quantity);
        var row = saved[b.Id];
        Assert.Equal(change == "printing" ? "pin" : null, row.ScryfallId);
        Assert.Equal((change == "regular" ? 3 : 2, change == "foil" ? 4 : 3, change == "etched" ? 5 : 4, change == "board" ? "side" : "main"),
            (row.Quantity, row.QuantityFoil, row.QuantityEtched, row.Board));
        Assert.False(await db.CollectionUndos.AnyAsync());
        Assert.False(await db.CollectionCardEvents.AnyAsync());
        Assert.Equal(deck ? 1 : 0, await db.DeckHistory.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_rows_still_win_over_a_stale_snapshot_and_partial_lists_are_rejected(bool deck)
    {
        await using var db = Database();
        var collection = new Collection(Owner, "Cards", isDeck: deck);
        var row = new CollectionCard(collection.Id, "a");
        await SeedAsync(db, collection, row);
        var writer = new Writer(db, ImportCatalog.Samples());
        var seen = new SeenCollectionCard("main", 1, 0, 0);
        var gone = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            writer.RemoveAsync(collection, [row.Id, Guid.NewGuid()], [seen with { Quantity = 2 }, seen]));
        Assert.Equal(deck ? "One or more cards no longer exist." : "One or more selected cards are no longer in this collection.", gone.Message);
        foreach (var invalid in new SeenCollectionCard?[][] { [], [null], [seen, seen] })
        {
            var error = await Assert.ThrowsAsync<InvalidRequestException>(() => writer.RemoveAsync(collection, [row.Id], invalid));
            Assert.Equal("Include one snapshot per selected card.", error.Message);
        }
        Assert.False(await db.CollectionUndos.AnyAsync());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Removal_pairs_snapshots_by_request_order_and_undo_restores_every_finish(bool deck, bool check)
    {
        await using var db = Database();
        var collection = new Collection(Owner, "Cards", isDeck: deck);
        var a = new CollectionCard(collection.Id, "a", board: deck ? "commander" : "main");
        var b = new CollectionCard(collection.Id, "b", quantity: 2, quantityFoil: 3, board: "maybe") { QuantityEtched = 4 };
        await SeedAsync(db, collection, a, b);
        var writer = new Writer(db, ImportCatalog.Samples());
        var token = await writer.RemoveAsync(collection, [b.Id, a.Id], check ? [new("maybe", 2, 3, 4), new("main", 1, 0, 0)] : null);
        Assert.False(await db.CollectionCards.AnyAsync());
        db.ChangeTracker.Clear();
        if (deck)
            Assert.True(await writer.Undo.TryUndoAsync(token, Owner, default));
        else
            await writer.Metadata.UndoAsync(token, Owner, default);
        var restored = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
        Assert.Equal(a.Board, restored[a.Id].Board);
        var row = restored[b.Id];
        Assert.Equal(("maybe", 2, 3, 4), (row.Board, row.Quantity, row.QuantityFoil, row.QuantityEtched));
    }

    [Theory]
    [InlineData("Count,Name\n1,Abandon the Post\n7,Sol Ring\n", "regular", 3, 3, 4)]
    [InlineData("1 Abandon the Post\n7 Sol Ring *F*\n", "foil", 2, 4, 4)]
    [InlineData("1 Abandon the Post\n7 Sol Ring *E*\n", "etched", 2, 3, 5)]
    [InlineData("1 Abandon the Post\n7 Sol Ring\n", "etched", 2, 3, 5)]
    [InlineData("1 Abandon the Post\n7 Sol Ring\n", "insert", 1, 0, 0)]
    [InlineData("1 Abandon the Post\n7 Sol Ring\n", "delete", 0, 0, 0)]
    public async Task A_changed_preview_refuses_all_sets_even_when_the_new_count_is_below_the_file_total(
        string file, string change, int regular, int foil, int etched)
    {
        var race = new BeforeLock();
        await using var db = Database(race);
        var collection = new Collection(Owner, "Cards");
        var row = new CollectionCard(collection.Id, ImportCatalog.Oracle(9), ImportCatalog.Id(91), 2, 3) { QuantityEtched = 4 };
        await SeedAsync(db, collection, change == "insert" ? [] : [row]);
        var writer = new Writer(db, ImportCatalog.Samples());
        var request = await writer.PreviewAsync(collection.Id, file);
        race.Write = async other =>
        {
            if (change == "insert")
            {
                other.Add(new CollectionCard(collection.Id, row.OracleId, row.ScryfallId));
                await other.SaveChangesAsync();
            }
            else if (change == "delete")
                Assert.Equal(1, await other.CollectionCards.ExecuteDeleteAsync());
            else
                Assert.Equal(1, await other.CollectionCards.ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Quantity, regular).SetProperty(c => c.QuantityFoil, foil).SetProperty(c => c.QuantityEtched, etched)));
        };

        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            writer.Changes.ImportAsync(collection.Id, Owner, request, default));
        Assert.Equal("Preview the file again.", error.Message);
        var saved = await db.CollectionCards.AsNoTracking().ToArrayAsync();
        if (change == "delete")
            Assert.Empty(saved);
        else
        {
            var kept = Assert.Single(saved);
            Assert.Equal((row.ScryfallId, regular, foil, etched), (kept.ScryfallId, kept.Quantity, kept.QuantityFoil, kept.QuantityEtched));
        }
        Assert.False(await db.CollectionUndos.AnyAsync());
        Assert.False(await db.CollectionCardEvents.AnyAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stale_line_cannot_hide_behind_another_line_for_the_same_row(bool first)
    {
        await using var db = Database();
        var collection = new Collection(Owner, "Cards");
        var row = new CollectionCard(collection.Id, ImportCatalog.Oracle(9), ImportCatalog.Id(91), 2);
        await SeedAsync(db, collection, row);
        var writer = new Writer(db, ImportCatalog.Samples());
        var current = await writer.PreviewAsync(collection.Id, "3 Sol Ring");
        var stale = Request<CollectionImportLine>(new
        {
            row.ScryfallId,
            language = "en",
            finish = "foil",
            quantity = 3,
            seen = new { nonfoil = 1, foil = 0, etched = 0 },
        });
        var other = Assert.Single(current.Lines);
        var request = new CollectionImportRequest(first ? [stale, other] : [other, stale]);
        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            writer.Changes.ImportAsync(collection.Id, Owner, request, default));
        Assert.Equal("Preview the file again.", error.Message);
        Assert.False(await db.CollectionUndos.AnyAsync());
    }

    [Fact]
    public async Task Matching_preview_sets_summed_finishes_and_undo_restores_the_prior_row_and_removes_new_rows()
    {
        await using var db = Database();
        var collection = new Collection(Owner, "Cards");
        var row = new CollectionCard(collection.Id, ImportCatalog.Oracle(9), ImportCatalog.Id(91), 2, 3, "keep", "side")
        {
            QuantityEtched = 4,
            Language = "ja",
        };
        await SeedAsync(db, collection, row);
        var writer = new Writer(db, ImportCatalog.Samples());
        var request = await writer.PreviewAsync(collection.Id,
            "1 Sol Ring | language=ja | board=side\n2 Sol Ring | language=ja | board=side\n6 Sol Ring *F* | language=ja | board=side\n1 Sol Ring\n");
        var result = await writer.Changes.ImportAsync(collection.Id, Owner, request, default);
        Assert.Equal(new CollectionImportResultDto(1, 1, 0, 10), result.Change.Value);
        var saved = await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == row.Id);
        Assert.Equal((3, 6, 4), (saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));
        db.ChangeTracker.Clear();
        Assert.True(await writer.Undo.TryUndoAsync(result.Change.Token, Owner, default));
        var restored = await db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal((row.Id, "ja", "side", 2, 3, 4, "keep"),
            (restored.Id, restored.Language, restored.Board, restored.Quantity, restored.QuantityFoil, restored.QuantityEtched, restored.Notes));
    }

    [Fact]
    public async Task A_row_changed_at_the_lock_refuses_the_whole_move()
    {
        var race = new BeforeLock();
        await using var db = Database(race);
        var source = new Collection(Owner, "Cards", isDeck: false);
        var target = new Collection(Owner, "Trades", isDeck: false);
        var a = new CollectionCard(source.Id, "a");
        var b = new CollectionCard(source.Id, "b", quantity: 2);
        db.Add(target);
        await SeedAsync(db, source, a, b);
        var writer = new Writer(db, ImportCatalog.Samples());
        race.Write = other => other.CollectionCards.Where(c => c.Id == b.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 3));
        MoveCardsRequest Move(int copies) => Request<MoveCardsRequest>(new
        {
            targetCollectionId = target.Id,
            cardIds = new[] { b.Id, a.Id },
            seen = new SeenCollectionCard[] { new("main", copies, 0, 0), new("main", 1, 0, 0) },
        });

        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            writer.Changes.MoveManyAsync(source.Id, Owner, Move(2), default));

        Assert.Equal("Some cards changed. Reload and try again.", error.Message);
        db.ChangeTracker.Clear();
        Assert.All(await db.CollectionCards.AsNoTracking().ToListAsync(), c => Assert.Equal(source.Id, c.CollectionId));
        Assert.False(await db.CollectionUndos.AnyAsync());
        Assert.False(await db.CollectionCardEvents.AnyAsync());

        var before = await db.Collections.Where(c => c.Id == source.Id).Select(c => c.UpdatedAt).SingleAsync();
        // The counts now on the row, in the order of the ids, move all four copies.
        var moved = await writer.Changes.MoveManyAsync(source.Id, Owner, Move(3), default);
        Assert.Equal((2, 4), (moved.Change.Value.CardsMoved, moved.Change.Value.CopiesTransferred));
        Assert.NotEqual(before, await db.Collections.Where(c => c.Id == source.Id).Select(c => c.UpdatedAt).SingleAsync());
    }

    [Theory]
    [InlineData("deck")]
    [InlineData("binder")]
    [InlineData("import")]
    public async Task Five_hundred_checked_rows_take_the_same_number_of_selects_as_one(string action)
    {
        async Task<int> RunAsync(int count)
        {
            var reads = new Reads();
            await using var db = Database(reads);
            var collection = new Collection(Owner, "Cards", isDeck: action == "deck");
            var catalog = new ImportCatalog();
            var rows = Enumerable.Range(1, count).Select(i =>
            {
                catalog.Add($"Card {i}", ImportCatalog.Oracle(i), ImportCatalog.P(ImportCatalog.Id(i), "set", "Set", $"{i}"));
                return new CollectionCard(collection.Id, ImportCatalog.Oracle(i), ImportCatalog.Id(i), i);
            }).ToArray();
            await SeedAsync(db, collection, rows);
            var writer = new Writer(db, catalog);
            reads.Count = 0;
            if (action == "import")
            {
                var file = "Count,Name\n" + string.Join("\n", rows.Select(r => $"501,Card {r.Quantity}"));
                var request = await writer.PreviewAsync(collection.Id, file);
                var result = await writer.Changes.ImportAsync(collection.Id, Owner, request, default);
                Assert.Equal(count, result.Change.Value.Updated);
            }
            else
                await writer.RemoveAsync(collection, [.. rows.Select(r => r.Id)], [.. rows.Select(r => new SeenCollectionCard("main", r.Quantity, 0, 0))]);
            var total = reads.Count;
            Assert.Equal(action == "import" ? count : 0, await db.CollectionCards.CountAsync());
            output.WriteLine($"{action}, {count} rows: {total} SELECTs");
            return total;
        }

        var single = await RunAsync(1);
        Assert.True(single > 0);
        Assert.Equal(single, await RunAsync(500));
    }
}

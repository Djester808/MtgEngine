using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Mono.Cecil;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using Xunit.Abstractions;

namespace MtgEngine.Api.Tests;

[Trait("Scope", "Deck")]
public sealed class DeckHistoryTests(ITestOutputHelper output) : IDisposable
{
    private readonly ApiFactory _api = new();
    public void Dispose() => _api.Dispose();

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

    private async Task<HttpClient> LoginAsync(string name)
    {
        await _api.AddUserAsync(name);
        var http = _api.Client();
        var login = await Body(await http.PostAsJsonAsync("/api/auth/login", new { username = name, password = ApiFactory.Password }));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return http;
    }

    private static async Task<string> Deck(HttpClient http, string name = "Original") =>
        "/api/decks/" + (await Body(await http.PostAsJsonAsync("/api/decks", new { name }))).GetProperty("id").GetGuid();

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(detail, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    private static Task<string[]> Kinds(MtgEngineDbContext db, Guid id) =>
        db.Database.SqlQuery<string>($"SELECT Kind AS Value FROM DeckHistory WHERE DeckId = {id} ORDER BY Id").ToArrayAsync();

    internal static async Task<JsonElement> Before(MtgEngineDbContext db, Guid id)
    {
        byte[] bytes = await db.Database.SqlQuery<byte[]>($"SELECT Before AS Value FROM DeckHistory WHERE DeckId = {id} ORDER BY Id DESC LIMIT 1").SingleAsync();
        using var stream = new BrotliStream(new MemoryStream(bytes), CompressionMode.Decompress);
        return await JsonSerializer.DeserializeAsync<JsonElement>(stream);
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new() { OracleId = oracleId, Name = "Sol Ring" });
    }

    [Fact]
    public async Task Tracked_writes_capture_one_complete_before_state_per_deck_even_without_a_service()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var first = new Collection("owner", "First", isDeck: true) { Format = "commander", CommanderOracleId = "a", SecondaryCommanderOracleId = "b" };
            var second = new Collection("owner", "Second", isDeck: true);
            var binder = new Collection("owner", "Binder");
            var one = new DeckCategory { DeckId = first.Id, Name = "Ramp", NameKey = "RAMP", Position = 1 };
            var two = new DeckCategory { DeckId = first.Id, Name = "Draw", NameKey = "DRAW", Position = 0 };
            var row = new CollectionCard(first.Id, "oracle", "pin", 2, 3, "notes", "side")
            {
                QuantityEtched = 4,
                FinishMetadataJson = """{"foil":{"Condition":"NM"}}""",
                CategoryIds = [one.Id, two.Id],
            };
            db.AddRange(first, second, binder, one, two, row);
            await db.SaveChangesAsync();
            row.Notes = "changed";
            one.Name = "New";
            first.CommanderOracleId = null;
            second.Name = binder.Name = "Other";
            await db.SaveChangesAsync();
            Assert.Empty(await Kinds(db, binder.Id));
            Assert.Equal(["Create", "Name"], await Kinds(db, second.Id));
            Assert.Equal(["Create", "Commander"], await Kinds(db, first.Id));
            Assert.Equal("a / b", await db.Database.SqlQueryRaw<string>("SELECT \"From\" AS Value FROM DeckHistory WHERE Kind = 'Commander'").SingleAsync());
            var state = await Before(db, first.Id);
            Assert.Equal("First", state.GetProperty("Name").GetString());
            Assert.Equal("commander", state.GetProperty("Format").GetString());
            Assert.Equal("a", state.GetProperty("CommanderOracleId").GetString());
            Assert.Equal("b", state.GetProperty("SecondaryCommanderOracleId").GetString());
            Assert.Equal(["Draw", "Ramp"], state.GetProperty("Categories").EnumerateArray().Select(c => c.GetProperty("Name").GetString()));
            var saved = Assert.Single(state.GetProperty("Rows").EnumerateArray());
            Assert.Equal(row.Id, saved.GetProperty("Id").GetGuid());
            Assert.Equal("pin", saved.GetProperty("ScryfallId").GetString());
            Assert.Equal("notes", saved.GetProperty("Notes").GetString());
            Assert.Equal("side", saved.GetProperty("Board").GetString());
            Assert.Equal(row.FinishMetadataJson, saved.GetProperty("FinishMetadataJson").GetString());
            Assert.Equal([one.Id, two.Id], saved.GetProperty("CategoryIds").Deserialize<Guid[]>()!);
            Assert.Equal([2, 3, 4], new[] { "Quantity", "QuantityFoil", "QuantityEtched" }.Select(p => saved.GetProperty(p).GetInt32()));
            return true;
        });
    }

    [Fact]
    public async Task Header_changes_keep_tags_and_notes_through_a_legacy_rename_and_ignore_library_order()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "First", isDeck: true);
            db.Add(deck);
            await db.SaveChangesAsync();
            await service.UpdateDeckAsync(deck.Id, "owner", new() { Format = "commander" });
            await service.UpdateDeckAsync(deck.Id, "owner", new() { SecondaryCommanderOracleId = "second" });
            await service.UpdateDeckAsync(deck.Id, "owner", new() { Tags = ["one"], Notes = "preserve" });
            await service.UpdateCollectionAsync(deck.Id, "owner", new("Renamed"));
            deck.DeckOrder = 2;
            await db.SaveChangesAsync();
            Assert.Equal(["Create", "Format", "Commander", "Details", "Name"], await Kinds(db, deck.Id));
            var saved = await Before(db, deck.Id);
            Assert.Equal("First", saved.GetProperty("Name").GetString());
            Assert.Equal("preserve", saved.GetProperty("Notes").GetString());
            Assert.Equal("one", saved.GetProperty("Tags")[0].GetString());
            Assert.Equal("second", saved.GetProperty("SecondaryCommanderOracleId").GetString());
            Assert.Equal(["one"], (await db.Collections.AsNoTracking().SingleAsync()).Tags);
            return true;
        });
    }

    [Fact]
    public async Task Restoring_the_oldest_of_200_reads_its_state_before_trimming_it_for_restore()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Original", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", quantity: 3);
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            await db.DeckHistory.ExecuteDeleteAsync();
            deck.Name = "Changed";
            row.Quantity = 1;
            await db.SaveChangesAsync();
            var oldest = await db.DeckHistory.Select(h => h.Id).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x < 199)
                INSERT INTO DeckHistory(DeckId, CreatedAt, Kind, Count, Before)
                SELECT {deck.Id}, {DateTime.UtcNow}, 'Bulk', x, X'01' FROM n
                """);
            var seen = await db.DeckHistory.MaxAsync(h => h.Id);
            db.ChangeTracker.Clear();
            await new DeckHistoryService(db, new Lookup(), new CardHistoryService(db)).RestoreAsync("owner", deck.Id, oldest, seen, default);

            Assert.Equal("Original", await db.Collections.Select(d => d.Name).SingleAsync());
            var restored = await db.CollectionCards.AsNoTracking().SingleAsync();
            Assert.Equal((row.Id, 3), (restored.Id, restored.Quantity));
            Assert.Equal(Enumerable.Repeat("Bulk", 199).Append("Restore"), await Kinds(db, deck.Id));
            Assert.Equal("Changed", (await Before(db, deck.Id)).GetProperty("Name").GetString());
            return true;
        });
    }

    [Fact]
    public async Task Capture_keeps_entry_200_and_evicts_only_the_oldest_on_201_even_when_adds_join()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Busy", isDeck: true);
            var other = new Collection("owner", "Quiet", isDeck: true);
            db.AddRange(deck, other);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x < 198)
                INSERT INTO DeckHistory(DeckId, CreatedAt, Kind, Count, Before)
                SELECT {deck.Id}, {now}, 'Bulk', x, X'01' FROM n
                """);
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring"));
            string[] full = ["Create", .. Enumerable.Repeat("Bulk", 198), "Add"];
            Assert.Equal(full, await Kinds(db, deck.Id));
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring"));
            Assert.Equal(full, await Kinds(db, deck.Id));
            deck.Name = "Changed";
            await db.SaveChangesAsync();
            Assert.Equal(full.Skip(1).Append("Name"), await Kinds(db, deck.Id));
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("other"));
            Assert.Equal(full.Skip(2).Append("Name").Append("Add"), await Kinds(db, deck.Id));
            Assert.Equal(2, await db.DeckHistory.Where(h => h.Kind == DeckChange.Bulk).MinAsync(h => h.Count));
            Assert.Equal(["Create"], await Kinds(db, other.Id));
            return true;
        });
    }

    [Theory]
    [InlineData("B")]
    [InlineData("A")]
    public async Task Transfers_from_the_same_row_to_two_decks_retain_both_destinations_and_states(string target)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var a = new Collection("owner", "A", isDeck: true);
            var b = new Collection("owner", target, isDeck: true);
            var c = new Collection("owner", "C", isDeck: true);
            var row = new CollectionCard(a.Id, "ring", quantity: 2);
            db.AddRange(a, b, c, row);
            await db.SaveChangesAsync();
            await service.MoveCardAsync(a.Id, row.Id, "owner", new(b.Id, 1));
            await service.MoveCardAsync(a.Id, row.Id, "owner", new(c.Id));
            var moves = await db.DeckHistory.Where(h => h.DeckId == a.Id && h.Kind == DeckChange.Move)
                .OrderBy(h => h.Id).ToArrayAsync();
            Assert.Equal([$"A-{target}", "A-C"], moves.Select(m => $"{m.From}-{m.To}"));
            Assert.All(moves, m => Assert.Equal("ring", m.OracleId));
            Assert.Equal([2, 1], moves.Select(m => Assert.Single(DeckHistory.Read(m.Before).Rows).Quantity));
            return true;
        });
    }

    [Fact]
    public async Task Splitting_copies_from_main_to_two_boards_keeps_both_moves()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Cards", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", quantity: 2);
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "side", Seen: new("main", 2, 0, 0)));
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "maybe", Seen: new("main", 1, 0, 0)));
            var moves = await db.DeckHistory.Where(h => h.Kind == DeckChange.Move).OrderBy(h => h.Id).ToArrayAsync();
            Assert.Equal(["main-side", "main-maybe"], moves.Select(m => $"{m.From}-{m.To}"));
            return true;
        });
    }

    [Theory]
    [InlineData(DeckChange.Swaps, false)]
    [InlineData(DeckChange.Swaps, true)]
    [InlineData(DeckChange.Build, false)]
    [InlineData(DeckChange.Build, true)]
    public async Task Failed_middle_card_keeps_the_batch_unless_another_writer_reuses_its_id(DeckChange kind, bool reuse)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Before", isDeck: true);
            db.AddRange(deck, new CollectionCard(deck.Id, "one"), new CollectionCard(deck.Id, "two"), new CollectionCard(deck.Id, "three"));
            await db.SaveChangesAsync();
            using var batch = new DeckHistory(kind);
            async Task Apply(string outgoing, string incoming)
            {
                if (kind == DeckChange.Swaps)
                    Assert.True(await service.ReplaceCardCopiesAsync(deck.Id, "owner", outgoing, new(incoming)));
                else
                    await service.AddCardToCollectionAsync(deck.Id, "owner", new(incoming));
            }

            await Apply("one", "first");
            var first = await db.DeckHistory.MaxAsync(h => h.Id);
            // Fail after the incoming row and its history id have been saved, before commit.
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE expected AS SELECT max(Id) + 1 AS nextId FROM DeckHistory;
                CREATE TEMP TRIGGER fail_middle BEFORE INSERT ON CollectionCardEvents
                WHEN NEW.OracleId = 'middle' AND (SELECT max(Id) FROM DeckHistory) = (SELECT nextId FROM expected)
                BEGIN SELECT RAISE(ABORT, 'middle card'); END;
                """);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => Apply("two", "middle"));
            Assert.Contains("middle card", failure.GetBaseException().Message, StringComparison.Ordinal);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_middle");
            Assert.Equal(first, await db.DeckHistory.MaxAsync(h => h.Id));
            if (reuse)
            {
                await _api.WithDbAsync(async writer =>
                {
                    using var rename = new DeckHistory(DeckChange.Name, to: "Elsewhere");
                    (await writer.Collections.SingleAsync()).Name = "Elsewhere";
                    await writer.SaveChangesAsync();
                    return true;
                });
                Assert.Equal(first + 1, await db.DeckHistory.MaxAsync(h => h.Id));
            }
            await Apply("three", "last");
            var entries = await db.DeckHistory.OrderBy(h => h.Id).ToArrayAsync();
            var last = entries[^1];
            if (reuse)
            {
                Assert.Equal([DeckChange.Create, kind, DeckChange.Name, kind], entries.Select(e => e.Kind));
                Assert.Equal((first + 1, "Elsewhere"), (entries[2].Id, entries[2].To));
                Assert.Equal("Elsewhere", DeckHistory.Read(last.Before).Name);
                Assert.Contains(DeckHistory.Read(last.Before).Rows, r => r.OracleId == "first");
                Assert.Equal(1, last.Count);
            }
            else
            {
                Assert.Equal([DeckChange.Create, kind], entries.Select(e => e.Kind));
                Assert.Equal(2, last.Count);
                Assert.Equal(["one", "three", "two"], DeckHistory.Read(last.Before).Rows.Select(r => r.OracleId).Order(StringComparer.Ordinal));
            }
            var rows = await db.CollectionCards.Select(c => c.OracleId).ToArrayAsync();
            string[] expected = kind == DeckChange.Swaps ? ["first", "last", "two"] : ["first", "last", "one", "three", "two"];
            Assert.Equal(expected, rows.Order(StringComparer.Ordinal));
            Assert.False(await db.CollectionCardEvents.AnyAsync(e => e.OracleId == "middle"));
            return true;
        });
    }

    internal class TransactionLookup(MtgEngineDbContext db) : StubScryfallService
    {
        public List<string> Calls { get; } = [];
        public List<string> LockedCalls { get; } = [];
        public Func<Task>? DuringLookup { get; init; }

        protected void Record(string id)
        {
            Calls.Add(id);
            if (db.Database.CurrentTransaction is not null)
                LockedCalls.Add(id);
        }

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            Record(scryfallId);
            return Task.FromResult<CardDefinition?>(scryfallId == "missing" ? null :
                new() { OracleId = "ring", Name = "Pinned", Prices = new() { Usd = 4.50m } });
        }

        public override async Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Record(oracleId);
            if (DuringLookup is not null)
                await DuringLookup();
            return new() { OracleId = oracleId, Name = "Default", Prices = new() { Usd = 1.25m } };
        }

        public override Task<CardDefinition?> GetByNameAsync(string name) =>
            Task.FromResult<CardDefinition?>(new() { OracleId = "ring", Name = name });

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) =>
            Task.FromResult(Array.Empty<PrintingDto>());
    }

    [Fact]
    public async Task Another_writer_can_save_during_an_add_lookup_and_undo_preserves_its_copies()
    {
        var path = Path.Combine(Path.GetTempPath(), $"add-lookup-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=2").Options;
        try
        {
            await using var db = new MtgEngineDbContext(options);
            await db.Database.EnsureCreatedAsync();
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.AddRange(deck, new CollectionCard(deck.Id, "ring", "missing"));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () =>
                {
                    entered.SetResult();
                    return release.Task;
                },
            };
            var history = new CardHistoryService(db);
            var undo = new CollectionMutationUndoService(db, TimeProvider.System, history);
            var changes = new UndoableCollectionChanges(new CollectionService(db, lookup, history), undo, null!);
            var add = changes.AddAsync(deck.Id, "owner", new("ring", "missing"), default);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await using var writer = new MtgEngineDbContext(options);
                (await writer.CollectionCards.SingleAsync()).Quantity = 3;
                await writer.SaveChangesAsync();
                Assert.False(add.IsCompleted);
            }
            finally
            {
                release.SetResult();
                await add;
            }
            var offer = await add;
            Assert.Equal(["missing", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.Equal("add", offer.Kind);
            Assert.False(offer.Change.Value.Created);
            Assert.Equal(4, offer.Change.Value.Card.Quantity);
            Assert.Equal("Default", offer.Change.Value.Card.CardDetails!.Name);
            Assert.True(await undo.TryUndoAsync(offer.Change.Token, "owner", default));
            Assert.Equal(3, await db.CollectionCards.Select(c => c.Quantity).SingleAsync());
            Assert.Equal(["Create", "Edit", "Add", "Undo"], await Kinds(db, deck.Id));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (UndoableCollectionChanges Changes, CollectionMutationUndoService Undo) Writers(
        MtgEngineDbContext db, ICardLookup lookup, TimeProvider? clock = null)
    {
        var history = new CardHistoryService(db);
        var undo = new CollectionMutationUndoService(db, clock ?? new ManualClock(), history);
        return (new UndoableCollectionChanges(new CollectionService(db, lookup, history), undo, null!), undo);
    }

    private static async Task<(Guid Token, CollectionCardDto Card)> ChangeAsync(
        UndoableCollectionChanges changes, string action, CollectionCard row, Guid target, UpdateCollectionCardRequest? request = null)
    {
        switch (action)
        {
            case "edit":
                var edit = await changes.UpdateAsync(row.CollectionId, row.Id, "owner", request ?? new(5, 0), default);
                Assert.Equal("edit", edit.Kind);
                return (edit.Change.Token, edit.Change.Value);
            case "bulk":
                var bulk = await changes.DeckBulkAsync(row.CollectionId, "owner", new([row.Id], "move", "side"), default);
                Assert.Equal("move", bulk.Kind);
                return (bulk.Change.Token, Assert.Single(bulk.Change.Value.Rows));
            case "move":
                var move = await changes.MoveAsync(row.CollectionId, row.Id, "owner", new(target), default);
                Assert.Equal("move", move.Kind);
                Assert.Equal([row.CollectionId, target], move.Collections);
                Assert.Null(move.Change.Value.SourceRemainder);
                return (move.Change.Token, move.Change.Value.Target);
            default:
                throw new ArgumentException(nameof(action));
        }
    }

    [Theory]
    [InlineData("edit", "Edit")]
    [InlineData("bulk", "Bulk")]
    [InlineData("move", "Move")]
    public async Task Another_writer_can_save_during_lookup_and_undo_keeps_the_new_counts(string action, string kind)
    {
        var path = Path.Combine(Path.GetTempPath(), $"change-lookup-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False;Default Timeout=2").Options;
        try
        {
            await using var db = new MtgEngineDbContext(options);
            await db.Database.EnsureCreatedAsync();
            var deck = new Collection("owner", "Deck", isDeck: true);
            var other = new Collection("owner", "Other", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", "missing");
            var target = new CollectionCard(action == "bulk" ? deck.Id : other.Id, "ring", "missing",
                quantity: 2, board: action == "bulk" ? "side" : "main");
            db.AddRange(deck, other, row, target);
            await db.SaveChangesAsync();
            // Leave both ends tracked. SQL in the other context must win over those values.
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () =>
                {
                    entered.SetResult();
                    return release.Task;
                },
            };
            var (changes, undo) = Writers(db, lookup);
            var pending = ChangeAsync(changes, action, row, other.Id);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await using var writer = new MtgEngineDbContext(options);
                var rows = await writer.CollectionCards.ToDictionaryAsync(c => c.Id);
                rows[row.Id].Quantity = 3;
                rows[row.Id].QuantityEtched = 1;
                rows[target.Id].Quantity = 7;
                await writer.SaveChangesAsync();
                Assert.False(pending.IsCompleted);
            }
            finally
            {
                release.SetResult();
                await pending;
            }
            var (token, card) = await pending;
            Assert.Equal(["missing", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.Equal("Default", card.CardDetails!.Name);
            Assert.Equal(action == "edit" ? row.Id : target.Id, card.Id);
            Assert.Equal((action == "edit" ? 5 : 10, 1), (card.Quantity, card.QuantityEtched));
            if (action == "edit")
                Assert.Equal(2, await db.CollectionCardEvents.Select(e => e.QuantityDelta).SingleAsync());
            Assert.Equal(kind, (await Kinds(db, deck.Id))[^1]);
            if (action == "move")
                Assert.Equal("Move", (await Kinds(db, other.Id))[^1]);
            db.ChangeTracker.Clear();
            Assert.True(await undo.TryUndoAsync(token, "owner", default));
            var restored = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
            Assert.Equal((3, 1, "main"), (restored[row.Id].Quantity, restored[row.Id].QuantityEtched, restored[row.Id].Board));
            Assert.Equal(7, restored[target.Id].Quantity);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("edit", "gone", "Collection card not found")]
    [InlineData("bulk", "gone", "One or more cards no longer exist.")]
    [InlineData("move", "gone", "Card not found in the source collection")]
    [InlineData("edit", "printing", "This card changed. Reload and try again.")]
    [InlineData("bulk", "printing", "This card changed. Reload and try again.")]
    [InlineData("move", "printing", "This card changed. Reload and try again.")]
    [InlineData("edit", "owner", "Collection not found.")]
    [InlineData("bulk", "owner", "Collection not found.")]
    [InlineData("move", "owner", "Collection not found.")]
    [InlineData("move", "source deleted", "Collection not found.")]
    [InlineData("edit", "deleted", "Collection not found.")]
    [InlineData("bulk", "deleted", "Collection not found.")]
    [InlineData("move", "deleted", "Collection not found.")]
    public async Task A_selection_lost_during_lookup_is_not_written(string action, string race, string message)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var other = new Collection("owner", "Other", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, other, row);
            await db.SaveChangesAsync();
            var deleted = action == "move" && race == "deleted" ? other.Id : deck.Id;
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => race switch
                {
                    "gone" => db.CollectionCards.ExecuteDeleteAsync(),
                    "printing" => db.CollectionCards.ExecuteUpdateAsync(s => s.SetProperty(c => c.ScryfallId, "pin")),
                    "owner" => db.Collections.Where(c => c.Id == deck.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.UserId, "new-owner")),
                    _ => db.Collections.Where(c => c.Id == deleted).ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UtcNow)),
                },
            };
            var (changes, _) = Writers(db, lookup);
            var expected = race == "printing" ? typeof(InvalidResourceStateException) : typeof(ResourceNotFoundException);
            var error = await Assert.ThrowsAsync(expected, () => ChangeAsync(changes, action, row, other.Id));
            Assert.Equal(message, error.Message);
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.False(await db.CollectionUndos.AnyAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            Assert.Equal(["Create"], await Kinds(db, deck.Id));
            Assert.Equal(["Create"], await Kinds(db, other.Id));
            var saved = await db.CollectionCards.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync();
            if (race == "gone")
                Assert.Null(saved);
            else
            {
                Assert.NotNull(saved);
                Assert.Equal((row.Id, 1, "main"), (saved.Id, saved.Quantity, saved.Board));
                Assert.Equal(race == "printing" ? "pin" : null, saved.ScryfallId);
            }
            return true;
        });
    }

    [Theory]
    [InlineData("edit", false)]
    [InlineData("bulk", false)]
    [InlineData("move", false)]
    [InlineData("edit", true)]
    [InlineData("bulk", true)]
    [InlineData("move", true)]
    public async Task A_printing_created_during_lookup_is_folded_or_refused_by_oracle(string action, bool conflict)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var other = new Collection("owner", "Other", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", action == "edit" ? null : "missing", 2);
            db.AddRange(deck, other, row);
            await db.SaveChangesAsync();
            var target = new CollectionCard(action == "move" ? other.Id : deck.Id, conflict ? "other" : "ring",
                "missing", 3, board: action == "bulk" ? "side" : "main");
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = async () =>
                {
                    db.Add(target);
                    await db.SaveChangesAsync();
                },
            };
            var (changes, undo) = Writers(db, lookup);
            var pending = ChangeAsync(changes, action, row, other.Id, new(2, 0, "missing"));
            if (conflict)
            {
                var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() => pending);
                Assert.Equal("That printing is already saved under a different card.", error.Message);
                Assert.False(await db.CollectionUndos.AnyAsync());
                Assert.False(await db.CollectionCardEvents.AnyAsync());
                Assert.Equal(3, await db.DeckHistory.CountAsync());
            }
            else
            {
                var (token, card) = await pending;
                Assert.Equal((target.Id, 5), (card.Id, card.Quantity));
                Assert.Equal(5, await db.CollectionCards.Select(c => c.Quantity).SingleAsync());
                db.ChangeTracker.Clear();
                Assert.True(await undo.TryUndoAsync(token, "owner", default));
            }
            Assert.Equal(["missing", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            var saved = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
            Assert.Equal(2, saved.Count);
            Assert.Equal(row.ScryfallId, saved[row.Id].ScryfallId);
            Assert.Equal(("ring", 2, "main"), (saved[row.Id].OracleId, saved[row.Id].Quantity, saved[row.Id].Board));
            Assert.Equal((target.OracleId, 3, target.Board), (saved[target.Id].OracleId, saved[target.Id].Quantity, saved[target.Id].Board));
            return true;
        });
    }

    private sealed class AddBeforeLock : DbTransactionInterceptor
    {
        public bool Pending { get; set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Pending)
            {
                Pending = false;
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE CollectionCards SET Quantity = Quantity + 1";
                Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
            }
            return result;
        }
    }

    [Fact]
    public async Task Delete_reads_past_a_tracked_copy_when_an_add_lands_between_preflight_and_the_lock()
    {
        var race = new AddBeforeLock();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite("Data Source=:memory:")
            .AddInterceptors(race).Options;
        await using var db = new MtgEngineDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Deck", isDeck: true);
        var row = new CollectionCard(deck.Id, "ring");
        db.AddRange(deck, row);
        await db.SaveChangesAsync();
        var (changes, _) = Writers(db, new TransactionLookup(db));
        race.Pending = true;
        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            changes.RemoveAsync(deck.Id, row.Id, "owner", new("main", 1, 0, 0), default));
        Assert.Equal("This card changed. Reload and try again.", error.Message);
        Assert.Equal(2, await db.CollectionCards.Select(c => c.Quantity).SingleAsync());
        Assert.Equal(["Create"], await Kinds(db, deck.Id));
        Assert.False(await db.CollectionUndos.AnyAsync());
        Assert.False(await db.CollectionCardEvents.AnyAsync());
    }

    [Fact]
    public async Task A_checked_move_rejects_an_add_during_lookup()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var source = new Collection("owner", "Source");
            var target = new Collection("owner", "Target");
            var row = new CollectionCard(source.Id, "ring");
            db.AddRange(source, target, row);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => db.CollectionCards.ExecuteUpdateAsync(s => s.SetProperty(c => c.QuantityFoil, 1)),
            };
            var (changes, _) = Writers(db, lookup);
            var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.MoveAsync(source.Id, row.Id, "owner", new(target.Id, Seen: new("main", 1, 0, 0)), default));
            Assert.Equal("This card changed. Reload and try again.", error.Message);
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            var saved = await db.CollectionCards.AsNoTracking().SingleAsync();
            Assert.Equal((source.Id, row.Id, 1, 1), (saved.CollectionId, saved.Id, saved.Quantity, saved.QuantityFoil));
            Assert.False(await db.CollectionUndos.AnyAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task A_bulk_move_losing_one_row_to_a_fold_leaves_the_survivor_and_the_other_selection_alone()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            var survivor = new CollectionCard(deck.Id, "ring", "pin", 3);
            var other = new CollectionCard(deck.Id, "ring", "other");
            db.AddRange(deck, row, survivor, other);
            await db.SaveChangesAsync();
            var writer = new CollectionService(db, new TransactionLookup(db), new CardHistoryService(db));
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => writer.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, "pin")),
            };
            var (changes, _) = Writers(db, lookup);
            var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
                changes.DeckBulkAsync(deck.Id, "owner", new([other.Id, row.Id], "move", "side"), default));
            Assert.Equal("One or more cards no longer exist.", error.Message);
            Assert.Equal(["other", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            var rows = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
            Assert.DoesNotContain(row.Id, rows.Keys);
            Assert.Equal((4, "main"), (rows[survivor.Id].Quantity, rows[survivor.Id].Board));
            Assert.Equal("main", rows[other.Id].Board);
            Assert.Equal(["Create", "Edit"], await Kinds(db, deck.Id));
            Assert.False(await db.CollectionUndos.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task A_split_resolves_both_printings_before_the_write_and_returns_the_right_details_for_each_row()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", "missing", 3);
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db);
            var (changes, _) = Writers(db, lookup);
            var edit = (await changes.UpdateAsync(deck.Id, row.Id, "owner",
                new(1, 0, "pin", Board: "side", Seen: new("main", 3, 0, 0)), default)).Change.Value;
            Assert.Equal(["pin", "missing", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.Equal(("side", 1, "Pinned"), (edit.Board, edit.Quantity, edit.CardDetails!.Name));
            Assert.Equal(("main", 2, "Default"), (edit.Remainder!.Board, edit.Remainder.Quantity, edit.Remainder.CardDetails!.Name));
            return true;
        });
    }

    [Fact]
    public async Task Bulk_move_resolves_each_printing_and_shared_oracle_fallback_once_and_skips_stationary_rows()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.Add(deck);
            string[] languages = ["en", "fr", "de", "ja"];
            string?[] printings = ["missing", "pin", null];
            var rows = languages.SelectMany(language => printings.Select(printing =>
                new CollectionCard(deck.Id, "ring", printing) { Language = language })).ToArray();
            var stationary = new CollectionCard(deck.Id, "other", board: "side");
            db.AddRange(rows);
            db.Add(stationary);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db);
            var (changes, _) = Writers(db, lookup);
            Guid[] ids = [.. rows.Select(c => c.Id), stationary.Id, rows[0].Id];
            var result = (await changes.DeckBulkAsync(deck.Id, "owner", new(ids, "move", "side"), default)).Change.Value;
            Assert.Equal(["missing", "pin", "ring"], lookup.Calls.Order(StringComparer.Ordinal));
            Assert.Empty(lookup.LockedCalls);
            Assert.Equal(12, result.Rows.Length);
            Assert.All(result.Rows, c =>
            {
                Assert.Equal("side", c.Board);
                Assert.Equal(c.ScryfallId == "pin" ? "Pinned" : "Default", c.CardDetails!.Name);
            });
            lookup.Calls.Clear();
            var remove = await changes.DeckBulkAsync(deck.Id, "owner", new(ids, "remove"), default);
            Assert.Equal(13, remove.Change.Value.RemovedIds.Length);
            Assert.Empty(lookup.Calls);
            return true;
        });
    }

    [Fact]
    public async Task Ownership_copy_counts_and_fold_conflicts_are_checked_before_lookup()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var other = new Collection("owner", "Other");
            var stranger = new Collection("stranger", "Private");
            var row = new CollectionCard(deck.Id, "ring");
            var pinned = new CollectionCard(deck.Id, "ring", "pin");
            db.AddRange(deck, row, other, stranger, pinned, new CollectionCard(other.Id, "different", "pin"),
                new CollectionCard(deck.Id, "different", "pin", board: "side"));
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db);
            var (changes, _) = Writers(db, lookup);
            var empty = await Assert.ThrowsAsync<InvalidRequestException>(() =>
                changes.DeckBulkAsync(other.Id, "owner", new([], "move", "side"), default));
            Assert.Equal("Choose a valid set of cards.", empty.Message);
            var denied = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
                changes.MoveAsync(deck.Id, row.Id, "owner", new(stranger.Id), default));
            Assert.Equal("Collection not found.", denied.Message);
            var stale = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.UpdateAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "side", Seen: new("main", 2, 0, 0)), default));
            Assert.Equal("This card changed. Reload and try again.", stale.Message);
            var excess = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.MoveAsync(deck.Id, row.Id, "owner", new(other.Id, 2), default));
            Assert.Equal("Cannot move more copies than the collection holds.", excess.Message);
            var conflict = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.MoveAsync(deck.Id, pinned.Id, "owner", new(other.Id), default));
            Assert.Equal("That printing is already saved under a different card.", conflict.Message);
            var bulk = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.DeckBulkAsync(deck.Id, "owner", new([row.Id, pinned.Id], "move", "side"), default));
            Assert.Equal("That printing is already saved under a different card.", bulk.Message);
            Assert.Empty(lookup.Calls);
            Assert.False(await db.CollectionUndos.AnyAsync());

            // A split that cannot be written looks up only the new printing, never the remainder.
            var pair = new CollectionCard(deck.Id, "ring", quantity: 2, board: "maybe");
            db.Add(pair);
            await db.SaveChangesAsync();
            UpdateCollectionCardRequest split = new(1, 0, "pin", Board: "side", Seen: new("maybe", 2, 0, 0));
            var taken = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.UpdateAsync(deck.Id, pair.Id, "owner", split, default));
            Assert.Equal("That printing is already saved under a different card.", taken.Message);
            var unknown = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
                changes.UpdateAsync(deck.Id, pair.Id, "owner", split with { StorageLocationId = Guid.NewGuid() }, default));
            Assert.Equal("Location not found", unknown.Message);
            Assert.Equal(["pin", "pin"], lookup.Calls);
            lookup.Calls.Clear();

            var moved = await changes.MoveAsync(deck.Id, row.Id, "owner", new(other.Id, 1), default);
            Assert.Equal(1, moved.Change.Value.Target.Quantity);
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            return true;
        });
    }

    [Fact]
    public async Task A_location_deleted_between_preparing_and_writing_an_edit_is_refused()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            var box = new StorageLocation { UserId = "owner", Name = "Box" };
            db.AddRange(deck, row, box);
            await db.SaveChangesAsync();
            var service = new CollectionService(db, new TransactionLookup(db), new CardHistoryService(db));
            var apply = await service.PrepareUpdateAsync(deck.Id, row.Id, "owner", new(2, 0, StorageLocationId: box.Id), default);
            await db.StorageLocations.ExecuteDeleteAsync();
            var error = await Assert.ThrowsAsync<ResourceNotFoundException>(apply);
            Assert.Equal("Location not found", error.Message);
            Assert.Equal(1, await db.CollectionCards.AsNoTracking().Select(c => c.Quantity).SingleAsync());
            return true;
        });
    }

    [Fact]
    public async Task A_row_leaving_the_target_board_during_a_bulk_lookup_is_a_conflict()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var mover = new CollectionCard(deck.Id, "ring");
            var parked = new CollectionCard(deck.Id, "other", board: "side");
            db.AddRange(deck, mover, parked);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => db.CollectionCards.Where(c => c.Id == parked.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.Board, "main")),
            };
            var (changes, _) = Writers(db, lookup);
            var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
                changes.DeckBulkAsync(deck.Id, "owner", new([mover.Id, parked.Id], "move", "side"), default));
            Assert.Equal("This card changed. Reload and try again.", error.Message);
            Assert.Equal(["main", "main"], await db.CollectionCards.AsNoTracking().Select(c => c.Board).ToArrayAsync());
            Assert.False(await db.CollectionUndos.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task A_binder_finish_that_becomes_an_increase_during_lookup_is_checked_again()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var binder = new Collection("owner", "Binder");
            var row = new CollectionCard(binder.Id, "ring", "pin", 1, 1);
            db.AddRange(binder, row);
            await db.SaveChangesAsync();
            var lookup = new NonfoilLookup(db)
            {
                DuringLookup = () => db.CollectionCards.ExecuteUpdateAsync(s => s.SetProperty(c => c.QuantityFoil, 0)),
            };
            var (changes, _) = Writers(db, lookup);
            var error = await Assert.ThrowsAsync<InvalidRequestException>(() =>
                changes.UpdateAsync(binder.Id, row.Id, "owner", new(2, 1), default));
            Assert.Equal("This printing doesn't come in foil.", error.Message);
            var saved = await db.CollectionCards.AsNoTracking().SingleAsync();
            Assert.Equal((1, 0), (saved.Quantity, saved.QuantityFoil));
            Assert.False(await db.CollectionUndos.AnyAsync());
            return true;
        });
    }

    private sealed class NonfoilLookup(MtgEngineDbContext db) : TransactionLookup(db)
    {
        public override async Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            Record(scryfallId);
            await DuringLookup!();
            return new() { OracleId = "ring", Name = "Pinned", Finishes = ["nonfoil"] };
        }
    }

    [Fact]
    public async Task A_failed_undo_insert_rolls_back_the_move_and_both_histories()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            var other = new Collection("owner", "Other", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, other, row);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TRIGGER fail_undo BEFORE INSERT ON CollectionUndos
                BEGIN SELECT RAISE(ABORT, 'undo insert'); END;
                """);
            var lookup = new TransactionLookup(db);
            var (changes, _) = Writers(db, lookup);
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
                changes.MoveAsync(deck.Id, row.Id, "owner", new(other.Id), default));
            Assert.Contains("undo insert", failure.GetBaseException().Message, StringComparison.Ordinal);
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            db.ChangeTracker.Clear();
            Assert.Equal(row.Id, await db.CollectionCards.Select(c => c.Id).SingleAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            Assert.False(await db.CollectionUndos.AnyAsync());
            Assert.Equal(["Create"], await Kinds(db, deck.Id));
            Assert.Equal(["Create"], await Kinds(db, other.Id));
            return true;
        });
    }

    [Fact]
    public async Task Binder_add_checks_ownership_before_lookup_and_undo_uses_the_stored_oracle_id()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var binder = new Collection("owner", "Binder");
            db.Add(binder);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db);
            var history = new CardHistoryService(db);
            var undo = new CollectionMutationUndoService(db, TimeProvider.System, history);
            var changes = new UndoableCollectionChanges(new CollectionService(db, lookup, history), undo, null!);
            var oracle = Guid.NewGuid();
            var request = new AddCardToCollectionRequest(oracle.ToString("B"));
            var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() => changes.AddAsync(binder.Id, "other", request, default));
            Assert.Equal("Collection not found.", error.Message);
            Assert.Empty(lookup.Calls);

            var offer = await changes.AddAsync(binder.Id, "owner", request, default);
            Assert.Equal([oracle.ToString("D")], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.True(offer.Change.Value.Created);
            Assert.Equal(oracle.ToString("D"), await db.CollectionCards.Select(c => c.OracleId).SingleAsync());
            Assert.True(await undo.TryUndoAsync(offer.Change.Token, "owner", default));
            Assert.False(await db.CollectionCards.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task Swap_resolves_the_printing_and_fallback_before_either_write()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.AddRange(deck, new CollectionCard(deck.Id, "out"));
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => db.CollectionCards.ExecuteUpdateAsync(s => s.SetProperty(c => c.Quantity, 3)),
            };
            var service = new CollectionService(db, lookup, new CardHistoryService(db));
            Assert.True(await service.ReplaceCardCopiesAsync(deck.Id, "owner", "out", new("ring", "missing")));
            Assert.Equal(["missing", "ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            var rows = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.OracleId);
            Assert.Equal(2, rows["out"].Quantity);
            Assert.Equal("missing", rows["ring"].ScryfallId);
            Assert.Null(rows["ring"].PriceUsdAtAdd);
            Assert.Equal(["Create", "Swaps"], await Kinds(db, deck.Id));
            var before = Assert.Single((await Before(db, deck.Id)).GetProperty("Rows").EnumerateArray());
            Assert.Equal("out", before.GetProperty("OracleId").GetString());
            Assert.Equal(3, before.GetProperty("Quantity").GetInt32());
            return true;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Swap_rechecks_the_outgoing_row_and_commander_after_lookup(bool promoted)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.AddRange(deck, new CollectionCard(deck.Id, "out"));
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => promoted
                    ? db.Collections.ExecuteUpdateAsync(s => s.SetProperty(c => c.SecondaryCommanderOracleId, "out"))
                    : db.CollectionCards.ExecuteUpdateAsync(s => s.SetProperty(c => c.Board, "side")),
            };
            var service = new CollectionService(db, lookup, new CardHistoryService(db));
            Task<bool> Swap() => service.ReplaceCardCopiesAsync(deck.Id, "owner", "out", new("ring"));
            if (promoted)
                Assert.Equal("A swap cannot remove a commander.", (await Assert.ThrowsAsync<InvalidRequestException>(Swap)).Message);
            else
                Assert.False(await Swap());
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            var row = await db.CollectionCards.AsNoTracking().SingleAsync();
            Assert.Equal(("out", promoted ? "main" : "side"), (row.OracleId, row.Board));
            Assert.Equal(["Create"], await Kinds(db, deck.Id));
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task A_single_add_to_a_deck_deleted_during_the_lookup_is_not_found_and_writes_nothing()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.Add(deck);
            await db.SaveChangesAsync();
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => db.Collections.ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletedAt, DateTime.UtcNow)),
            };
            var history = new CardHistoryService(db);
            var undo = new CollectionMutationUndoService(db, TimeProvider.System, history);
            var changes = new UndoableCollectionChanges(new CollectionService(db, lookup, history), undo, null!);
            var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() => changes.AddAsync(deck.Id, "owner", new("ring"), default));
            Assert.Equal("Collection not found.", error.Message);
            Assert.False(await db.CollectionCards.IgnoreQueryFilters().AnyAsync());
            Assert.False(await db.CollectionUndos.AnyAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            return true;
        });
    }

    [Fact]
    public async Task Import_reports_a_deleted_deck_as_not_found_without_adding_a_hidden_row()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var lookup = new TransactionLookup(db)
            {
                DuringLookup = () => db.Collections.ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletedAt, DateTime.UtcNow)),
            };
            var service = new CollectionService(db, lookup, new CardHistoryService(db));
            using var budget = new DeckImportLookupBudget(Options.Create(new DeckImportOptions()));
            var importer = new DeckImportService(lookup, service, null!, budget, NullLogger<DeckImportService>.Instance);
            var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
                importer.ImportAsync("owner", new("Imported", "1 Sol Ring"), default));
            Assert.Equal("Collection not found", error.Message);
            Assert.Equal(["ring"], lookup.Calls);
            Assert.Empty(lookup.LockedCalls);
            Assert.NotNull(await db.Collections.IgnoreQueryFilters().Select(c => c.DeletedAt).SingleAsync());
            Assert.False(await db.CollectionCards.IgnoreQueryFilters().AnyAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            Assert.Equal(DeckChange.Import, await db.DeckHistory.Select(h => h.Kind).SingleAsync());
            return true;
        });
    }

    [Theory]
    [InlineData(DeckChange.Import, "pin")]
    [InlineData(DeckChange.Build, null)]
    [InlineData(DeckChange.Build, "missing")]
    public async Task Deck_add_resolves_prices_and_display_before_the_write_transaction(DeckChange kind, string? printing)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var lookup = new TransactionLookup(db);
            var service = new CollectionService(db, lookup, new CardHistoryService(db));
            var deck = new Collection("owner", "Deck", isDeck: true);
            db.Add(deck);
            await db.SaveChangesAsync();
            using var batch = new DeckHistory(kind);
            foreach (var created in new[] { true, false })
            {
                lookup.Calls.Clear();
                var result = await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring", printing));
                Assert.Equal(created, result.Created);
                Assert.Equal(printing == "pin" ? "Pinned" : "Default", result.Card.CardDetails!.Name);
                string[] expected = printing == "missing" ? ["missing", "ring"] : [printing ?? "ring"];
                Assert.Equal(expected, lookup.Calls);
                Assert.Empty(lookup.LockedCalls);
            }
            decimal? price = printing switch { "pin" => 4.50m, null => 1.25m, _ => null };
            Assert.Equal(price, await db.CollectionCards.Select(c => c.PriceUsdAtAdd).SingleAsync());
            Assert.Equal(["Create", kind.ToString()], await Kinds(db, deck.Id));
            return true;
        });
    }

    [Fact]
    public async Task A_quick_move_back_keeps_both_directions_and_their_before_states()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Cards", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "side", Seen: new("main", 1, 0, 0)));
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "main", Seen: new("side", 1, 0, 0)));
            var moves = await db.DeckHistory.Where(h => h.Kind == DeckChange.Move).OrderBy(h => h.Id).ToArrayAsync();
            Assert.Equal(["main-side", "side-main"], moves.Select(m => $"{m.From}-{m.To}"));
            Assert.Equal(["main", "side"], moves.Select(m => Assert.Single(DeckHistory.Read(m.Before).Rows).Board));
            return true;
        });
    }

    [Fact]
    public async Task Single_moves_keep_the_first_board_and_removal_is_a_separate_entry()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Cards", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "side", Seen: new("main", 1, 0, 0)));
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(1, 0, Board: "maybe", Seen: new("side", 1, 0, 0)));
            Assert.Equal("main", (await Before(db, deck.Id)).GetProperty("Rows")[0].GetProperty("Board").GetString());
            Assert.Equal("main-maybe", await db.Database.SqlQueryRaw<string>("SELECT \"From\" || '-' || \"To\" AS Value FROM DeckHistory WHERE Kind = 'Move'").SingleAsync());
            Assert.True(await service.RemoveCardFromCollectionAsync(deck.Id, row.Id, "owner"));
            Assert.Equal(["Create", "Move", "Remove"], await Kinds(db, deck.Id));
            Assert.Equal("maybe", (await Before(db, deck.Id)).GetProperty("Rows")[0].GetProperty("Board").GetString());
            return true;
        });
    }

    [Fact]
    public async Task Sql_increments_assignments_category_deletion_and_bulk_fold_each_preserve_their_input()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Deck", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", quantity: 3);
            var target = new CollectionCard(deck.Id, "ring", quantity: 1, board: "side");
            db.AddRange(deck, row, target);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring", Quantity: 2));
            static JsonElement Main(JsonElement state) =>
                state.GetProperty("Rows").EnumerateArray().Single(r => r.GetProperty("Board").GetString() == "main");
            Assert.Equal(3, Main(await Before(db, deck.Id)).GetProperty("Quantity").GetInt32());
            var categories = new DeckCategoryService(db);
            var category = await categories.SaveAsync("owner", deck.Id, null, new("Ramp"), default);
            await categories.AssignAsync("owner", deck.Id, new([row.Id], [category.Id]), default);
            Assert.False(Main(await Before(db, deck.Id)).TryGetProperty("CategoryIds", out _));
            await categories.DeleteAsync("owner", deck.Id, category.Id, default);
            Assert.Equal(category.Id, Main(await Before(db, deck.Id)).GetProperty("CategoryIds")[0].GetGuid());
            await service.EditDeckCardsAsync(deck.Id, "owner", new([row.Id], "move", "side"), default);
            Assert.Equal(5, Main(await Before(db, deck.Id)).GetProperty("Quantity").GetInt32());
            Assert.Equal(6, (await db.CollectionCards.AsNoTracking().SingleAsync()).Quantity);
            Assert.Equal(["Create", "Add", "Categories", "Categories", "Categories", "Bulk"], await Kinds(db, deck.Id));
            return true;
        });
    }

    [Fact]
    public async Task Move_and_undo_record_both_ends_and_copy_starts_a_separate_history()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var history = new CardHistoryService(db);
            var service = new CollectionService(db, new Lookup(), history);
            var a = new Collection("owner", "A", isDeck: true);
            var b = new Collection("owner", "B", isDeck: true);
            var row = new CollectionCard(a.Id, "ring");
            db.AddRange(a, b, row);
            await db.SaveChangesAsync();
            var undo = new CollectionMutationUndoService(db, new ManualClock(), history);
            var changes = new UndoableCollectionChanges(service, undo, null!);
            var move = await changes.MoveAsync(a.Id, row.Id, "owner", new(b.Id), default);
            db.ChangeTracker.Clear();
            Assert.True(await undo.TryUndoAsync(move.Change.Token, "owner", default));
            var copy = await new DeckLibraryService(db, history).DuplicateAsync("owner", a.Id, default);
            Assert.Equal(["Create", "Move", "Undo"], await Kinds(db, a.Id));
            Assert.Equal(["Create", "Move", "Undo"], await Kinds(db, b.Id));
            Assert.Equal(["Copy"], await Kinds(db, copy.Id));
            Assert.Empty((await Before(db, a.Id)).GetProperty("Rows").EnumerateArray());
            Assert.Single((await Before(db, b.Id)).GetProperty("Rows").EnumerateArray());
            return true;
        });
    }

    [Theory]
    [InlineData(100)]
    [InlineData(250)]
    public async Task Snapshot_size_and_round_trip_for_distinct_pinned_rows(int size)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Large", isDeck: true);
            for (var i = 0; i < size; i++)
                deck.Cards.Add(new(deck.Id, Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), notes: $"Row {i}"));
            db.Add(deck);
            await db.SaveChangesAsync();
            deck.Name = "Later";
            await db.SaveChangesAsync();
            var bytes = await db.Database.SqlQuery<int>($"SELECT length(Before) AS Value FROM DeckHistory WHERE DeckId = {deck.Id} AND Kind = 'Name'").SingleAsync();
            var state = await Before(db, deck.Id);
            output.WriteLine($"{size} rows: {bytes} bytes stored, {state.GetRawText().Length} ASCII bytes before compression");
            Assert.InRange(bytes, 1, size * 128);
            Assert.Equal(deck.Cards.Select(c => c.Id).Order(), state.GetProperty("Rows").EnumerateArray().Select(c => c.GetProperty("Id").GetGuid()).Order());
            return true;
        });
    }

    [Fact]
    public async Task Owner_pages_newest_first_without_snapshots_and_restore_is_itself_reversible()
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        for (var i = 1; i <= 31; i++)
            (await http.PutAsJsonAsync(path, new { name = $"Version {i}" })).EnsureSuccessStatusCode();
        var url = path + "/history";
        var page = await Body(await http.GetAsync(url));
        Assert.Equal(30, page.GetArrayLength());
        Assert.Equal(32, (await Body(await http.GetAsync(url + "?pageSize=100"))).GetArrayLength());
        Assert.Empty((await Body(await http.GetAsync(url + "?page=10000"))).EnumerateArray());
        Assert.Equal("Name", page[0].GetProperty("kind").GetString());
        Assert.Equal(["cardName", "count", "createdAt", "from", "id", "kind", "to"],
            page[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var tail = await Body(await http.GetAsync(url + "?page=2"));
        Assert.Equal(2, tail.GetArrayLength());
        Assert.Equal("Create", tail[1].GetProperty("kind").GetString());
        Assert.Equal("Version 30", page[0].GetProperty("from").GetString());
        Assert.Equal("Version 31", page[0].GetProperty("to").GetString());
        var seen = page[0].GetProperty("id").GetInt64();
        var id = tail[0].GetProperty("id").GetInt64();
        Assert.True(seen > id);
        (await http.PostAsJsonAsync($"{url}/{id}/restore", new { seen })).EnsureSuccessStatusCode();
        Assert.Equal("Original", (await Body(await http.GetAsync(path))).GetProperty("name").GetString());
        var latest = (await Body(await http.GetAsync(url + "?pageSize=1")))[0];
        Assert.Equal("Restore", latest.GetProperty("kind").GetString());
        var restore = latest.GetProperty("id").GetInt64();
        await Error(await http.PostAsJsonAsync($"{url}/{id}/restore", new { seen }), HttpStatusCode.Conflict, "The deck changed. Reload its history.");
        (await http.PostAsJsonAsync($"{url}/{restore}/restore", new { seen = restore })).EnsureSuccessStatusCode();
        Assert.Equal("Version 31", (await Body(await http.GetAsync(path))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Restore_records_only_the_changed_printings_and_reversing_it_appends_the_inverse_events()
    {
        using var owner = await LoginAsync("owner");
        using var other = await LoginAsync("other");
        var path = await Deck(owner);
        var deckId = Guid.Parse(path.Split('/')[^1]);
        var oracle = Guid.NewGuid().ToString();
        var added = new CollectionCard(deckId, oracle, "first", 1, 2, board: "side") { QuantityEtched = 3 };
        var removed = new CollectionCard(deckId, oracle, "second", 4, 5, board: "maybe") { QuantityEtched = 6 };
        var unchanged = new CollectionCard(deckId, oracle, "first", board: "side") { Language = "ja" };
        await _api.WithDbAsync(async db =>
        {
            var foreign = new Collection("someone-else", "Private", isDeck: true);
            db.AddRange(foreign, new CollectionCard(foreign.Id, oracle, "private"));
            db.AddRange(added, unchanged);
            await db.SaveChangesAsync();
            db.Remove(added);
            db.Add(removed);
            unchanged.Notes = "only metadata";
            (await db.Collections.SingleAsync(d => d.Id == deckId)).Name = "Later";
            return await db.SaveChangesAsync();
        });

        var url = path + "/history";
        var seen = (await Body(await owner.GetAsync(url)))[0].GetProperty("id").GetInt64();
        var post = $"{url}/{seen}/restore";
        await Error(await other.PostAsJsonAsync(post, new { seen }), HttpStatusCode.NotFound, "Deck not found");
        Assert.False(await _api.WithDbAsync(db => db.CollectionCardEvents.AnyAsync()));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync(post, new { seen })).StatusCode);
        var trail = $"/api/cards/{oracle}/history";
        Assert.Empty((await Body(await other.GetAsync(trail))).EnumerateArray());
        var events = (await Body(await owner.GetAsync(trail))).EnumerateArray().ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, e =>
        {
            Assert.Equal(deckId, e.GetProperty("collectionId").GetGuid());
            Assert.True(e.GetProperty("isDeck").GetBoolean());
            Assert.Equal("Original", e.GetProperty("collectionName").GetString());
        });
        AssertCopies(Assert.Single(events, e => e.GetProperty("scryfallId").GetString() == "first"), "Added", "side", (1, 2, 3), (1, 2, 3));
        AssertCopies(Assert.Single(events, e => e.GetProperty("scryfallId").GetString() == "second"), "Removed", "maybe", (-4, -5, -6), (0, 0, 0));

        var latest = (await Body(await owner.GetAsync(url)))[0];
        Assert.Equal("Restore", latest.GetProperty("kind").GetString());
        seen = latest.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync($"{url}/{seen}/restore", new { seen })).StatusCode);
        var all = (await Body(await owner.GetAsync(trail))).EnumerateArray().ToArray();
        Assert.Equal(4, all.Length);
        var inverse = all.Where(e => e.GetProperty("collectionName").GetString() == "Later").ToArray();
        AssertCopies(Assert.Single(inverse, e => e.GetProperty("scryfallId").GetString() == "first"), "Removed", "side", (-1, -2, -3), (0, 0, 0));
        AssertCopies(Assert.Single(inverse, e => e.GetProperty("scryfallId").GetString() == "second"), "Added", "maybe", (4, 5, 6), (4, 5, 6));
    }

    private static void AssertCopies(JsonElement entry, string kind, string board, (int, int, int) delta, (int, int, int) after)
    {
        int Count(string name) => entry.GetProperty(name).GetInt32();
        Assert.Equal(kind, entry.GetProperty("eventType").GetString());
        Assert.Equal(board, entry.GetProperty("board").GetString());
        Assert.Equal(delta, (Count("quantityDelta"), Count("quantityFoilDelta"), Count("quantityEtchedDelta")));
        Assert.Equal(after, (Count("quantityAfter"), Count("quantityFoilAfter"), Count("quantityEtchedAfter")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_rejects_rows_or_categories_from_another_deck_before_writing_events(bool category)
    {
        using var owner = await LoginAsync("owner");
        var path = await Deck(owner);
        var id = Guid.Parse(path.Split('/')[^1]);
        var seen = await _api.WithDbAsync(async db =>
        {
            // Misfile a real snapshot after the foreign row has gone. No primary key clash
            // can mask a restore that writes back into the wrong deck.
            var foreign = new Collection("other", "Private", isDeck: true);
            object item = category
                ? new DeckCategory { DeckId = foreign.Id, Name = "Ramp", NameKey = "RAMP" }
                : new CollectionCard(foreign.Id, "private");
            db.AddRange(foreign, item);
            await db.SaveChangesAsync();
            db.Remove(item);
            await db.SaveChangesAsync();
            var latest = await db.DeckHistory.Where(h => h.DeckId == foreign.Id).MaxAsync(h => h.Id);
            await db.DeckHistory.Where(h => h.Id == latest).ExecuteUpdateAsync(s => s.SetProperty(h => h.DeckId, id));
            return latest;
        });
        await Error(
            await owner.PostAsJsonAsync($"{path}/history/{seen}/restore", new { seen }),
            HttpStatusCode.Conflict,
            "The deck could not be restored.");
        await _api.WithDbAsync(async db =>
        {
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            Assert.False(await db.CollectionCards.AnyAsync());
            Assert.False(await db.DeckCategories.AnyAsync());
            Assert.False(await db.DeckHistory.AnyAsync(h => h.Kind == DeckChange.Restore));
            return true;
        });
    }

    [Theory]
    [InlineData(1, 3, 4, 1, 0, 0)]
    [InlineData(2, 5, 4, 0, -2, 0)]
    [InlineData(2, 3, 1, 0, 0, 3)]
    [InlineData(4, 2, 3, -2, 1, 1)]
    public async Task Restore_reports_each_finish_delta_even_when_the_total_is_unchanged(int regular, int foil, int etched, int dr, int df, int de)
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        var row = new CollectionCard(Guid.Parse(path.Split('/')[^1]), Guid.NewGuid().ToString(), null, 2, 3) { QuantityEtched = 4 };
        await _api.WithDbAsync(async db =>
        {
            db.Add(row);
            await db.SaveChangesAsync();
            (row.Quantity, row.QuantityFoil, row.QuantityEtched) = (regular, foil, etched);
            return await db.SaveChangesAsync();
        });
        await RestoreLatestAsync(http, path);
        var trail = await Body(await http.GetAsync($"/api/cards/{row.OracleId}/history"));
        AssertCopies(Assert.Single(trail.EnumerateArray()), "QuantityChanged", "main", (dr, df, de), (2, 3, 4));
    }

    private static async Task RestoreLatestAsync(HttpClient http, string path)
    {
        var url = path + "/history";
        var seen = (await Body(await http.GetAsync(url)))[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"{url}/{seen}/restore", new { seen })).StatusCode);
    }

    [Fact]
    public async Task Restore_records_both_boards_for_a_move_and_nothing_for_a_second_restore_of_the_same_state()
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        var row = new CollectionCard(Guid.Parse(path.Split('/')[^1]), Guid.NewGuid().ToString(), "pin", 0, 1) { QuantityEtched = 2 };
        await _api.WithDbAsync(async db =>
        {
            db.Add(row);
            await db.SaveChangesAsync();
            row.Board = "side";
            return await db.SaveChangesAsync();
        });
        var url = path + "/history";
        var move = (await Body(await http.GetAsync(url)))[0].GetProperty("id").GetInt64();
        var post = $"{url}/{move}/restore";
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync(post, new { seen = move })).StatusCode);
        var trail = $"/api/cards/{row.OracleId}/history";
        var events = (await Body(await http.GetAsync(trail))).EnumerateArray().ToArray();
        Assert.Equal(2, events.Length);
        AssertCopies(Assert.Single(events, e => e.GetProperty("board").GetString() == "side"), "Removed", "side", (0, -1, -2), (0, 0, 0));
        AssertCopies(Assert.Single(events, e => e.GetProperty("board").GetString() == "main"), "Added", "main", (0, 1, 2), (0, 1, 2));
        var seen = (await Body(await http.GetAsync(url)))[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync(post, new { seen })).StatusCode);
        Assert.Equal(2, await _api.WithDbAsync(db => db.CollectionCardEvents.CountAsync()));
    }

    [Fact]
    public async Task Missing_foreign_hidden_and_wrong_deck_entries_are_indistinguishable()
    {
        using var owner = await LoginAsync("owner");
        using var other = await LoginAsync("someone");
        var deck = await Deck(owner);
        var second = await Deck(owner, "Second");
        var url = deck + "/history";
        var id = (await Body(await owner.GetAsync(url)))[0].GetProperty("id").GetInt64();
        foreach (var response in new[]
        {
            await other.GetAsync(url),
            await other.PostAsJsonAsync($"{url}/{id}/restore", new { seen = id }),
            await owner.PostAsJsonAsync($"{second}/history/{id}/restore", new { seen = id }),
            await owner.PostAsJsonAsync($"{url}/9999/restore", new { seen = id }),
        })
            await Error(response, HttpStatusCode.NotFound, "Deck not found");
        await Error(await owner.PostAsJsonAsync($"{url}/{id}/restore", new { seen = id + 1000 }),
            HttpStatusCode.Conflict, "The deck changed. Reload its history.");
        (await owner.DeleteAsync(deck)).EnsureSuccessStatusCode();
        await Error(await owner.GetAsync(url), HttpStatusCode.NotFound, "Deck not found");
        await Error(await owner.PostAsJsonAsync($"{url}/{id}/restore", new { seen = id }), HttpStatusCode.NotFound, "Deck not found");
        await _api.WithDbAsync(async db =>
        {
            var hidden = Guid.Parse(deck.Split('/')[^1]);
            Assert.Equal(["Create", "Delete"], await Kinds(db, hidden));
            var later = new FakeTimeProvider(DateTimeOffset.UtcNow.AddYears(1));
            Assert.Equal(1, await new DeletedCollectionPurge(db, later,
                Microsoft.Extensions.Options.Options.Create(new DeletedCollectionOptions())).PurgeAsync(default));
            Assert.Empty(await Kinds(db, hidden));
            return true;
        });
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("page=10001")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("pageSize=banana")]
    public async Task Paging_rejects_invalid_bounds_with_fixed_text(string query)
    {
        using var http = await LoginAsync("owner");
        await Error(await http.GetAsync($"{await Deck(http)}/history?{query}"), HttpStatusCode.BadRequest, "Choose page 1 to 10000 and size 1 to 100.");
    }

    [Fact]
    public async Task Restore_requires_a_positive_revision_and_rejects_a_binder()
    {
        using var http = await LoginAsync("owner");
        var url = await Deck(http) + "/history";
        var id = (await Body(await http.GetAsync(url)))[0].GetProperty("id").GetInt64();
        using var invalid = await http.PostAsJsonAsync($"{url}/{id}/restore", new { seen = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Contains("Choose the latest revision.", errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray()).Select(v => v.GetString()));
        var binder = await _api.WithDbAsync(async db =>
        {
            var collection = new Collection((await db.Collections.SingleAsync()).UserId, "Binder");
            db.Add(collection);
            await db.SaveChangesAsync();
            return collection.Id;
        });
        await Error(await http.GetAsync($"/api/decks/{binder}/history"), HttpStatusCode.NotFound, "Deck not found");
        await Error(await http.PostAsJsonAsync($"/api/decks/{binder}/history/{id}/restore", new { seen = id }),
            HttpStatusCode.NotFound, "Deck not found");
    }

    [Fact]
    public async Task OpenApi_describes_history_and_restore_without_the_snapshot()
    {
        using var host = _api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = spec.GetProperty("paths").EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        const string url = "/api/decks/{deckId}/history";
        var get = paths[url].GetProperty("get").GetProperty("responses");
        var post = paths[url + "/{entryId}/restore"].GetProperty("post").GetProperty("responses");
        foreach (var code in new[] { "200", "400", "404" })
            Assert.True(get.TryGetProperty(code, out _));
        foreach (var code in new[] { "204", "400", "404", "409", "413" })
            Assert.True(post.TryGetProperty(code, out _));
        var fields = spec.GetProperty("components").GetProperty("schemas").GetProperty("DeckHistoryDto").GetProperty("properties");
        Assert.True(fields.TryGetProperty("kind", out _));
        Assert.False(fields.TryGetProperty("before", out _));
    }

    [Fact]
    public async Task Restore_recreates_missing_categories_and_offline_printings_and_rolls_back_a_failed_insert()
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        var deckId = Guid.Parse(path.Split('/')[^1]);
        var category = new DeckCategory { DeckId = deckId, Name = "Ramp", NameKey = "RAMP", Position = 1 };
        var draw = new DeckCategory { DeckId = deckId, Name = "Draw", NameKey = "DRAW", Position = 0 };
        var added = new DateTime(2023, 5, 12, 8, 10, 11, DateTimeKind.Utc);
        var card = new CollectionCard(deckId, "unavailable", "old-print", 1, 2, "private", "maybe")
        {
            QuantityEtched = 3,
            CategoryIds = [category.Id, draw.Id],
            AddedAt = added,
            Language = "ja",
            Condition = "LP",
            PurchasePrice = 7.89m,
            PurchaseCurrency = "EUR",
            TagsJson = """["signed"]""",
            PriceUsdAtAdd = 1.23m,
            PriceUsdFoilAtAdd = 2.34m,
            PriceUsdEtchedAtAdd = 3.45m,
        };
        var survivor = new CollectionCard(deckId, "other");
        await _api.WithDbAsync(async db =>
        {
            var deck = await db.Collections.SingleAsync();
            deck.Format = "commander";
            deck.CommanderOracleId = "a";
            deck.SecondaryCommanderOracleId = "b";
            deck.Notes = "Mulligan for lands";
            deck.Description = "Artifacts";
            deck.CoverUri = "https://example.test/cover";
            deck.Tags = ["ramp", "casual"];
            db.AddRange(category, draw, card, survivor);
            await db.SaveChangesAsync();
            db.RemoveRange(category, draw, card);
            deck.Notes = deck.Description = deck.CoverUri = null;
            deck.Tags = [];
            survivor.Quantity = 8;
            deck.Format = "modern";
            deck.CommanderOracleId = deck.SecondaryCommanderOracleId = null;
            await db.SaveChangesAsync();
            return await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_history BEFORE INSERT ON DeckHistory WHEN NEW.Kind = 'Restore'
                BEGIN SELECT RAISE(ABORT, 'fail restore'); END;
                """);
        });
        var url = path + "/history";
        var page = await Body(await http.GetAsync(url));
        var seen = page[0].GetProperty("id").GetInt64();
        var post = $"{url}/{seen}/restore";
        await Error(await http.PostAsJsonAsync(post, new { seen }), HttpStatusCode.Conflict, "The deck could not be restored.");
        await _api.WithDbAsync(async db =>
        {
            Assert.False(await db.CollectionCardEvents.AnyAsync());
            Assert.Equal(8, (await db.CollectionCards.SingleAsync()).Quantity);
            Assert.Empty(await db.DeckCategories.ToArrayAsync());
            Assert.Equal("modern", (await db.Collections.SingleAsync()).Format);
            Assert.Equal(page.GetArrayLength(), (await Kinds(db, deckId)).Length);
            return await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_history");
        });
        (await http.PostAsJsonAsync(post, new { seen })).EnsureSuccessStatusCode();
        await _api.WithDbAsync(async db =>
        {
            var deck = await db.Collections.SingleAsync();
            Assert.Equal(("commander", "a", "b"), (deck.Format, deck.CommanderOracleId, deck.SecondaryCommanderOracleId));
            Assert.Equal("Mulligan for lands", deck.Notes);
            Assert.Equal("Artifacts", deck.Description);
            Assert.Equal("https://example.test/cover", deck.CoverUri);
            Assert.Equal(["ramp", "casual"], deck.Tags);
            var categories = await db.DeckCategories.OrderBy(c => c.Position).ToArrayAsync();
            Assert.Equal([(draw.Id, "Draw", 0), (category.Id, "Ramp", 1)], categories.Select(c => (c.Id, c.Name, c.Position)));
            Assert.Equal(1, (await db.CollectionCards.SingleAsync(r => r.Id == survivor.Id)).Quantity);
            var row = await db.CollectionCards.SingleAsync(r => r.Id == card.Id);
            Assert.Equal(("old-print", 1, 2, 3, "private", "maybe"), (row.ScryfallId, row.Quantity, row.QuantityFoil, row.QuantityEtched, row.Notes, row.Board));
            Assert.Equal([category.Id, draw.Id], row.CategoryIds);
            Assert.Equal(added, row.AddedAt);
            Assert.Equal(("ja", "LP", 7.89m, "EUR"), (row.Language, row.Condition, row.PurchasePrice, row.PurchaseCurrency));
            Assert.Equal("""["signed"]""", row.TagsJson);
            Assert.Equal((1.23m, 2.34m, 3.45m), (row.PriceUsdAtAdd, row.PriceUsdFoilAtAdd, row.PriceUsdEtchedAtAdd));
            return true;
        });
    }

    [Fact]
    public async Task Restore_reads_the_rows_once_for_both_histories_and_saves_once_under_one_transaction()
    {
        var reads = new List<string>();
        var saves = 0;
        var transactions = 0;
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite("Data Source=:memory:")
            .LogTo(
                (id, _) => id == RelationalEventId.CommandExecuted || id == CoreEventId.SaveChangesStarting || id == RelationalEventId.TransactionStarted,
                e =>
                {
                    if (e.EventId == CoreEventId.SaveChangesStarting)
                        saves++;
                    if (e.EventId == RelationalEventId.TransactionStarted)
                        transactions++;
                    if (e is CommandExecutedEventData command && command.Command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
                        reads.Add(command.Command.CommandText);
                }).Options;
        await using var db = new MtgEngineDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Deck", isDeck: true);
        for (var i = 0; i < 12; i++)
            deck.Cards.Add(new(deck.Id, $"card-{i}"));
        db.Add(deck);
        await db.SaveChangesAsync();
        foreach (var row in deck.Cards)
            row.Quantity = 2;
        await db.SaveChangesAsync();
        var seen = await db.DeckHistory.MaxAsync(h => h.Id);
        db.ChangeTracker.Clear();
        reads.Clear();
        saves = transactions = 0;
        await new DeckHistoryService(db, new Lookup(), new CardHistoryService(db)).RestoreAsync("owner", deck.Id, seen, seen, default);

        Assert.Equal(1, saves);
        Assert.Equal(1, transactions);
        Assert.Single(reads, sql => sql.Contains("\"CollectionCards\"", StringComparison.Ordinal));
        Assert.Single(reads, sql => sql.Contains("\"Before\"", StringComparison.Ordinal));
        Assert.Equal(12, await db.CollectionCardEvents.CountAsync(e => e.QuantityDelta == -1 && e.QuantityAfter == 1));
        Assert.Equal(12, (await Before(db, deck.Id)).GetProperty("Rows").GetArrayLength());
    }

    [Fact]
    public async Task An_unrelated_edit_skips_the_old_blob_and_a_join_skips_reloading_the_deck()
    {
        var commands = new List<string>();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite("Data Source=:memory:")
            .LogTo(commands.Add, [RelationalEventId.CommandExecuted]).Options;
        await using var db = new MtgEngineDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Quick", isDeck: true);
        var row = new CollectionCard(deck.Id, "one");
        var other = new CollectionCard(deck.Id, "two");
        db.AddRange(deck, row, other);
        await db.SaveChangesAsync();
        row.Quantity = 2;
        await db.SaveChangesAsync();

        static bool ReadsBlob(string sql) => sql.Contains("FROM \"DeckHistory\"", StringComparison.Ordinal)
            && sql.Contains("\"Before\"", StringComparison.Ordinal);
        static bool ReadsRows(string sql) => sql.Contains("FROM \"CollectionCards\"", StringComparison.Ordinal)
            || sql.Contains("JOIN \"CollectionCards\"", StringComparison.Ordinal);

        commands.Clear();
        other.Quantity = 3;
        await db.SaveChangesAsync();
        Assert.Single(commands, ReadsRows);
        var header = Assert.Single(commands, sql => sql.Contains("FROM \"Collections\"", StringComparison.Ordinal));
        Assert.DoesNotContain("\"DeckOrder\"", header, StringComparison.Ordinal);
        Assert.DoesNotContain("\"UserId\"", header, StringComparison.Ordinal);
        Assert.DoesNotContain(commands, ReadsBlob);

        commands.Clear();
        other.Quantity = 4;
        await db.SaveChangesAsync();
        Assert.Contains(commands, ReadsBlob);
        Assert.DoesNotContain(commands, ReadsRows);
        Assert.Equal(["Create", "Edit", "Edit"], await Kinds(db, deck.Id));
        var state = await Before(db, deck.Id);
        Assert.Equal(1, state.GetProperty("Rows").EnumerateArray().Single(r => r.GetProperty("Id").GetGuid() == other.Id)
            .GetProperty("Quantity").GetInt32());
    }

    [Fact]
    public async Task Quick_edits_keep_the_first_state_and_last_counts_but_stop_at_another_row_or_action()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var deck = new Collection("owner", "Quick", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            var other = new CollectionCard(deck.Id, "ring", board: "side");
            db.AddRange(deck, row, other);
            await db.SaveChangesAsync();
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(2, 0));
            var first = await db.Database.SqlQueryRaw<long>("SELECT max(Id) AS Value FROM DeckHistory").SingleAsync();
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(3, 1));
            var latest = await db.Database.SqlQueryRaw<long>("SELECT max(Id) AS Value FROM DeckHistory").SingleAsync();
            Assert.True(latest > first);
            Assert.Equal(1, (await Before(db, deck.Id)).GetProperty("Rows").EnumerateArray().Single(r => r.GetProperty("Id").GetGuid() == row.Id).GetProperty("Quantity").GetInt32());
            Assert.Equal(4, await db.Database.SqlQueryRaw<int>("SELECT Count AS Value FROM DeckHistory WHERE Kind = 'Edit'").SingleAsync());
            await service.UpdateCollectionCardAsync(deck.Id, other.Id, "owner", new(4, 0));
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(5, 0));
            await db.Database.ExecuteSqlRawAsync("UPDATE DeckHistory SET CreatedAt = '2020-01-01'");
            await service.UpdateCollectionCardAsync(deck.Id, row.Id, "owner", new(6, 0));
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring"));
            await service.AddCardToCollectionAsync(deck.Id, "owner", new("ring", Quantity: 2));
            Assert.Equal(["Create", "Edit", "Edit", "Edit", "Edit", "Add"], await Kinds(db, deck.Id));
            Assert.Equal(3, await db.Database.SqlQueryRaw<int>("SELECT Count AS Value FROM DeckHistory WHERE Kind = 'Add'").SingleAsync());
            await service.EditDeckCardsAsync(deck.Id, "owner", new([row.Id], "move", "maybe"), default);
            await service.EditDeckCardsAsync(deck.Id, "owner", new([row.Id], "move", "main"), default);
            Assert.Equal(["Bulk", "Bulk"], (await Kinds(db, deck.Id)).TakeLast(2));
            return true;
        });
    }

    [Fact]
    public async Task Cleanup_keeps_two_hundred_per_deck_and_includes_the_exact_ninety_day_boundary()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var first = new Collection("owner", "First", isDeck: true);
            var second = new Collection("owner", "Second", isDeck: true);
            db.AddRange(first, second);
            await db.SaveChangesAsync();
            var now = DateTime.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x < 200)
                INSERT INTO DeckHistory(DeckId, CreatedAt, Kind, Count, Before)
                SELECT {first.Id}, {now}, 'Bulk', x, X'01' FROM n
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DeckHistory SET CreatedAt = {now.AddDays(-90)} WHERE DeckId = {second.Id}");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO DeckHistory(DeckId, CreatedAt, Kind, Count, Before) VALUES ({second.Id}, {now.AddDays(-90).AddTicks(-1)}, 'Undo', 0, X'01')");
            // Keep this test source runnable against the base assembly as well.
            var prune = typeof(CacheCleanupWorker).GetMethod("PruneDeckHistoryAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(prune);
            var removed = (Task<int>)prune.Invoke(null, [db, now, CancellationToken.None])!;
            Assert.Equal(2, await removed);
            Assert.Equal(Enumerable.Repeat("Bulk", 200), await Kinds(db, first.Id));
            Assert.Equal(["Create"], await Kinds(db, second.Id));
            return true;
        });
    }

    [Theory]
    [InlineData(600000000L, 1)]
    [InlineData(600000001L, 2)]
    public async Task Quick_change_window_includes_exactly_sixty_seconds(long ticks, int expected)
    {
        var clock = new FakeTimeProvider();
        using var host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        var deck = new Collection("owner", "Clock", isDeck: true);
        var row = new CollectionCard(deck.Id, "ring");
        db.AddRange(deck, row);
        await db.SaveChangesAsync();
        row.Quantity = 2;
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromTicks(ticks));
        row.Quantity = 3;
        await db.SaveChangesAsync();
        Assert.Equal(Enumerable.Repeat("Edit", expected), (await Kinds(db, deck.Id)).Skip(1));
    }

    [Fact]
    public async Task Restoring_a_changed_row_blocks_its_pending_undo_but_keeps_the_row_id()
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        var id = Guid.Parse(path.Split('/')[^1]);
        var row = new CollectionCard(id, "ring");
        var token = await _api.WithDbAsync(async db =>
        {
            var owner = (await db.Collections.SingleAsync()).UserId;
            db.Add(row);
            await db.SaveChangesAsync();
            // Keep the token live through the HTTP restore even on a slow runner.
            var (changes, _) = Writers(db, new Lookup(), new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1)));
            var edit = await changes.UpdateAsync(id, row.Id, owner, new(5, 0), default);
            return edit.Change.Token;
        });
        var url = path + "/history";
        var page = await Body(await http.GetAsync(url));
        Assert.Equal("Sol Ring", page[0].GetProperty("cardName").GetString());
        var seen = page[0].GetProperty("id").GetInt64();
        (await http.PostAsJsonAsync($"{url}/{seen}/restore", new { seen })).EnsureSuccessStatusCode();
        await Error(await http.PostAsync($"/api/collections/undo/{token}", null), HttpStatusCode.Conflict,
            "These cards changed after the action. Undo would overwrite newer work.");
        Assert.Equal(1, await _api.WithDbAsync(db => db.CollectionCards.Where(c => c.Id == row.Id).Select(c => c.Quantity).SingleAsync()));
    }

    [Fact]
    public async Task Location_removal_snapshots_the_box_but_restore_cannot_relink_a_deleted_location()
    {
        using var http = await LoginAsync("owner");
        var path = await Deck(http);
        var id = Guid.Parse(path.Split('/')[^1]);
        await _api.WithDbAsync(async db =>
        {
            var owner = (await db.Collections.SingleAsync()).UserId;
            var location = new StorageLocation { Name = "Box", UserId = owner };
            db.AddRange(location, new CollectionCard(id, "ring") { StorageLocationId = location.Id });
            await db.SaveChangesAsync();
            await new StorageLocationService(db, TimeProvider.System).DeleteAsync(owner, location.Id, default);
            Assert.Equal(location.Id, (await Before(db, id)).GetProperty("Rows")[0].GetProperty("StorageLocationId").GetGuid());
            return true;
        });
        var url = path + "/history";
        var page = await Body(await http.GetAsync(url));
        Assert.Equal("Bulk", page[0].GetProperty("kind").GetString());
        var seen = page[0].GetProperty("id").GetInt64();
        (await http.PostAsJsonAsync($"{url}/{seen}/restore", new { seen })).EnsureSuccessStatusCode();
        Assert.Null(await _api.WithDbAsync(db => db.CollectionCards.Select(c => c.StorageLocationId).SingleAsync()));
    }

    [Fact]
    public async Task Account_deletion_cascades_only_the_departing_owners_history()
    {
        using var first = await LoginAsync("first");
        using var second = await LoginAsync("second");
        var a = await Deck(first);
        var b = await Deck(second);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/account")
        {
            Content = JsonContent.Create(new { password = ApiFactory.Password }),
        };
        (await first.SendAsync(request)).EnsureSuccessStatusCode();
        Assert.Empty(await _api.WithDbAsync(db => Kinds(db, Guid.Parse(a.Split('/')[^1]))));
        Assert.Equal(["Create"], await _api.WithDbAsync(db => Kinds(db, Guid.Parse(b.Split('/')[^1]))));
    }

    [Fact]
    public async Task A_retry_after_a_failed_save_snapshots_the_deck_again_instead_of_saving_the_left_over_entry()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Retry", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring", "print");
            db.AddRange(deck, row, new CollectionCard(deck.Id, "ring", "print", board: "side"));
            await db.SaveChangesAsync();
            row.Board = "side";
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await _api.WithDbAsync(async other =>
            {
                (await other.Collections.SingleAsync()).Name = "Elsewhere";
                return await other.SaveChangesAsync();
            });
            row.Board = "main";
            row.Quantity = 2;
            await db.SaveChangesAsync();
            Assert.Equal(["Create", "Name", "Edit"], await Kinds(db, deck.Id));
            Assert.Equal("Elsewhere", (await Before(db, deck.Id)).GetProperty("Name").GetString());
            return true;
        });
    }

    [Fact]
    public async Task A_rolled_back_transaction_leaves_no_entry_and_the_context_stays_usable()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Rollback", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                row.Quantity = 2;
                await db.SaveChangesAsync();
                await tx.RollbackAsync();
            }
            Assert.Equal(["Create"], await Kinds(db, deck.Id));
            row.Quantity = 3;
            await db.SaveChangesAsync();
            Assert.Equal(["Create", "Edit"], await Kinds(db, deck.Id));
            return true;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_set_based_write_that_fails_leaves_no_entry_for_the_next_save(bool retry)
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var deck = new Collection("owner", "Sql", isDeck: true);
            var row = new CollectionCard(deck.Id, "ring");
            db.AddRange(deck, row);
            await db.SaveChangesAsync();
            var categories = new DeckCategoryService(db);
            var category = await categories.SaveAsync("owner", deck.Id, null, new("Ramp"), default);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_assign BEFORE UPDATE OF CategoryIds ON CollectionCards
                BEGIN SELECT RAISE(ABORT, 'fail assign'); END;
                """);
            Task Assign() => categories.AssignAsync("owner", deck.Id, new([row.Id], [category.Id]), default);
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(Assign);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_assign");
            if (retry)
            {
                await Assign();
                Assert.Equal(["Create", "Categories", "Categories"], await Kinds(db, deck.Id));
            }
            else
            {
                deck.Name = "Renamed";
                await db.SaveChangesAsync();
                Assert.Equal(["Create", "Categories", "Name"], await Kinds(db, deck.Id));
            }
            return true;
        });
    }

    [Fact]
    public async Task Restoring_the_source_of_a_move_brings_the_card_back_and_leaves_the_moved_copy()
    {
        using var http = _api.Client();
        await _api.WithDbAsync(async db =>
        {
            var service = new CollectionService(db, new Lookup(), new CardHistoryService(db));
            var source = new Collection("owner", "Source", isDeck: true);
            var target = new Collection("owner", "Target", isDeck: true);
            var row = new CollectionCard(source.Id, "ring", quantity: 2);
            db.AddRange(source, target, row);
            await db.SaveChangesAsync();
            var moved = await service.MoveCardAsync(source.Id, row.Id, "owner", new(target.Id));
            var seen = await db.DeckHistory.Where(h => h.DeckId == source.Id).MaxAsync(h => h.Id);
            db.ChangeTracker.Clear();
            await new DeckHistoryService(db, new Lookup(), new CardHistoryService(db)).RestoreAsync("owner", source.Id, seen, seen, default);
            var rows = await db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.CollectionId);
            Assert.Equal((row.Id, 2), (rows[source.Id].Id, rows[source.Id].Quantity));
            Assert.Equal((moved.Target.Id, 2), (rows[target.Id].Id, rows[target.Id].Quantity));
            Assert.NotEqual(row.Id, moved.Target.Id);
            return true;
        });
    }

    [Fact]
    public async Task Parallel_edits_and_an_edit_during_a_restore_lose_nothing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deck-history-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        var deck = new Collection("owner", "Parallel", isDeck: true);
        var one = new CollectionCard(deck.Id, "ring");
        var two = new CollectionCard(deck.Id, "other");
        try
        {
            await using var read = new MtgEngineDbContext(options);
            await read.Database.EnsureCreatedAsync();
            read.AddRange(deck, one, two);
            await read.SaveChangesAsync();
            Task Edit(CollectionCard row, int quantity) => Task.Run(async () =>
            {
                await using var db = new MtgEngineDbContext(options);
                var (changes, _) = Writers(db, new Lookup());
                await changes.UpdateAsync(deck.Id, row.Id, "owner", new(quantity, 0), default);
            });
            Task<int> Quantity(CollectionCard row) => read.CollectionCards.Where(c => c.Id == row.Id).Select(c => c.Quantity).SingleAsync();
            for (var i = 2; i < 22; i++)
            {
                await Task.WhenAll(Edit(one, i), Edit(two, i));
                Assert.Equal((i, i), (await Quantity(one), await Quantity(two)));
                var seen = await read.DeckHistory.MaxAsync(h => h.Id);
                var restore = Task.Run(async () =>
                {
                    await using var db = new MtgEngineDbContext(options);
                    // A restore that loses the race is refused; it never overwrites the edit.
                    try
                    { await new DeckHistoryService(db, new Lookup(), new CardHistoryService(db)).RestoreAsync("owner", deck.Id, seen, seen, default); }
                    catch (InvalidResourceStateException ex) { Assert.Equal("The deck changed. Reload its history.", ex.Message); }
                    // The edit joined the entry being restored, which gave it a new id.
                    catch (ResourceNotFoundException) { }
                });
                await Task.WhenAll(restore, Edit(one, i + 100));
                Assert.Equal(i + 100, await Quantity(one));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // A registered delay means the sweep has released its scope. Polling the shared
    // SQLite connection while the worker is using it can itself break the sweep.
    private sealed class CleanupClock() : FakeTimeProvider(new DateTimeOffset(2050, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
        private readonly Channel<TimeSpan> _delays = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _delays.Writer.TryWrite(dueTime);
            return timer;
        }

        public Task<TimeSpan> NextDelayAsync() =>
            _delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private Task<Guid> SeedHistoryAsync(DateTime createdAt) => _api.WithDbAsync(async db =>
    {
        var deck = new Collection("owner", "Old", isDeck: true);
        db.Add(deck);
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DeckHistory SET CreatedAt = {createdAt} WHERE DeckId = {deck.Id}"));
        return deck.Id;
    });

    [Fact]
    public async Task The_cleanup_worker_sweeps_old_entries()
    {
        var clock = new CleanupClock();
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-90);
        var old = await SeedHistoryAsync(cutoff.AddTicks(-1));
        var boundary = await SeedHistoryAsync(cutoff);
        using var log = new LogCapture();
        using var worker = new CacheCleanupWorker(
            _api.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            log.For<CacheCleanupWorker>());

        await worker.StartAsync(default);
        Assert.Equal(TimeSpan.FromHours(24), await clock.NextDelayAsync());
        Assert.Empty(await _api.WithDbAsync(db => Kinds(db, old)));
        Assert.Equal(["Create"], await _api.WithDbAsync(db => Kinds(db, boundary)));

        clock.Advance(TimeSpan.FromHours(24));
        Assert.Equal(TimeSpan.FromHours(24), await clock.NextDelayAsync());
        await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(await _api.WithDbAsync(db => Kinds(db, boundary)));
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task A_failed_cleanup_logs_once_retries_in_five_minutes_then_returns_to_daily_sweeps()
    {
        var clock = new CleanupClock();
        var id = await SeedHistoryAsync(clock.GetUtcNow().UtcDateTime.AddDays(-91));
        await _api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TRIGGER fail_cleanup BEFORE DELETE ON DeckHistory
            BEGIN SELECT RAISE(ABORT, 'cleanup blocked'); END;
            """));
        using var log = new LogCapture();
        using var worker = new CacheCleanupWorker(
            _api.Services.GetRequiredService<IServiceScopeFactory>(),
            clock,
            log.For<CacheCleanupWorker>());

        await worker.StartAsync(default);
        Assert.Equal(TimeSpan.FromMinutes(5), await clock.NextDelayAsync());
        Assert.Equal(["Create"], await _api.WithDbAsync(db => Kinds(db, id)));
        var failure = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, failure.Level);
        Assert.Equal("CacheCleanupWorker: sweep failed", failure.Message);
        Assert.Contains("cleanup blocked", Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(failure.Exception).Message, StringComparison.Ordinal);

        await _api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_cleanup"));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromHours(24), await clock.NextDelayAsync());
        await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(await _api.WithDbAsync(db => Kinds(db, id)));
        Assert.Single(log.Entries);
    }

    [Fact]
    public void Set_based_deck_writers_must_capture_before_they_bypass_the_tracker()
    {
        using var module = ModuleDefinition.ReadModule(typeof(MtgEngineDbContext).Assembly.Location);
        var guarded = new List<string>();
        foreach (var type in module.GetTypes().Where(t => !t.FullName.Contains("Migrations", StringComparison.Ordinal)))
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                var calls = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray();
                static bool Writes(MethodReference call) =>
                    call is GenericInstanceMethod generic && call.Name is "ExecuteUpdate" or "ExecuteUpdateAsync" or "ExecuteDelete" or "ExecuteDeleteAsync"
                    && generic.GenericArguments.Any(a => a.FullName == typeof(Collection).FullName
                        || a.FullName == typeof(CollectionCard).FullName || a.FullName == typeof(DeckCategory).FullName);
                Assert.DoesNotContain(calls, c => c.Name == "SaveChanges" && c.DeclaringType.Name.EndsWith("DbContext", StringComparison.Ordinal));
                if (!calls.Any(Writes) && !(calls.Any(c => c.Name.StartsWith("ExecuteSql", StringComparison.Ordinal))
                    && method.Body.Instructions.Select(i => i.Operand).OfType<string>().Any(s =>
                        s.Contains("Collection", StringComparison.OrdinalIgnoreCase) || s.Contains("DeckCategories", StringComparison.OrdinalIgnoreCase))))
                    continue;
                var site = type.FullName + "." + method.Name;
                // Physical purges, binder-only metadata and library order do not change restorable content.
                if (new[] { "AccountManagementService/<DeleteAsync>", "DeletedCollectionPurge/<PurgeAsync>",
                    "CommanderDeckSeeder/<ClearSeedAsync>", "CollectionMetadataService/<SetLocationAsync>",
                    "DeckLibraryService/<DeleteAsync>", "DeckLibraryService/<OrderFoldersAsync>", "DeckLibraryService/<OrderDecksAsync>" }
                    .Any(s => site.Contains(s, StringComparison.Ordinal)))
                    continue;
                // The add's two SQL helpers are local functions under the same capture.
                if (site.Contains("<AddPreparedCardAsync>g__", StringComparison.Ordinal))
                    continue;
                var capture = Array.FindIndex(calls, c => c.DeclaringType.Name == "DeckHistory" && c.Name == "CaptureAsync");
                var write = Array.FindIndex(calls, c => Writes(c) || c.Name.StartsWith("ExecuteSql", StringComparison.Ordinal));
                Assert.True(capture >= 0 && capture < write, site);
                guarded.Add(site);
            }
        }
        Assert.Contains(guarded, s => s.Contains("AddPreparedCardAsync", StringComparison.Ordinal));
        Assert.Contains(guarded, s => s.Contains("AssignAsync", StringComparison.Ordinal));
    }
}

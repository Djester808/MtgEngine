using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Adding to the wishlist and reading what the decks still want (#119).</summary>
public sealed class WishlistTests : IDisposable
{
    private const string Bolt = "11111111-1111-1111-1111-111111111111";
    private const string Vial = "22222222-2222-2222-2222-222222222222";
    private const string Ring = "33333333-3333-3333-3333-333333333333";
    private const string Forest = "44444444-4444-4444-4444-444444444444";
    private const string Owner = "owner";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;

    public WishlistTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    private WishlistService Service(MtgEngineDbContext? db = null, ICardLookup? lookup = null)
    {
        db ??= _db;
        lookup ??= new Lookup();
        return new(db, lookup, new CardHistoryService(db), new DeckOwnershipService(db, lookup));
    }

    private Collection Seed(string name, string kind, bool isDeck, params (string Oracle, int Qty, string Board)[] rows) =>
        Seed(_db, name, kind, isDeck, rows);

    private static Collection Seed(MtgEngineDbContext db, string name, string kind, bool isDeck,
        params (string Oracle, int Qty, string Board)[] rows)
    {
        var collection = new Collection(Owner, name, isDeck: isDeck) { Kind = kind };
        db.Collections.Add(collection);
        foreach (var row in rows)
            db.CollectionCards.Add(new CollectionCard(collection.Id, row.Oracle, null, row.Qty, 0, board: row.Board));
        db.SaveChanges();
        return collection;
    }

    private Dictionary<string, int> Wishlist() => _db.CollectionCards.AsNoTracking()
        .Where(c => c.Collection.UserId == Owner && c.Collection.Kind == CollectionKinds.Wishlist)
        .ToDictionary(c => c.OracleId, c => c.Quantity);

    [Fact]
    public async Task Adding_a_card_creates_the_wishlist_once_and_a_retry_never_double_counts()
    {
        var service = Service();

        var first = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 2), default);
        var retry = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 2), default);

        Assert.Equal(first.WishlistId, retry.WishlistId);
        Assert.Equal((1, 0), (first.CardsAdded, first.CardsUnchanged));
        Assert.Equal((0, 1), (retry.CardsAdded, retry.CardsUnchanged));
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 2 }, Wishlist());
        Assert.Single(_db.Collections.Where(c => c.Kind == CollectionKinds.Wishlist));
    }

    [Fact]
    public async Task Adding_raises_a_wanted_count_but_never_lowers_it()
    {
        var service = Service();
        await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 3), default);

        var lower = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 1), default);
        var higher = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 4), default);

        Assert.Equal((0, 1), (lower.CardsAdded, lower.CardsUnchanged));
        Assert.Equal((1, 0), (higher.CardsAdded, higher.CardsUnchanged));
        Assert.Equal(4, Wishlist()[Bolt]);
    }

    [Fact]
    public async Task Deck_missing_cards_go_to_the_wishlist_in_one_call_net_of_owned_copies()
    {
        Seed("Binder", CollectionKinds.Collection, false, (Bolt, 1, "main"));
        Seed("Trades", CollectionKinds.Trade, false, (Vial, 1, "main"));
        Seed("Old wants", CollectionKinds.Wishlist, false, (Ring, 5, "main"));
        var deck = Seed("Burn", CollectionKinds.Collection, true,
            (Bolt, 4, "main"), (Vial, 1, "main"), (Ring, 1, "side"), (Bolt, 9, "maybe"));

        var result = await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);
        var retry = await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        // Bolt: 4 needed, 1 owned. Vial: owned in the trade binder. Ring: the wishlist already
        // wants 5, and wanting is not owning, so it still counts as missing but is unchanged.
        // The maybeboard is not part of the deck.
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3, [Ring] = 5 }, Wishlist());
        Assert.Equal((1, 1), (result.CardsAdded, result.CardsUnchanged));
        Assert.Equal((0, 2), (retry.CardsAdded, retry.CardsUnchanged));
    }

    [Fact]
    public async Task Overlapping_deck_adds_raise_the_shortfall_once_and_keep_higher_wants()
    {
        var file = Path.Combine(Path.GetTempPath(), $"wishlist-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={file};Default Timeout=1;Pooling=False";
        try
        {
            var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connectionString).Options;
            await using var db = new MtgEngineDbContext(options);
            await using var other = new MtgEngineDbContext(options);
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

            var deck = Seed(db, "Burn", CollectionKinds.Collection, true, (Bolt, 5, "commander"), (Ring, 1, "side"));
            var owned = Seed(db, "Owned", CollectionKinds.Collection, false, (Bolt, 1, "main"));
            var wishlist = Seed(db, "Wants", CollectionKinds.Wishlist, false, (Bolt, 1, "main"), (Ring, 7, "main"));
            db.CollectionCards.Add(new CollectionCard(wishlist.Id, Bolt, "pinned", 0, 1) { QuantityEtched = 1 });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await using var writer = new SqliteConnection(connectionString);
            await writer.OpenAsync();
            await using var update = writer.CreateCommand();
            update.CommandText = "UPDATE CollectionCards SET Quantity = Quantity + 1 WHERE CollectionId = $owned";
            update.Parameters.AddWithValue("$owned", owned.Id);
            var second = Service(other);
            Task<WishlistAddResultDto>? pending = null;
            db.SavingChanges += (_, _) =>
            {
                // A direct inventory edit bypasses the per-user gate between the shortfall read and save.
                var busy = Assert.Throws<SqliteException>(() => update.ExecuteNonQuery());
                Assert.Equal(5, busy.SqliteErrorCode);
                Assert.NotNull(db.Database.CurrentTransaction);
                pending = second.AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);
            };

            var first = await Service(db).AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);
            Assert.NotNull(pending);
            var retry = await pending;

            Assert.Equal(new WishlistAddResultDto(wishlist.Id, 1, 1), first);
            Assert.Equal(new WishlistAddResultDto(wishlist.Id, 0, 2), retry);
            var rows = await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == wishlist.Id).ToListAsync();
            Assert.Equal([Bolt, Bolt, Ring], rows.Select(c => c.OracleId).Order(StringComparer.Ordinal));
            Assert.Equal(7, rows.Single(c => c.OracleId == Ring).Quantity);
            Assert.Equal(2, rows.Single(c => c.OracleId == Bolt && c.ScryfallId == null).Quantity);
            var pinned = rows.Single(c => c.ScryfallId == "pinned");
            Assert.Equal((0, 1, 1), (pinned.Quantity, pinned.QuantityFoil, pinned.QuantityEtched));
            var change = Assert.Single(db.CollectionCardEvents);
            Assert.Equal((Bolt, CollectionCardEventType.QuantityChanged, 1, 2),
                (change.OracleId, change.EventType, change.QuantityDelta, change.QuantityAfter));
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        finally
        {
            foreach (var path in new[] { file, file + "-wal", file + "-shm" })
                File.Delete(path);
        }
    }

    [Fact]
    public async Task Deck_and_inventory_edits_during_catalogue_lookup_are_included_in_the_saved_shortfall()
    {
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 4, "main"));
        var binder = Seed("Binder", CollectionKinds.Collection, false);
        var lookup = new EditDuringLookup(_db,
            [new CollectionCard(deck.Id, Ring, board: "commander"), new CollectionCard(binder.Id, Bolt)]);
        var service = Service(lookup: lookup);

        var result = await service.AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        Assert.Equal((2, 0), (result.CardsAdded, result.CardsUnchanged));
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3, [Ring] = 1 }, Wishlist());
        Assert.Equal([Bolt, Ring], lookup.Requests);
    }

    [Fact]
    public async Task A_deck_that_changes_on_every_lookup_stops_after_three_attempts_without_creating_a_wishlist()
    {
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 1, "main"));
        var lookup = new EditDuringLookup(_db,
            [new CollectionCard(deck.Id, Vial)], [new CollectionCard(deck.Id, Ring)], [new CollectionCard(deck.Id, Forest)]);

        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            Service(lookup: lookup).AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default));

        Assert.Equal("This deck kept changing while saving. Try again.", error.Message);
        Assert.Equal([Bolt, Vial, Ring], lookup.Requests);
        Assert.Empty(_db.Collections.IgnoreQueryFilters().Where(c => c.Kind == CollectionKinds.Wishlist));
        Assert.Empty(_db.CollectionCards.IgnoreQueryFilters().Where(c => c.CollectionId != deck.Id));
    }

    [Fact]
    public async Task A_deck_that_stops_changing_on_the_third_lookup_saves_all_three_cards()
    {
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 1, "main"));
        var lookup = new EditDuringLookup(_db, [new CollectionCard(deck.Id, Vial)], [new CollectionCard(deck.Id, Ring)]);

        var result = await Service(lookup: lookup).AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        Assert.Equal([Bolt, Vial, Ring], lookup.Requests);
        Assert.Equal((3, 0), (result.CardsAdded, result.CardsUnchanged));
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 1, [Vial] = 1, [Ring] = 1 }, Wishlist());
    }

    private sealed class EditDuringLookup(MtgEngineDbContext db, params CollectionCard[][] edits) : StubScryfallService
    {
        public List<string> Requests { get; } = [];

        public override async Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Assert.Null(db.Database.CurrentTransaction);
            Requests.Add(oracleId);
            if (Requests.Count <= edits.Length)
            {
                db.CollectionCards.AddRange(edits[Requests.Count - 1]);
                await db.SaveChangesAsync();
            }
            return new CardDefinition { OracleId = oracleId, Name = "Card" };
        }
    }

    [Fact]
    public async Task Another_users_deck_or_a_collection_id_is_not_found()
    {
        var binder = Seed("Binder", CollectionKinds.Collection, false, (Bolt, 1, "main"));
        var stranger = new Collection("stranger", "Their deck", isDeck: true);
        _db.Collections.Add(stranger);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            Service().AddMissingFromDeckAsync(Owner, stranger.Id, includeBasicLands: false, default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            Service().AddMissingFromDeckAsync(Owner, binder.Id, includeBasicLands: false, default));
        Assert.Empty(Wishlist());
    }

    [Fact]
    public async Task Wanted_by_decks_counts_commander_rows()
    {
        Seed("Artifacts", CollectionKinds.Collection, true, (Ring, 1, "commander"));

        var wanted = Assert.Single(await Service().WantedByDecksAsync(Owner, default));

        Assert.Equal((Ring, "Sol Ring", 1), (wanted.OracleId, wanted.Name, wanted.Missing));
        Assert.Equal(["Artifacts"], wanted.Decks);
    }

    [Fact]
    public async Task Wanted_by_decks_assumes_basic_lands_are_owned()
    {
        Seed("Ramp", CollectionKinds.Collection, true, (Forest, 12, "main"), (Ring, 1, "main"));

        var wanted = Assert.Single(await Service().WantedByDecksAsync(Owner, default));

        Assert.Equal((Ring, 1), (wanted.OracleId, wanted.Missing));
    }

    [Fact]
    public async Task Wanted_by_my_decks_lists_each_short_card_with_the_decks_that_want_it()
    {
        Seed("Binder", CollectionKinds.Collection, false, (Bolt, 2, "main"), (Vial, 1, "main"));
        Seed("Wants", CollectionKinds.Wishlist, false, (Vial, 9, "main"));
        Seed("Burn", CollectionKinds.Collection, true, (Bolt, 4, "main"), (Vial, 1, "main"));
        Seed("Artifacts", CollectionKinds.Collection, true, (Vial, 2, "side"), (Bolt, 1, "main"), (Ring, 3, "maybe"));
        var other = new Collection("stranger", "Not mine", isDeck: true);
        _db.Collections.Add(other);
        _db.CollectionCards.Add(new CollectionCard(other.Id, Ring, null, 4));
        await _db.SaveChangesAsync();

        var wanted = await Service().WantedByDecksAsync(Owner, default);

        // Bolt: the hungriest deck needs 4, 2 owned. Vial: Artifacts needs 2, 1 owned (the
        // wishlist's 9 are wanted, not owned). Ring is only on a maybeboard and another user's deck.
        Assert.Equal(
            [("Aether Vial", 1, new[] { "Artifacts" }), ("Lightning Bolt", 2, new[] { "Burn" })],
            wanted.Select(w => (w.Name, w.Missing, w.Decks)).ToArray(),
            new WantedComparer());
    }

    [Fact]
    public async Task Adds_record_history_and_bump_the_wishlist_only_when_a_count_rises()
    {
        var service = Service();
        var created = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 2), default);
        var wishlist = _db.Collections.AsNoTracking().Single(c => c.Id == created.WishlistId);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await _db.Collections.Where(c => c.Id == wishlist.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, stamp));
        _db.ChangeTracker.Clear();

        await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 1), default);
        Assert.Equal(stamp, _db.Collections.AsNoTracking().Single(c => c.Id == wishlist.Id).UpdatedAt);

        await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 5), default);
        Assert.True(_db.Collections.AsNoTracking().Single(c => c.Id == wishlist.Id).UpdatedAt > stamp);

        var events = _db.CollectionCardEvents.AsNoTracking().OrderBy(e => e.CreatedAt).ThenBy(e => e.QuantityAfter).ToList();
        Assert.Equal(
            [(CollectionCardEventType.Added, 2, 2), (CollectionCardEventType.QuantityChanged, 3, 5)],
            events.Select(e => (e.EventType, e.QuantityDelta, e.QuantityAfter)));
        Assert.All(events, e => Assert.Equal(WishlistService.DefaultName, e.CollectionName));
    }

    [Fact]
    public async Task Adds_go_to_the_oldest_wishlist_and_its_unpinned_row()
    {
        var older = Seed("Older wants", CollectionKinds.Wishlist, false);
        var newer = Seed("Newer wants", CollectionKinds.Wishlist, false, (Bolt, 7, "main"));
        older.CreatedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _db.CollectionCards.Add(new CollectionCard(older.Id, Bolt, "pinned-printing", 1) { Board = "main" });
        _db.CollectionCards.Add(new CollectionCard(older.Id, Bolt, null, 1, board: "side"));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var result = await Service().AddAsync(Owner, new AddToWishlistRequest(Bolt, 5), default);

        Assert.Equal(older.Id, result.WishlistId);
        Assert.Equal((1, 0), (result.CardsAdded, result.CardsUnchanged));
        var unpinnedMain = _db.CollectionCards.AsNoTracking()
            .Single(c => c.CollectionId == older.Id && c.ScryfallId == null && c.Board == "main");
        Assert.Equal(3, unpinnedMain.Quantity);
        Assert.Equal(1, _db.CollectionCards.AsNoTracking().Single(c => c.CollectionId == older.Id && c.ScryfallId != null).Quantity);
        Assert.Equal(7, _db.CollectionCards.AsNoTracking().Single(c => c.CollectionId == newer.Id).Quantity);
    }

    [Fact]
    public async Task Every_finish_counts_toward_deck_needs_and_owned_copies()
    {
        var binder = Seed("Binder", CollectionKinds.Collection, false);
        _db.CollectionCards.Add(new CollectionCard(binder.Id, Bolt, null, 0, 1) { QuantityEtched = 1 });
        var deck = Seed("Burn", CollectionKinds.Collection, true);
        _db.CollectionCards.Add(new CollectionCard(deck.Id, Bolt, null, 1, 2) { QuantityEtched = 2 });
        _db.CollectionCards.Add(new CollectionCard(deck.Id, Vial, null, 0, 0));
        await _db.SaveChangesAsync();

        var wanted = await Service().WantedByDecksAsync(Owner, default);
        await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        var card = Assert.Single(wanted);
        Assert.Equal((Bolt, 3), (card.OracleId, card.Missing));
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3 }, Wishlist());
    }

    [Fact]
    public async Task Wanted_by_my_decks_names_short_decks_in_order_and_unknown_cards_plainly()
    {
        const string Unknown = "99999999-9999-9999-9999-999999999999";
        Seed("zeta deck", CollectionKinds.Collection, true, (Bolt, 2, "main"), (Unknown, 1, "main"));
        Seed("Alpha deck", CollectionKinds.Collection, true, (Bolt, 3, "main"));
        Seed("Mid deck", CollectionKinds.Collection, true, (Vial, 1, "main"));

        var wanted = await Service().WantedByDecksAsync(Owner, default);

        Assert.Equal(["Aether Vial", "Lightning Bolt", "Unknown card"], wanted.Select(w => w.Name));
        var bolt = wanted.Single(w => w.OracleId == Bolt);
        Assert.Equal(3, bolt.Missing);
        Assert.Equal(["Alpha deck", "zeta deck"], bolt.Decks);
    }

    [Fact]
    public async Task Cancelled_reads_and_adds_stop_and_store_nothing()
    {
        Seed("Burn", CollectionKinds.Collection, true, (Bolt, 2, "main"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().WantedByDecksAsync(Owner, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().AddAsync(Owner, new AddToWishlistRequest(Bolt), cancelled.Token));
        Assert.Empty(Wishlist());
    }

    [Fact]
    public async Task A_request_cancelled_while_naming_the_wanted_cards_stops_before_the_next_card()
    {
        // A ready catalogue answers a hit without looking at the token, so the loop itself has to.
        Seed("Burn", CollectionKinds.Collection, true, (Bolt, 2, "main"), (Vial, 2, "main"), (Ring, 2, "main"));
        using var request = new CancellationTokenSource();
        var lookup = new CancelOnFirstNameLookup(request);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service(lookup: lookup).WantedByDecksAsync(Owner, request.Token));
        Assert.Equal(1, lookup.Calls);
    }

    [Fact]
    public async Task Deck_needs_and_owned_copies_add_up_across_rows_and_collections()
    {
        Seed("Binder", CollectionKinds.Collection, false, (Bolt, 1, "main"), (Vial, 3, "main"));
        Seed("Trades", CollectionKinds.Trade, false, (Bolt, 1, "main"));
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 3, "main"), (Bolt, 2, "side"), (Vial, 2, "main"));
        var strangersWants = new Collection("stranger", "Their wants") { Kind = CollectionKinds.Wishlist, CreatedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        _db.Collections.Add(strangersWants);
        await _db.SaveChangesAsync();

        var wanted = await Service().WantedByDecksAsync(Owner, default);
        var result = await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        // Bolt: 3 + 2 in the deck, 1 + 1 owned. Vial: fully owned, so not wanted at all.
        var bolt = Assert.Single(wanted);
        Assert.Equal((Bolt, 3), (bolt.OracleId, bolt.Missing));
        Assert.NotEqual(strangersWants.Id, result.WishlistId);
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3 }, Wishlist());
        Assert.Empty(_db.CollectionCards.Where(c => c.CollectionId == strangersWants.Id));
    }

    [Fact]
    public async Task A_fully_owned_deck_still_returns_a_wishlist_that_exists()
    {
        Seed("Binder", CollectionKinds.Collection, false, (Bolt, 4, "main"));
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 4, "main"));

        var result = await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        Assert.Equal((0, 0), (result.CardsAdded, result.CardsUnchanged));
        var wishlist = _db.Collections.AsNoTracking().SingleOrDefault(c => c.Id == result.WishlistId);
        Assert.NotNull(wishlist);
        Assert.Equal(CollectionKinds.Wishlist, wishlist.Kind);
    }

    [Fact]
    public async Task An_add_that_races_another_insert_of_the_same_card_folds_into_it_instead_of_failing()
    {
        var wishlist = Seed("Wants", CollectionKinds.Wishlist, false);
        // Another request (the generic add-card route) inserts the same unpinned row between this
        // add's read and its save, so the unique index rejects this add's insert once.
        var racer = new RacingInsert(_connection, wishlist.Id, Bolt, quantity: 1, times: 1);
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_connection).AddInterceptors(racer).Options);

        var result = await Service(db).AddAsync(Owner, new AddToWishlistRequest(Bolt, 3), default);

        Assert.Equal(1, racer.Inserted);
        Assert.Equal((1, 0), (result.CardsAdded, result.CardsUnchanged));
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3 }, Wishlist());
    }

    [Fact]
    public async Task An_add_that_keeps_colliding_is_a_conflict_not_a_server_error()
    {
        var wishlist = Seed("Wants", CollectionKinds.Wishlist, false);
        var racer = new RacingInsert(_connection, wishlist.Id, Bolt, quantity: 1, times: 2);
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_connection).AddInterceptors(racer).Options);

        var error = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            Service(db).AddAsync(Owner, new AddToWishlistRequest(Vial, 3), default));
        Assert.Equal("Your wishlist changed while saving. Try again.", error.Message);
    }

    /// <summary>
    /// Before a save, inserts a wishlist row through another context on the same connection, the
    /// way a concurrent request would, so the save under test hits the unpinned unique index.
    /// </summary>
    private sealed class RacingInsert(SqliteConnection connection, Guid wishlistId, string oracleId, int quantity, int times)
        : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int Inserted { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Inserted < times)
            {
                Inserted++;
                var target = eventData.Context!.ChangeTracker.Entries<CollectionCard>()
                    .Select(e => e.Entity.OracleId).FirstOrDefault() ?? oracleId;
                await using var other = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
                await other.CollectionCards.Where(c => c.CollectionId == wishlistId && c.OracleId == target).ExecuteDeleteAsync(cancellationToken);
                other.CollectionCards.Add(new CollectionCard(wishlistId, target, null, quantity));
                await other.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Imported_pinned_and_foil_copies_count_toward_the_wanted_count()
    {
        var wishlist = Seed("Wants", CollectionKinds.Wishlist, false);
        _db.CollectionCards.Add(new CollectionCard(wishlist.Id, Bolt, "pinned-printing", 0, 3) { QuantityEtched = 1 });
        await _db.SaveChangesAsync();
        var service = Service();

        var same = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 4), default);
        var more = await service.AddAsync(Owner, new AddToWishlistRequest(Bolt, 6), default);

        Assert.Equal((0, 1), (same.CardsAdded, same.CardsUnchanged));
        Assert.Equal((1, 0), (more.CardsAdded, more.CardsUnchanged));
        var rows = _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == wishlist.Id).ToList();
        Assert.Equal(6, rows.Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched));
        Assert.Equal(2, rows.Single(r => r.ScryfallId == null).Quantity);
    }

    [Fact]
    public async Task Deck_missing_cards_count_imported_pinned_wishlist_copies()
    {
        var wishlist = Seed("Wants", CollectionKinds.Wishlist, false);
        _db.CollectionCards.Add(new CollectionCard(wishlist.Id, Bolt, "pinned-printing", 0, 4));
        _db.CollectionCards.Add(new CollectionCard(wishlist.Id, Vial, "vial-printing", 1, 0));
        await _db.SaveChangesAsync();
        var deck = Seed("Burn", CollectionKinds.Collection, true, (Bolt, 4, "main"), (Vial, 3, "main"));

        var result = await Service().AddMissingFromDeckAsync(Owner, deck.Id, includeBasicLands: false, default);

        Assert.Equal((1, 1), (result.CardsAdded, result.CardsUnchanged));
        var rows = _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == wishlist.Id).ToList();
        Assert.Equal(4, rows.Where(r => r.OracleId == Bolt).Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched));
        Assert.Equal(3, rows.Where(r => r.OracleId == Vial).Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched));
        Assert.Equal(2, rows.Single(r => r.OracleId == Vial && r.ScryfallId == null).Quantity);
    }

    [Fact]
    public async Task A_missing_deck_says_so()
    {
        var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            Service().AddMissingFromDeckAsync(Owner, Guid.NewGuid(), includeBasicLands: false, default));
        Assert.Equal("Deck not found", error.Message);
    }

    [Fact]
    public async Task Wanted_cards_with_the_same_name_keep_a_stable_oracle_order()
    {
        Seed("Deck", CollectionKinds.Collection, true,
            ("99999999-9999-9999-9999-999999999992", 1, "main"), ("99999999-9999-9999-9999-999999999991", 1, "main"));

        var wanted = await Service().WantedByDecksAsync(Owner, default);

        Assert.Equal(["99999999-9999-9999-9999-999999999991", "99999999-9999-9999-9999-999999999992"], wanted.Select(w => w.OracleId));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private sealed class WantedComparer : IEqualityComparer<(string, int, string[])>
    {
        public bool Equals((string, int, string[]) x, (string, int, string[]) y) =>
            x.Item1 == y.Item1 && x.Item2 == y.Item2 && x.Item3.SequenceEqual(y.Item3);

        public int GetHashCode((string, int, string[]) obj) => HashCode.Combine(obj.Item1, obj.Item2);
    }

    /// <summary>Answers like a ready catalogue (the token is not read) and cancels the request on the first name.</summary>
    private sealed class CancelOnFirstNameLookup(CancellationTokenSource request) : StubScryfallService, ICardLookup
    {
        public int Calls { get; private set; }

        Task<CardDefinition?> ICardLookup.GetByOracleIdAsync(string oracleId, CancellationToken ct)
        {
            Calls++;
            request.Cancel();
            return Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = "Card" });
        }
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(oracleId switch
            {
                Bolt => new() { OracleId = Bolt, Name = "Lightning Bolt" },
                Vial => new() { OracleId = Vial, Name = "Aether Vial" },
                Ring => new() { OracleId = Ring, Name = "Sol Ring" },
                Forest => new() { OracleId = Forest, Name = "Forest", CardTypes = CardType.Land, Supertypes = ["Basic"] },
                _ => null,
            });
    }
}

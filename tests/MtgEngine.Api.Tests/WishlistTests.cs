using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Adding to the wishlist and reading what the decks still want (#119).</summary>
public sealed class WishlistTests : IDisposable
{
    private const string Bolt = "11111111-1111-1111-1111-111111111111";
    private const string Vial = "22222222-2222-2222-2222-222222222222";
    private const string Ring = "33333333-3333-3333-3333-333333333333";
    private const string Owner = "owner";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;

    public WishlistTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    private WishlistService Service() => new(_db, new Lookup(), new CardHistoryService(_db));

    private Collection Seed(string name, string kind, bool isDeck, params (string Oracle, int Qty, string Board)[] rows)
    {
        var collection = new Collection(Owner, name, isDeck: isDeck) { Kind = kind };
        _db.Collections.Add(collection);
        foreach (var row in rows)
            _db.CollectionCards.Add(new CollectionCard(collection.Id, row.Oracle, null, row.Qty, 0, board: row.Board));
        _db.SaveChanges();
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

        var result = await Service().AddMissingFromDeckAsync(Owner, deck.Id, default);
        var retry = await Service().AddMissingFromDeckAsync(Owner, deck.Id, default);

        // Bolt: 4 needed, 1 owned. Vial: owned in the trade binder. Ring: the wishlist already
        // wants 5, and wanting is not owning, so it still counts as missing but is unchanged.
        // The maybeboard is not part of the deck.
        Assert.Equal(new Dictionary<string, int> { [Bolt] = 3, [Ring] = 5 }, Wishlist());
        Assert.Equal((1, 1), (result.CardsAdded, result.CardsUnchanged));
        Assert.Equal((0, 2), (retry.CardsAdded, retry.CardsUnchanged));
    }

    [Fact]
    public async Task Another_users_deck_or_a_collection_id_is_not_found()
    {
        var binder = Seed("Binder", CollectionKinds.Collection, false, (Bolt, 1, "main"));
        var stranger = new Collection("stranger", "Their deck", isDeck: true);
        _db.Collections.Add(stranger);
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service().AddMissingFromDeckAsync(Owner, stranger.Id, default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service().AddMissingFromDeckAsync(Owner, binder.Id, default));
        Assert.Empty(Wishlist());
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

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private sealed class WantedComparer : IEqualityComparer<(string, int, string[])>
    {
        public bool Equals((string, int, string[]) x, (string, int, string[]) y) =>
            x.Item1 == y.Item1 && x.Item2 == y.Item2 && x.Item3.SequenceEqual(y.Item3);

        public int GetHashCode((string, int, string[]) obj) => HashCode.Combine(obj.Item1, obj.Item2);
    }

    private sealed class Lookup : StubScryfallService
    {
        private static readonly Dictionary<string, string> Names = new()
        {
            [Bolt] = "Lightning Bolt",
            [Vial] = "Aether Vial",
            [Ring] = "Sol Ring",
        };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(Names.TryGetValue(oracleId, out var name)
                ? new CardDefinition { OracleId = oracleId, Name = name }
                : null);
    }
}

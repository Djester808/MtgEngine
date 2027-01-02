using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using Xunit.Abstractions;

namespace MtgEngine.Api.Tests;

/// <summary>A read of one collection or deck costs its own cards, not everybody's (#1301).</summary>
public sealed class OwnCardsReadTests : IDisposable
{
    private const string Owner = "owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly QueryPlanReads _reads;
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _service;
    private readonly Collection _binder, _deck;
    private int _used;

    public OwnCardsReadTests(ITestOutputHelper output)
    {
        _connection.Open();
        _reads = new QueryPlanReads(_connection, output);
        _db = new MtgEngineDbContext(
            new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).AddInterceptors(_reads).Options);
        _db.Database.Migrate();
        _service = new CollectionService(_db, new AiFakes.Cards(), new CardHistoryService(_db));

        _binder = new Collection(Owner, "Binder");
        _deck = new Collection(Owner, "Deck", isDeck: true) { Format = "modern" };
        var foreign = new Collection("stranger", "Binder");
        var foreignDeck = new Collection("stranger", "Deck", isDeck: true) { Format = "modern" };
        _db.AddRange(_binder, _deck, foreign, foreignDeck);
        foreach (var collection in new[] { _binder, _deck, foreign, foreignDeck })
        {
            // Ids run against the oracle ids, so neither insert order nor an index order passes for id order.
            _db.Add(new CollectionCard(collection.Id, "a", quantity: 1) { Id = NextId(9) });
            _db.Add(new CollectionCard(collection.Id, "b", quantity: 2, quantityFoil: 3) { Id = NextId(5) });
            _db.Add(new CollectionCard(collection.Id, "c", quantity: 4, board: "side") { Id = NextId(1) });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
        _reads.Clear();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private Guid NextId(byte first) => new([0, 0, 0, first, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)++_used]);

    private DeckOwnershipService Ownership => new(_db, new AiFakes.Cards());

    private Task<Dictionary<Guid, DeckTallies.Tally>> TalliesAsync() =>
        DeckTallies.LoadAsync(_db, new AiFakes.Cards(), [_deck.Id], default);

    [Theory]
    [InlineData("collection", 1)]
    [InlineData("legality", 1)]
    [InlineData("deck list", 1)]
    [InlineData("tallies", 1)]
    [InlineData("ownership", 3)] // The deck, the owned copies and the other decks, in one transaction.
    public async Task A_read_finds_its_own_cards_by_index_in_as_few_statements_as_before(string read, int statements)
    {
        await (read switch
        {
            "collection" => _service.GetCollectionAsync(_binder.Id, Owner),
            "legality" => _service.GetDeckLegalityAsync(_deck.Id, Owner, default),
            "deck list" => _service.GetUserDecksAsync(Owner),
            "tallies" => TalliesAsync(),
            _ => (Task)Ownership.GetAsync(Owner, _deck.Id, false, default),
        });

        await _reads.AssertOwnCardsAsync(statements);
    }

    [Fact]
    public async Task A_collection_lists_only_its_own_cards_in_id_order()
    {
        var read = (await _service.GetCollectionAsync(_binder.Id, Owner))!;

        Assert.Equal([("c", 4, 0), ("b", 2, 3), ("a", 1, 0)], read.Cards.Select(c => (c.OracleId, c.Quantity, c.QuantityFoil)));
    }

    [Fact]
    public async Task Legality_lists_the_broken_cards_of_each_board_in_row_id_order()
    {
        var cards = new AiFakes.Cards();
        foreach (var id in new[] { "a", "b", "c" })
            cards.ById[id] = new CardDefinition { OracleId = id, Name = id };
        var service = new CollectionService(_db, cards, new CardHistoryService(_db));

        var legality = (await service.GetDeckLegalityAsync(_deck.Id, Owner, default))!;

        Assert.Equal(["b", "a", "c"], legality.Cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task Another_users_collection_is_not_found_and_an_empty_one_has_no_cards()
    {
        var empty = new Collection(Owner, "Empty");
        _db.Add(empty);
        await _db.SaveChangesAsync();

        Assert.Null(await _service.GetCollectionAsync(_binder.Id, "stranger"));
        Assert.Empty((await _service.GetCollectionAsync(empty.Id, Owner))!.Cards);
    }

    [Fact]
    public async Task Decks_count_the_same_copies_in_every_read()
    {
        var listed = Assert.Single(await _service.GetUserDecksAsync(Owner));
        var tally = (await TalliesAsync())[_deck.Id];
        var legality = (await _service.GetDeckLegalityAsync(_deck.Id, Owner, default))!;
        var ownership = await Ownership.GetAsync(Owner, _deck.Id, false, default);

        Assert.Equal((6, 4), (listed.CardCount, listed.SideboardCount));
        Assert.Equal((6, 4), (tally.Main, tally.Side));
        Assert.Equal((6, 4), (legality.CardCount, legality.SideboardCount));
        Assert.Equal((10, 10), (ownership.Totals.Needed, ownership.Totals.Owned));
    }

    [Fact]
    public async Task A_deleted_collection_or_deck_stays_hidden_from_every_read()
    {
        await _db.Collections.Where(c => c.UserId == Owner)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UtcNow));

        Assert.Null(await _service.GetCollectionAsync(_binder.Id, Owner));
        // Most other reads query the rows directly and rely on the cards' own filter.
        Assert.Empty(await _db.CollectionCards.Where(c => c.CollectionId == _binder.Id).ToListAsync());
        Assert.Empty(await _service.GetUserDecksAsync(Owner));
        Assert.Equal(DeckTallies.Empty, (await TalliesAsync())[_deck.Id]);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _service.GetDeckLegalityAsync(_deck.Id, Owner, default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Ownership.GetAsync(Owner, _deck.Id, false, default));
    }
}

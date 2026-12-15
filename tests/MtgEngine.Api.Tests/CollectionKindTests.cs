using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Wishlist and trade-binder collection kinds (#119).</summary>
public sealed class CollectionKindTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly User _user = new() { Username = "Trader", Email = "trader@example.test", PasswordHash = "secret", PublicCollection = true };
    private readonly string _owner;

    public CollectionKindTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Users.Add(_user);
        _db.SaveChanges();
        _owner = _user.Id.ToString();
    }

    private CollectionService Service() => new(_db, new Lookup(), new CardHistoryService(_db));

    private Collection Seed(string name, string kind, params (string, int, int)[] rows)
    {
        var collection = new Collection(_owner, name) { Kind = kind };
        _db.Collections.Add(collection);
        foreach (var (oracle, qty, foil) in rows)
            _db.CollectionCards.Add(new CollectionCard(collection.Id, oracle, $"{oracle}-print", qty, foil, "Private note")
            { PurchasePrice = 42m, PurchaseCurrency = "USD", PriceUsdAtAdd = 9.5m, TagsJson = "[\"Private tag\"]" });
        _db.SaveChanges();
        return collection;
    }

    [Fact]
    public async Task Create_stores_the_requested_kind_and_defaults_to_a_normal_collection()
    {
        var service = Service();
        var wishlist = await service.CreateCollectionAsync(_owner, new CreateCollectionRequest("Wants", Kind: "wishlist"), default);
        var plain = await service.CreateCollectionAsync(_owner, new CreateCollectionRequest("Binder"), default);

        Assert.Equal("wishlist", wishlist.Kind);
        Assert.Equal("collection", plain.Kind);
        var listed = (await service.GetUserCollectionsAsync(_owner, default)).ToDictionary(c => c.Name, c => c.Kind);
        Assert.Equal("wishlist", listed["Wants"]);
        Assert.Equal("collection", listed["Binder"]);
    }

    [Fact]
    public async Task Wishlist_cards_are_wanted_not_owned()
    {
        Seed("Binder", CollectionKinds.Collection, ("owned", 1, 0));
        Seed("Trades", CollectionKinds.Trade, ("traded", 2, 0));
        Seed("Wants", CollectionKinds.Wishlist, ("wanted", 3, 0));

        var owned = await Service().GetOwnedOracleIdsAsync(_owner, default);
        Assert.Equal(["owned", "traded"], owned.Order(StringComparer.Ordinal));

        var printings = await new CollectionOwnershipService(_db).GetAsync(_owner, default);
        Assert.Equal(["owned", "traded"], printings.Select(p => p.OracleId).Order(StringComparer.Ordinal));

        var summary = await new PublicCollectionService(_db, new Lookup()).Summary("trader", default);
        Assert.Equal(3, summary.Copies);
        Assert.Equal(2, summary.UniqueCards);
    }

    [Fact]
    public async Task Shared_trade_list_sums_names_and_counts_across_trade_binders_only()
    {
        Seed("Binder", CollectionKinds.Collection, ("owned", 4, 0));
        Seed("Wants", CollectionKinds.Wishlist, ("wanted", 1, 0));
        Seed("Trades A", CollectionKinds.Trade, ("bolt", 2, 1), ("zero", 0, 0));
        Seed("Trades B", CollectionKinds.Trade, ("bolt", 1, 0), ("aether", 1, 0));

        var list = await new PublicCollectionService(_db, new Lookup()).TradeList("TRADER", default);

        Assert.Equal("Trader", list.Username);
        Assert.Equal(
            [("Aether Vial", 1), ("Lightning Bolt", 4)],
            list.Cards.Select(c => (c.Name, c.Count)));
        Assert.Equal(["aether", "bolt"], list.Cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task Shared_trade_list_carries_no_money_and_nothing_private()
    {
        Seed("Secret trade binder", CollectionKinds.Trade, ("bolt", 2, 1));

        var json = JsonSerializer.Serialize(await new PublicCollectionService(_db, new Lookup()).TradeList("trader", default));

        foreach (var secret in new[] { "rice", "Usd", "usd", "Currency", "Value", "42", "9.5", "Private", "trader@", "Secret trade binder", "-print" })
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        Assert.Contains("Lightning Bolt", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shared_trade_list_is_404_unless_the_owner_shares_their_collection()
    {
        Seed("Trades", CollectionKinds.Trade, ("bolt", 1, 0));
        var service = new PublicCollectionService(_db, new Lookup());

        _user.PublicCollection = false;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList("trader", default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList("nobody", default));

        _user.PublicCollection = true;
        _user.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList("trader", default));
    }

    [Fact]
    public async Task Shared_trade_list_counts_etched_copies_skips_decks_and_names_unknown_cards_plainly()
    {
        var binder = Seed("Trades", CollectionKinds.Trade);
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "bolt", null, 0, 0) { QuantityEtched = 2 });
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "mystery-b", null, 1, 0));
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "mystery-a", null, 1, 0));
        var deck = new Collection(_owner, "Deck marked trade", isDeck: true) { Kind = CollectionKinds.Trade };
        _db.Collections.Add(deck);
        _db.CollectionCards.Add(new CollectionCard(deck.Id, "aether", null, 4, 0));
        await _db.SaveChangesAsync();
        var service = new PublicCollectionService(_db, new Lookup());

        var list = await service.TradeList("trader", default);

        Assert.Equal(
            [("bolt", "Lightning Bolt", 2), ("mystery-a", "Unknown card", 1), ("mystery-b", "Unknown card", 1)],
            list.Cards.Select(c => (c.OracleId, c.Name, c.Count)));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList(new string('t', 65), default));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TradeList("trader", cancelled.Token));
    }

    [Fact]
    public async Task Shared_trade_list_finds_only_the_named_sharing_account()
    {
        Seed("Trades", CollectionKinds.Trade, ("bolt", 1, 0));
        var longName = new User { Username = new string('l', 64), Email = "long@example.test", PasswordHash = "x", PublicCollection = true };
        var quiet = new User { Username = "Quiet", Email = "quiet@example.test", PasswordHash = "x" };
        _db.Users.AddRange(longName, quiet);
        await _db.SaveChangesAsync();
        var service = new PublicCollectionService(_db, new Lookup());

        Assert.Equal(longName.Username, (await service.TradeList(longName.Username, default)).Username);
        var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList("quiet", default));
        Assert.Equal("No public collection.", error.Message);
        var tooLong = await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.TradeList(new string('l', 65), default));
        Assert.Equal("No public collection.", tooLong.Message);
    }

    [Fact]
    public async Task Shared_trade_list_is_capped_and_says_how_many_cards_there_are()
    {
        var binder = Seed("Trades", CollectionKinds.Trade);
        for (var i = 0; i <= PublicCollectionService.MaxTradeCards; i++)
            _db.CollectionCards.Add(new CollectionCard(binder.Id, $"card-{i:D4}", null, 1, 0));
        await _db.SaveChangesAsync();

        var list = await new PublicCollectionService(_db, new Lookup()).TradeList("trader", default);

        Assert.Equal(PublicCollectionService.MaxTradeCards, list.Cards.Length);
        Assert.Equal(PublicCollectionService.MaxTradeCards + 1, list.Total);
        Assert.DoesNotContain(list.Cards, c => c.OracleId == $"card-{PublicCollectionService.MaxTradeCards:D4}");
    }

    [Fact]
    public async Task Etched_only_copies_are_owned()
    {
        var binder = Seed("Binder", CollectionKinds.Collection);
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "owned", "owned-print", 0, 0) { QuantityEtched = 1 });
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "foil", "foil-print", 0, 1));
        _db.CollectionCards.Add(new CollectionCard(binder.Id, "zero", "zero-print", 0, 0));
        await _db.SaveChangesAsync();

        var printings = await new CollectionOwnershipService(_db).GetAsync(_owner, default);
        var summary = await new PublicCollectionService(_db, new Lookup()).Summary("trader", default);

        Assert.Equal(["foil", "owned"], printings.Select(p => p.OracleId).Order(StringComparer.Ordinal));
        Assert.Equal((2, 2), (summary.Copies, summary.UniqueCards));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private sealed class Lookup : StubScryfallService, ICardLookup
    {
        // The trade list reads the local catalogue only; the live lookup answers the same here.
        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct) => GetByOracleIdAsync(oracleId);

        private static readonly Dictionary<string, string> Names = new()
        {
            ["bolt"] = "Lightning Bolt",
            ["aether"] = "Aether Vial",
            ["owned"] = "Owned Card",
            ["traded"] = "Traded Card",
            ["wanted"] = "Wanted Card",
        };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(Names.TryGetValue(oracleId, out var name)
                ? new CardDefinition { OracleId = oracleId, Name = name }
                : null);

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Task.FromResult<CardDefinition?>(null);
    }
}

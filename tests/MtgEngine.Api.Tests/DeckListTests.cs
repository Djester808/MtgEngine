using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>Exercise DeckList, DeckTallies and DeckLegality together through the owner's list.</summary>
[Trait("Scope", "Deck")]
public sealed class DeckListTests
{
    private const string Lead = "00000000-0000-0000-0000-000000000001";
    private const string Partner = "00000000-0000-0000-0000-000000000002";
    private const string Printing = "00000000-0000-0000-0000-000000000003";
    private const string Missing = "00000000-0000-0000-0000-000000000004";
    private const string Free = "00000000-0000-0000-0000-000000000005";

    private sealed class Catalog : StubScryfallService, ICardLookup
    {
        public long CatalogVersion { get; set; }
        public int SideReads { get; set; }
        public string? UnreadableOracleId { get; set; } = Missing;
        public bool Ready { get; set; } = true;
        public bool CanRead { get; private set; }
        public List<string> LiveReads { get; } = [];
        public List<string> LocalPins { get; } = [];

        public Task<bool> WaitReadyAsync(CancellationToken ct)
        {
            CanRead = Ready;
            return Task.FromResult(Ready);
        }

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            LiveReads.Add(oracleId);
            return Oracle(oracleId);
        }

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            LiveReads.Add(scryfallId);
            return Pin(scryfallId);
        }

        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct)
        {
            Assert.True(CanRead);
            return Oracle(oracleId);
        }

        private Task<CardDefinition?> Oracle(string oracleId)
        {
            if (oracleId == Partner)
                SideReads++;
            return Task.FromResult<CardDefinition?>(oracleId == UnreadableOracleId ? null : new CardDefinition
            {
                Name = oracleId == Lead ? "Captain" : "First mate",
                OracleId = oracleId,
                Prices = new CardPrices { Usd = oracleId == Free ? 0m : 1.25m, UsdFoil = 2 },
                Legalities = new Dictionary<string, string> { ["modern"] = CatalogVersion == 0 ? "banned" : "legal" },
            });
        }

        Task<CardDefinition?> ICardLookup.GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct)
        {
            Assert.True(CanRead);
            LocalPins.Add(scryfallId);
            return Pin(scryfallId);
        }

        private static Task<CardDefinition?> Pin(string scryfallId) =>
            Task.FromResult<CardDefinition?>(scryfallId == Printing ? new CardDefinition
            {
                Name = "Captain",
                OracleId = Lead,
                Prices = new CardPrices { Usd = 3, UsdFoil = 5, UsdEtched = 7 },
            } : null);
    }

    private sealed class Commands : DbCommandInterceptor
    {
        public int Reads { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task One_query_includes_prices_and_rule_counts_on_cold_and_warm_lists(int count)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commands = new Commands();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).AddInterceptors(commands).Options;
        var cards = new Catalog();
        await using (var db = new MtgEngineDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            for (var i = 0; i < count; i++)
            {
                var deck = new Collection("owner", $"Deck {i}", isDeck: true) { Format = "modern" };
                deck.Cards.Add(new CollectionCard(deck.Id, Lead, quantity: 5));
                deck.Cards.Add(new CollectionCard(deck.Id, Partner, board: "side"));
                db.Collections.Add(deck);
            }
            await db.SaveChangesAsync();
        }

        foreach (var expectedSideReads in new[] { 1, 0 })
        {
            await using var db = new MtgEngineDbContext(options);
            commands.Reads = cards.SideReads = 0;
            var rows = await ListAsync(db, cards);
            Assert.Equal(count, rows.Length);
            Assert.Equal(1, commands.Reads);
            Assert.Equal(expectedSideReads, cards.SideReads);
            Assert.All(rows, row =>
            {
                Assert.Equal(6.25m, row.GetProperty("priceUsd").GetDecimal());
                // Deck size, main card banned and over four, side card banned.
                Assert.Equal(4, row.GetProperty("brokenRuleCount").GetInt32());
            });
        }
    }

    private static async Task<JsonElement[]> ListAsync(MtgEngineDbContext db, Catalog cards)
    {
        var service = new CollectionService(db, cards, new CardHistoryService(db));
        var rows = await service.GetUserDecksAsync("owner");
        return [.. JsonSerializer.SerializeToElement(rows, JsonSerializerOptions.Web).EnumerateArray()];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_pins_and_commanders_use_only_the_ready_local_catalog_on_both_reads(bool readyAtStartup)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Local", isDeck: true) { Format = "commander", CommanderOracleId = Lead };
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, Missing));
        deck.Cards.Add(new CollectionCard(deck.Id, Partner, Free));
        db.Collections.Add(deck);
        await db.SaveChangesAsync();

        var cards = new Catalog { Ready = readyAtStartup };
        if (!readyAtStartup)
        {
            var cold = Assert.Single(await ListAsync(db, cards));
            Assert.Equal(2, cold.GetProperty("unpricedCount").GetInt32());
            Assert.Equal(JsonValueKind.Null, cold.GetProperty("commanderName").ValueKind);
            Assert.Equal(JsonValueKind.Null, cold.GetProperty("priceUsd").ValueKind);
            Assert.Empty(cards.LiveReads);
            cards.Ready = true;
        }
        for (var read = 0; read < 2; read++)
        {
            cards.LocalPins.Clear();
            var row = Assert.Single(await ListAsync(db, cards));
            Assert.Empty(cards.LiveReads);
            Assert.Equal([Missing, Free], cards.LocalPins.Order(StringComparer.Ordinal));
            Assert.Equal("Captain", row.GetProperty("commanderName").GetString());
            Assert.Equal(2.50m, row.GetProperty("priceUsd").GetDecimal());
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task An_unreadable_sideboard_card_is_rechecked_even_with_zero_copies(int copies)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Modern", isDeck: true) { Format = "modern" };
        deck.Cards.Add(new CollectionCard(deck.Id, Partner, quantity: copies, board: "side"));
        db.Collections.Add(deck);
        await db.SaveChangesAsync();

        var cards = new Catalog { UnreadableOracleId = Partner };
        var first = Assert.Single(await ListAsync(db, cards));
        Assert.Equal(1, first.GetProperty("brokenRuleCount").GetInt32()); // Deck size only.

        cards.UnreadableOracleId = null;
        var second = Assert.Single(await ListAsync(db, cards));
        Assert.Equal(2, second.GetProperty("brokenRuleCount").GetInt32()); // Deck size and banned card.
    }

    [Fact]
    public async Task Only_the_edited_deck_is_rechecked_until_the_catalog_changes()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var cards = new Catalog();
        var a = new Collection("owner", "First", isDeck: true) { Format = "modern", UpdatedAt = DateTime.UnixEpoch };
        var b = new Collection("owner", "Other", isDeck: true) { Format = "modern" };
        var card = new CollectionCard(a.Id, Lead, quantity: 5);
        a.Cards.Add(card);
        b.Cards.Add(new CollectionCard(b.Id, Partner, board: "side"));
        db.Collections.AddRange(a, b);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        async Task<JsonElement> Read(Guid id) =>
            Assert.Single(await ListAsync(db, cards), row => row.GetProperty("id").GetGuid() == id);

        Assert.Equal(3, (await Read(a.Id)).GetProperty("brokenRuleCount").GetInt32());
        Assert.Equal(2, (await Read(b.Id)).GetProperty("brokenRuleCount").GetInt32());
        var service = new CollectionService(db, cards, new CardHistoryService(db));
        Assert.True(await service.RemoveCardFromCollectionAsync(a.Id, card.Id, "owner"));
        var edited = await Read(a.Id);
        Assert.Equal(1, edited.GetProperty("brokenRuleCount").GetInt32());
        Assert.True(edited.GetProperty("updatedAt").GetDateTime() > DateTime.UnixEpoch);
        Assert.Equal(1, cards.SideReads);
        cards.CatalogVersion++;
        Assert.Equal(1, (await Read(b.Id)).GetProperty("brokenRuleCount").GetInt32());
        Assert.Equal(2, cards.SideReads);
    }

    [Fact]
    public async Task Main_prices_use_the_selected_finish_and_never_value_unknown_copies_at_zero()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Pair", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = Lead,
            SecondaryCommanderOracleId = Partner,
        };
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, Printing, 2, 3, board: "commander") { QuantityEtched = 4 });
        deck.Cards.Add(new CollectionCard(deck.Id, Partner, quantity: 1, quantityFoil: 2) { QuantityEtched = 5 });
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, quantity: 9, board: "side"));
        deck.Cards.Add(new CollectionCard(deck.Id, Missing, quantity: 11, board: "maybe"));
        var unknown = new Collection("owner", "Unknown", isDeck: true);
        unknown.Cards.Add(new CollectionCard(unknown.Id, Missing, quantity: 7));
        var lost = new Collection("owner", "Lost printing", isDeck: true);
        lost.Cards.Add(new CollectionCard(lost.Id, Lead, Missing));
        var free = new Collection("owner", "Known zero", isDeck: true);
        free.Cards.Add(new CollectionCard(free.Id, Free));
        db.Collections.AddRange(deck, unknown, lost, free);
        await db.SaveChangesAsync();
        var list = (await ListAsync(db, new Catalog())).ToDictionary(d => d.GetProperty("id").GetGuid());
        var pair = list[deck.Id];
        Assert.Equal("Captain", pair.GetProperty("commanderName").GetString());
        Assert.Equal("First mate", pair.GetProperty("secondaryCommanderName").GetString());
        Assert.Equal(54.25m, pair.GetProperty("priceUsd").GetDecimal());
        Assert.Equal(5, pair.GetProperty("unpricedCount").GetInt32());
        Assert.Equal(17, pair.GetProperty("cardCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, list[unknown.Id].GetProperty("priceUsd").ValueKind);
        Assert.Equal(7, list[unknown.Id].GetProperty("unpricedCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, list[unknown.Id].GetProperty("brokenRuleCount").ValueKind);
        Assert.Equal(1.25m, list[lost.Id].GetProperty("priceUsd").GetDecimal());
        Assert.Equal(0, list[lost.Id].GetProperty("unpricedCount").GetInt32());
        Assert.Equal(0m, list[free.Id].GetProperty("priceUsd").GetDecimal());
        Assert.Equal(0, list[free.Id].GetProperty("unpricedCount").GetInt32());
    }
}

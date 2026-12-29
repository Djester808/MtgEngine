using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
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
    private const string Plains = "00000000-0000-0000-0000-000000000006";
    private const string Other = "00000000-0000-0000-0000-000000000007";

    private const string Art = "https://cards.scryfall.io/art_crop/front/";
    private const string Normal = "https://cards.scryfall.io/normal/front/mate.jpg";

    private sealed class Catalog : StubScryfallService, ICardLookup
    {
        public Dictionary<string, CardDefinition> Definitions { get; } = [];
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
            if (Definitions.TryGetValue(oracleId, out var definition))
                return Task.FromResult<CardDefinition?>(definition);
            if (oracleId == Plains)
                return Task.FromResult<CardDefinition?>(new CardDefinition
                {
                    Name = "Plains",
                    OracleId = Plains,
                    CardTypes = CardType.Land,
                    Supertypes = ["Basic"],
                    Legalities = new Dictionary<string, string> { ["modern"] = "legal", ["oathbreaker"] = "legal" },
                });
            if (oracleId == Partner)
                SideReads++;
            return Task.FromResult<CardDefinition?>(oracleId == UnreadableOracleId ? null : new CardDefinition
            {
                Name = oracleId == Lead ? "Captain" : "First mate",
                OracleId = oracleId,
                ImageUriArtCrop = Art + oracleId,
                ImageUriNormal = "https://cards.scryfall.io/normal/front/" + oracleId,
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
                ImageUriArtCrop = Art + Printing,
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
    [InlineData(30)]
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
                Assert.Equal(Art + Lead, row.GetProperty("autoCoverUri").GetString());
                Assert.Equal(6.25m, row.GetProperty("priceUsd").GetDecimal());
                // Deck size, main card banned and over four, side card banned.
                Assert.Equal(4, row.GetProperty("brokenRuleCount").GetInt32());
            });
        }
    }

    private static async Task<JsonElement[]> ListAsync(
        MtgEngineDbContext db,
        Catalog cards,
        string host = ScryfallImageOptions.DefaultHost)
    {
        var images = Options.Create(new ScryfallImageOptions { ImageHost = host });
        var service = new CollectionService(db, cards, new CardHistoryService(db), images);
        var rows = await service.GetUserDecksAsync("owner");
        return [.. JsonSerializer.SerializeToElement(rows, JsonSerializerOptions.Web).EnumerateArray()];
    }

    private static async Task AssertCoverAsync(
        Collection deck,
        string? expected,
        Catalog? cards = null,
        string host = ScryfallImageOptions.DefaultHost)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var stranger = new Collection("other", deck.Name, isDeck: true) { CommanderOracleId = Lead };
        stranger.Cards.Add(new CollectionCard(stranger.Id, Lead, Printing));
        db.Collections.AddRange(stranger, deck);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        cards ??= new Catalog();
        var row = Assert.Single(await ListAsync(db, cards, host));
        Assert.Equal(deck.Id, row.GetProperty("id").GetGuid());
        Assert.Equal(deck.CoverUri, row.GetProperty("coverUri").GetString());
        Assert.Equal(expected, row.GetProperty("autoCoverUri").GetString());
        Assert.Empty(cards.LiveReads);
        Assert.Equal(deck.CoverUri, await db.Collections.Where(d => d.Id == deck.Id).Select(d => d.CoverUri).SingleAsync());
    }

    [Theory]
    [InlineData(Lead, null, Printing)]
    [InlineData(Lead, Partner, Printing)]
    [InlineData(Partner, Lead, Partner)]
    [InlineData(null, Lead, Printing)]
    [InlineData(Missing, Lead, Printing)]
    public async Task Commanders_take_priority_in_order_using_their_own_printing(string? primary, string? secondary, string expected)
    {
        var deck = new Collection("owner", "Pair", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = primary,
            SecondaryCommanderOracleId = secondary,
        };
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, Printing, board: "commander"));
        deck.Cards.Add(new CollectionCard(deck.Id, Partner));
        var cards = new Catalog();
        cards.Definitions[Other] = Picture(Other, "Treasure", 100);
        deck.Cards.Add(new CollectionCard(deck.Id, Other));
        await AssertCoverAsync(deck, Art + expected, cards);
    }

    [Fact]
    public async Task Commander_without_a_row_uses_the_default_and_never_another_owners_pin()
    {
        var deck = new Collection("owner", "Solo", isDeck: true) { Format = "commander", CommanderOracleId = Lead };
        deck.Cards.Add(new CollectionCard(deck.Id, Partner));
        var cards = new Catalog();
        await AssertCoverAsync(deck, Art + Lead, cards);
        Assert.Empty(cards.LocalPins);
    }

    [Fact]
    public async Task Chosen_cover_suppresses_the_fallback_and_leaves_unused_printings_unread()
    {
        var deck = new Collection("owner", "Chosen", isDeck: true, coverUri: Art + Other);
        deck.Cards.Add(new CollectionCard(deck.Id, Partner));
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, Printing, board: "side"));
        var cards = new Catalog();
        await AssertCoverAsync(deck, null, cards);
        Assert.Empty(cards.LocalPins);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("maybe")]
    [InlineData("side")]
    public async Task No_main_cards_or_commanders_means_no_cover(string? board)
    {
        var deck = new Collection("owner", "Empty", isDeck: true) { Format = "modern" };
        if (board is not null)
            deck.Cards.Add(new CollectionCard(deck.Id, Lead, Printing, board: board));
        await AssertCoverAsync(deck, null);
    }

    private static CardDefinition Picture(string id, string name, decimal? price = null, bool land = false) => new()
    {
        OracleId = id,
        Name = name,
        CardTypes = land ? CardType.Land : CardType.Creature,
        Prices = new CardPrices { Usd = price },
        ImageUriArtCrop = Art + id,
    };

    [Theory]
    [InlineData(1, 0, 0, Partner)] // $3 loses to $4 even though the unheld finishes cost more.
    [InlineData(1, 1, 0, Printing)] // $5 beats ten $4 copies.
    [InlineData(0, 0, 1, Printing)] // $7 etched.
    public async Task Dearest_nonland_uses_held_unit_prices_on_the_pinned_printing(int normal, int foil, int etched, string expected)
    {
        var deck = new Collection("owner", "Prices", isDeck: true);
        deck.Cards.Add(new CollectionCard(deck.Id, Lead, Printing, normal, foil) { QuantityEtched = etched });
        deck.Cards.Add(new CollectionCard(deck.Id, Partner, quantity: 10, quantityFoil: 1));
        deck.Cards.Add(new CollectionCard(deck.Id, Plains));
        var cards = new Catalog();
        cards.Definitions[Partner] = new CardDefinition
        {
            OracleId = Partner,
            Name = "First mate",
            Prices = new CardPrices { Usd = 4, UsdFoil = 1 },
            ImageUriArtCrop = Art + Partner,
        };
        cards.Definitions[Plains] = Picture(Plains, "Plains", 100, land: true);
        await AssertCoverAsync(deck, Art + expected, cards);
    }

    [Theory]
    [InlineData("Zulu", 5, 5, false)]
    [InlineData("Zulu", null, null, false)]
    [InlineData("Aardvark", null, 0, false)]
    [InlineData("Zulu", 5, 5, true)]
    [InlineData("Zulu", 50, 1, true, Lead)] // A land-only deck takes its dearest land.
    public async Task Cards_and_lands_choose_by_price_then_name_then_oracle_id(
        string name, int? first, int? second, bool lands, string expected = Partner)
    {
        var deck = new Collection("owner", "Order", isDeck: true);
        var cards = new Catalog();
        cards.Definitions[Lead] = Picture(Lead, name, first, lands);
        cards.Definitions[Other] = Picture(Other, "Alpha", second, lands);
        cards.Definitions[Partner] = Picture(Partner, "Alpha", second, lands);
        foreach (var id in new[] { Lead, Other, Partner })
            deck.Cards.Add(new CollectionCard(deck.Id, id));
        await AssertCoverAsync(deck, Art + expected, cards);
    }

    [Theory]
    [InlineData(null, Normal)]
    [InlineData(Free, Art + Free)]
    public async Task Missing_art_skips_to_the_partner_or_next_illustrated_main_card(string? secondary, string expected)
    {
        var deck = new Collection("owner", "Faces", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = Lead,
            SecondaryCommanderOracleId = secondary,
        };
        deck.Cards.Add(new CollectionCard(deck.Id, Lead));
        deck.Cards.Add(new CollectionCard(deck.Id, Other));
        deck.Cards.Add(new CollectionCard(deck.Id, Partner));
        var cards = new Catalog();
        cards.Definitions[Lead] = new CardDefinition { OracleId = Lead, Name = "Captain" };
        cards.Definitions[Other] = new CardDefinition
        {
            OracleId = Other,
            Name = "Treasure",
            Prices = new CardPrices { Usd = 100 },
        };
        cards.Definitions[Partner] = new CardDefinition
        {
            OracleId = Partner,
            Name = "First mate",
            ImageUriNormal = Normal,
            ImageUriNormalBack = "https://cards.scryfall.io/normal/back/mate.jpg",
        };
        await AssertCoverAsync(deck, expected, cards);
    }

    [Fact]
    public async Task Both_image_sizes_must_pass_the_configured_cover_check()
    {
        const string safe = "https://images.example/normal/front/mate.jpg";
        var deck = new Collection("owner", "Host", isDeck: true) { Format = "commander", CommanderOracleId = Lead };
        deck.Cards.Add(new CollectionCard(deck.Id, Lead));
        deck.Cards.Add(new CollectionCard(deck.Id, Partner));
        var cards = new Catalog();
        cards.Definitions[Partner] = new CardDefinition
        {
            OracleId = Partner,
            Name = "First mate",
            ImageUriArtCrop = "https://images.example:443/art_crop/front/mate.jpg",
            ImageUriNormal = safe,
        };
        await AssertCoverAsync(deck, safe, cards, "images.example");
    }

    [Theory]
    [InlineData("oathbreaker", Plains, 1, 0, false)]
    [InlineData("modern", Plains, 60, 0, true)]
    [InlineData("modern", Lead, 5, 3, true)] // Too small, banned and over four copies.
    [InlineData("modern", null, 0, 1, true)]
    public async Task Cold_and_cached_lists_match_detail_even_when_zero_issues_is_only_a_partial_check(
        string format, string? oracleId, int copies, int broken, bool complete)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Deck", isDeck: true) { Format = format };
        if (oracleId is not null)
            deck.Cards.Add(new CollectionCard(deck.Id, oracleId, quantity: copies));
        db.Collections.Add(deck);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var cards = new Catalog();
        await AssertVerdictAsync(db, cards, deck.Id, broken, complete, 0);
        await AssertVerdictAsync(db, cards, deck.Id, broken, complete, 0);
    }

    [Fact]
    public async Task Unread_copies_include_every_finish_in_main_and_side_but_not_maybe_and_are_retried()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Modern", isDeck: true) { Format = "modern" };
        deck.Cards.Add(new CollectionCard(deck.Id, Plains, quantity: 57));
        deck.Cards.Add(new CollectionCard(deck.Id, Missing, quantity: 1, quantityFoil: 2));
        deck.Cards.Add(new CollectionCard(deck.Id, Missing, quantity: 0, board: "side") { QuantityEtched = 4 });
        deck.Cards.Add(new CollectionCard(deck.Id, Missing, quantity: 8, board: "maybe"));
        db.Collections.Add(deck);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var cards = new Catalog();
        await AssertVerdictAsync(db, cards, deck.Id, broken: 0, complete: false, unread: 7);
        cards.UnreadableOracleId = null;
        await AssertVerdictAsync(db, cards, deck.Id, broken: 2, complete: true, unread: 0);
    }

    private static async Task AssertVerdictAsync(MtgEngineDbContext db, Catalog cards, Guid id, int broken, bool complete, int unread)
    {
        var row = Assert.Single(await ListAsync(db, cards));
        var service = new CollectionService(db, cards, new CardHistoryService(db));
        var verdict = (await service.GetDeckAsync(id, "owner"))!.Legality!;
        Assert.Equal(broken, verdict.Issues.Length + verdict.Cards.Sum(card => card.Issues.Length));
        Assert.Equal(complete, verdict.IsComplete);
        Assert.Equal(unread, verdict.UnreadCopies);
        Assert.Equal(broken, row.GetProperty("brokenRuleCount").GetInt32());
        Assert.Equal(complete, row.GetProperty("legalityComplete").GetBoolean());
        Assert.Equal(unread, row.GetProperty("unreadCopies").GetInt32());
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
            Assert.Equal(JsonValueKind.Null, cold.GetProperty("autoCoverUri").ValueKind);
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
            Assert.Equal(Art + Lead, row.GetProperty("autoCoverUri").GetString());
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
        Assert.False(list[unknown.Id].GetProperty("legalityComplete").GetBoolean());
        Assert.Equal(0, list[unknown.Id].GetProperty("unreadCopies").GetInt32());
        Assert.Equal(1.25m, list[lost.Id].GetProperty("priceUsd").GetDecimal());
        Assert.Equal(0, list[lost.Id].GetProperty("unpricedCount").GetInt32());
        Assert.Equal(0m, list[free.Id].GetProperty("priceUsd").GetDecimal());
        Assert.Equal(0, list[free.Id].GetProperty("unpricedCount").GetInt32());
    }
}

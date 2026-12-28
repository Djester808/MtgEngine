using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class DeckOwnershipEndpointTests : IDisposable
{
    private const string A = "00000000-0000-0000-0000-000000000001";
    private const string B = "00000000-0000-0000-0000-000000000002";
    private const string C = "00000000-0000-0000-0000-000000000003";
    private const string P = "10000000-0000-0000-0000-000000000001";
    private const string Q = "10000000-0000-0000-0000-000000000002";
    private const string R = "10000000-0000-0000-0000-000000000003";
    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly Catalogue _cards = new();
    private readonly Commands _commands = new();

    public DeckOwnershipEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<MtgEngineDbContext>(o => o.AddInterceptors(_commands));
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_cards);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private sealed class Commands : DbCommandInterceptor
    {
        public int Count { get; set; }
        public List<(DbTransaction Transaction, int Reads, bool Insert)> SnapshotReads { get; } = [];

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
        {
            Count++;
            return result;
        }

        public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.Transaction is { } transaction)
                SnapshotReads.Add((transaction, eventData.ReadCount, command.CommandText.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)));
            return result;
        }
    }

    private sealed class Catalogue : StubScryfallService, ICardLookup
    {
        private readonly Dictionary<string, CardDefinition> _entries = [];
        public List<string> Requests { get; } = [];

        public void Add(string id, string name, decimal? usd = null, decimal? foil = null, decimal? etched = null,
            string? pin = null, string set = "abc", string number = "7", bool land = false, bool basic = false) =>
            _entries[pin ?? id] = new CardDefinition
            {
                OracleId = id,
                Name = name,
                SetCode = set,
                CollectorNumber = number,
                CardTypes = land ? CardType.Land : CardType.Creature,
                Supertypes = basic ? ["Snow", "bAsIc"] : [],
                Prices = new() { Usd = usd, UsdFoil = foil, UsdEtched = etched },
            };

        private Task<CardDefinition?> Find(string id)
        {
            Requests.Add(id);
            return Task.FromResult<CardDefinition?>(_entries.GetValueOrDefault(id));
        }

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) => Find(oracleId);
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Find(scryfallId);
        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct) => Find(oracleId);
        Task<CardDefinition?> ICardLookup.GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct) => Find(scryfallId);
    }

    private async Task<Collection> DeckAsync()
    {
        var user = await _api.AddUserAsync("owner");
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Collection(user.Id.ToString(), "Burn", isDeck: true);
    }

    private static void Add(Collection holder, string id, int normal = 1, int foil = 0, int etched = 0,
        string? pin = null, string board = "main", StorageLocation? box = null, string language = "en") =>
        holder.Cards.Add(new CollectionCard(holder.Id, id, pin, normal, foil, board: board)
        {
            QuantityEtched = etched,
            StorageLocationId = box?.Id,
            Language = language,
        });

    private Task SaveAsync(params object[] entities) => _api.WithDbAsync(db =>
    {
        db.AddRange(entities);
        return db.SaveChangesAsync();
    });

    private static string Path(Guid id) => $"/api/decks/{id}/ownership";

    private Task<JsonElement> ReadAsync(Collection deck, string query = "") =>
        _http.GetFromJsonAsync<JsonElement>(Path(deck.Id) + query);

    private async Task<JsonElement> CardAsync(Collection deck, string query = "") =>
        Assert.Single((await ReadAsync(deck, query)).GetProperty("cards").EnumerateArray());

    private static void EqualJson(object expected, JsonElement actual)
    {
        var json = JsonSerializer.SerializeToElement(expected);
        Assert.True(JsonElement.DeepEquals(json, actual), $"Expected {json}, got {actual}");
    }

    private static object Missing(string? pin, string finish, int copies, decimal? price, string? set = "abc", string? number = "7") =>
        new { scryfallId = pin, setCode = set, collectorNumber = number, finish, copies, priceUsd = price };

    [Fact]
    public async Task List_and_ownership_price_a_missing_pin_at_the_default_printings_finish_prices()
    {
        var deck = await DeckAsync();
        _cards.Add(A, "Bolt", 1.25m, foil: 3);
        // Only Main so ownership (Main plus Side) and the list total the same copies.
        Add(deck, A, 2, foil: 1, pin: P);
        await SaveAsync(deck);

        var listed = Assert.Single((await _http.GetFromJsonAsync<JsonElement>("/api/decks")).EnumerateArray());
        var totals = (await ReadAsync(deck)).GetProperty("totals");
        Assert.Equal(deck.Id, listed.GetProperty("id").GetGuid());
        Assert.Equal(5.50m, totals.GetProperty("priceUsd").GetDecimal());
        Assert.Equal(totals.GetProperty("priceUsd").GetDecimal(), listed.GetProperty("priceUsd").GetDecimal());
    }

    [Fact]
    public async Task Four_pinned_copies_and_three_owned_leave_one_at_the_deck_printings_price()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Binder");
        _cards.Add(A, "Bolt", 99);
        _cards.Add(A, "Bolt", 2.35m, pin: P, set: "lea", number: "161");
        Add(deck, A, 4, pin: P);
        Add(binder, A, 3, pin: P);
        await SaveAsync(deck, binder);

        var result = await ReadAsync(deck);
        Assert.Equal(deck.Id, result.GetProperty("deckId").GetGuid());
        EqualJson(new
        {
            oracleId = A,
            name = "Bolt",
            needed = 4,
            maybe = 0,
            owned = 3,
            assumed = 0,
            missing = 1,
            exactPrintingOwned = false,
            priceUsd = 9.40m,
            missingPriceUsd = 2.35m,
            unpricedCopies = 0,
            unpricedMissingCopies = 0,
            missingCopies = new[] { Missing(P, "nonfoil", 1, 2.35m, "lea", "161") },
            locations = new[] { Location(binder, null, 3) },
            otherDecks = Array.Empty<object>(),
        }, Assert.Single(result.GetProperty("cards").EnumerateArray()));
    }

    private static object Location(Collection collection, StorageLocation? box, int copies) =>
        new { collectionId = collection.Id, collectionName = collection.Name, storageLocationId = box?.Id, storageLocationName = box?.Name, copies };

    [Fact]
    public async Task Locations_with_the_same_names_are_ordered_by_box_id()
    {
        var deck = await DeckAsync();
        var high = new StorageLocation { Id = Guid.Parse(Q), UserId = deck.UserId, Name = "Ärger" };
        var low = new StorageLocation { Id = Guid.Parse(P), UserId = deck.UserId, Name = "ärger" };
        var binder = new Collection(deck.UserId, "Binder");
        Add(deck, A);
        Add(binder, A, 1, box: high);
        Add(binder, A, 2, pin: P, box: low);
        await SaveAsync(deck, high, low, binder);

        EqualJson(new[] { Location(binder, low, 2), Location(binder, high, 1) }, (await CardAsync(deck)).GetProperty("locations"));
    }

    [Fact]
    public async Task Locations_group_by_collection_and_box_and_other_decks_never_consume_inventory()
    {
        var deck = await DeckAsync();
        var first = new StorageLocation { UserId = deck.UserId, Name = "alpha" };
        var last = new StorageLocation { UserId = deck.UserId, Name = "Zulu" };
        var binder = new Collection(deck.UserId, "binder");
        var later = new Collection(deck.UserId, "Shelf") { Id = Guid.Parse(Q) };
        var earlier = new Collection(deck.UserId, "Shelf") { Id = Guid.Parse(P) };
        var other = new Collection(deck.UserId, "Other", isDeck: true);
        Add(deck, A, 16);
        Add(other, A, 2);
        Add(other, A, 0, 3, board: "side");
        Add(other, A, 0, 0, 4, board: "commander");
        Add(other, A, 12, board: "maybe");
        Add(binder, A, 4, box: last);
        Add(binder, A, 0, 2, pin: P, box: first);
        Add(binder, A, 0, 0, 1, pin: P, box: first, language: "ja");
        Add(later, A, 5, board: "maybe");
        Add(earlier, A, 3, board: "side");
        await SaveAsync(deck, first, last, binder, later, earlier, other);

        var card = await CardAsync(deck);
        Assert.Equal(15, card.GetProperty("owned").GetInt32());
        Assert.Equal(1, card.GetProperty("missing").GetInt32());
        EqualJson(new[] { Location(binder, first, 3), Location(binder, last, 4), Location(earlier, null, 3), Location(later, null, 5) },
            card.GetProperty("locations"));
        EqualJson(new[] { new { deckId = other.Id, name = "Other", copies = 9 } }, card.GetProperty("otherDecks"));
    }

    [Fact]
    public async Task A_foreign_storage_reference_never_discloses_the_box_or_hides_the_owned_copies()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        var box = new StorageLocation { UserId = (await _api.AddUserAsync("other")).Id.ToString(), Name = "Private" };
        Add(deck, A);
        Add(binder, A, 2, box: box);
        await SaveAsync(deck, binder, box);

        EqualJson(new[] { Location(binder, null, 2) }, (await CardAsync(deck)).GetProperty("locations"));
    }

    [Fact]
    public async Task Trade_counts_but_wanted_deleted_foreign_and_zero_rows_are_absent()
    {
        var deck = await DeckAsync();
        var stranger = (await _api.AddUserAsync("other")).Id.ToString();
        var trade = new Collection(deck.UserId, "Trade") { Kind = CollectionKinds.Trade };
        Collection[] excluded =
        [
            new(deck.UserId, "Wish") { Kind = CollectionKinds.Wishlist },
            new(deck.UserId, "Gone") { DeletedAt = DateTime.UtcNow },
            new(deck.UserId, "Gone deck", isDeck: true) { DeletedAt = DateTime.UtcNow },
            new(stranger, "Private"),
            new(stranger, "Private deck", isDeck: true),
        ];
        foreach (var holder in excluded)
            Add(holder, A, 11);
        var empty = new Collection(deck.UserId, "Empty");
        var maybe = new Collection(deck.UserId, "Candidates", isDeck: true);
        Add(maybe, A, 0);
        Add(maybe, A, 7, board: "maybe");
        Add(empty, A, 0);
        Add(deck, A);
        Add(deck, B, 0);
        Add(trade, A, 0, 2, 3);
        Add(trade, C, 10);
        await SaveAsync([deck, trade, empty, maybe, .. excluded]);

        var card = await CardAsync(deck);
        Assert.Equal(5, card.GetProperty("owned").GetInt32());
        Assert.Equal(0, card.GetProperty("missing").GetInt32());
        EqualJson(new[] { Location(trade, null, 5) }, card.GetProperty("locations"));
        Assert.Empty(card.GetProperty("otherDecks").EnumerateArray());
    }

    [Fact]
    public async Task Other_decks_sort_by_name_then_id_and_keep_separate_counts()
    {
        var deck = await DeckAsync();
        var z = new Collection(deck.UserId, "Zulu", isDeck: true) { Id = Guid.Parse(P) };
        var y = new Collection(deck.UserId, "alpha", isDeck: true) { Id = Guid.Parse(R) };
        var x = new Collection(deck.UserId, "alpha", isDeck: true) { Id = Guid.Parse(Q) };
        Add(deck, A);
        Add(x, A, 1);
        Add(y, A, 2);
        Add(z, A, 3);
        await SaveAsync(deck, z, y, x);

        var card = await CardAsync(deck);
        EqualJson(new[]
        {
            new { deckId = x.Id, name = x.Name, copies = 1 },
            new { deckId = y.Id, name = y.Name, copies = 2 },
            new { deckId = z.Id, name = z.Name, copies = 3 },
        }, card.GetProperty("otherDecks"));
    }

    [Fact]
    public async Task Main_side_and_seeded_commander_share_one_demand_and_one_lookup_per_selection()
    {
        var deck = await DeckAsync();
        deck.CommanderOracleId = A;
        _cards.Add(A, "Bolt", 1, 2, 5, pin: P);
        _cards.Add(A, "Bolt", 3, pin: Q);
        _cards.Add(B, "Candidate", 8, pin: R);
        Add(deck, A, 1, 2, pin: P);
        Add(deck, A, 1, 0, 3, pin: P, board: "side");
        Add(deck, A, 2, pin: Q, board: "commander");
        Add(deck, A, 4, 1, 1, pin: P, board: "maybe");
        Add(deck, B, 3, pin: R, board: "maybe");
        await SaveAsync(deck);

        var cards = (await ReadAsync(deck)).GetProperty("cards");
        Assert.Equal(2, cards.GetArrayLength());
        Assert.Equal(9, cards[0].GetProperty("needed").GetInt32());
        Assert.Equal(6, cards[0].GetProperty("maybe").GetInt32());
        Assert.Equal(27m, cards[0].GetProperty("priceUsd").GetDecimal());
        EqualJson(new[]
        {
            Missing(P, "etched", 3, 5), Missing(P, "foil", 2, 2), Missing(P, "nonfoil", 2, 1), Missing(Q, "nonfoil", 2, 3),
        }, cards[0].GetProperty("missingCopies"));
        Assert.Equal("Candidate", cards[1].GetProperty("name").GetString());
        Assert.Equal(3, cards[1].GetProperty("maybe").GetInt32());
        Assert.Equal(0, cards[1].GetProperty("needed").GetInt32());
        Assert.Equal(0, cards[1].GetProperty("missing").GetInt32());
        Assert.Equal(0m, cards[1].GetProperty("priceUsd").GetDecimal());
        Assert.Equal(JsonValueKind.Null, cards[1].GetProperty("exactPrintingOwned").ValueKind);
        Assert.Empty(cards[1].GetProperty("missingCopies").EnumerateArray());
        Assert.Equal([P, Q, R], _cards.Requests.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_unresolved_card_counts_as_unpriced_in_both_sums()
    {
        var deck = await DeckAsync();
        Add(deck, A, 2);
        await SaveAsync(deck);

        var result = await ReadAsync(deck);
        var card = Assert.Single(result.GetProperty("cards").EnumerateArray());
        Assert.Equal("Unknown card", card.GetProperty("name").GetString());
        EqualJson(new[] { Missing(null, "nonfoil", 2, null, null, null) }, card.GetProperty("missingCopies"));
        var totals = result.GetProperty("totals");
        foreach (var row in new[] { card, totals })
        {
            Assert.Equal(JsonValueKind.Null, row.GetProperty("priceUsd").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("missingPriceUsd").ValueKind);
            Assert.Equal(2, row.GetProperty("unpricedCopies").GetInt32());
            Assert.Equal(2, row.GetProperty("unpricedMissingCopies").GetInt32());
        }
        EqualJson(new[] { "Unknown card" }, totals.GetProperty("unpricedCards"));
    }

    [Fact]
    public async Task Totals_sum_all_rows_and_list_partly_and_wholly_unpriced_cards_in_card_order()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "alpha", 2.25m);
        _cards.Add(B, "Alpha", 3, land: true, basic: true);
        _cards.Add(C, "Zulu");
        Add(deck, C, 3);
        Add(deck, B, 4);
        Add(deck, A, 2, 3);
        Add(deck, A, 2, board: "maybe");
        Add(deck, C, 1, board: "maybe");
        Add(binder, B, 1);
        Add(binder, A, 2);
        await SaveAsync(deck, binder);

        var result = await ReadAsync(deck);
        var cards = result.GetProperty("cards");
        Assert.Equal([A, B, C], cards.EnumerateArray().Select(c => c.GetProperty("oracleId").GetString()));
        var mix = cards[0];
        Assert.Equal(3, mix.GetProperty("unpricedCopies").GetInt32());
        Assert.Equal(1, mix.GetProperty("unpricedMissingCopies").GetInt32());
        Assert.Equal(4.50m, mix.GetProperty("priceUsd").GetDecimal());
        Assert.Equal(4.50m, mix.GetProperty("missingPriceUsd").GetDecimal());
        EqualJson(new[] { Missing(null, "foil", 1, null), Missing(null, "nonfoil", 2, 2.25m) }, mix.GetProperty("missingCopies"));
        EqualJson(new
        {
            needed = 12,
            maybe = 3,
            owned = 3,
            assumed = 3,
            missing = 6,
            priceUsd = 16.50m,
            missingPriceUsd = 4.50m,
            unpricedCopies = 6,
            unpricedMissingCopies = 4,
            unpricedCards = new[] { "alpha", "Zulu" },
        }, result.GetProperty("totals"));
    }

    [Fact]
    public async Task A_priced_deck_can_have_only_unpriced_purchases_after_exact_matches()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "Bolt", 2, pin: P);
        Add(deck, A, 1, 2, pin: P);
        Add(binder, A, 1, pin: P);
        await SaveAsync(deck, binder);

        var result = await ReadAsync(deck);
        var card = Assert.Single(result.GetProperty("cards").EnumerateArray());
        EqualJson(new[] { Missing(P, "foil", 2, null) }, card.GetProperty("missingCopies"));
        foreach (var row in new[] { card, result.GetProperty("totals") })
        {
            Assert.Equal(2m, row.GetProperty("priceUsd").GetDecimal());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("missingPriceUsd").ValueKind);
            Assert.Equal(2, row.GetProperty("unpricedMissingCopies").GetInt32());
        }
    }

    [Fact]
    public async Task Surplus_exact_copies_cover_other_printings_and_both_short_cards_contribute_to_cost()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "Bolt", 2, pin: P);
        _cards.Add(A, "Bolt", 7);
        _cards.Add(B, "Ring", 3);
        Add(deck, A, 1, pin: P);
        Add(deck, A, 3);
        Add(deck, B, 2);
        Add(binder, A, 2, pin: P);
        await SaveAsync(deck, binder);

        var result = await ReadAsync(deck);
        var bolt = result.GetProperty("cards")[0];
        Assert.True(bolt.GetProperty("exactPrintingOwned").GetBoolean());
        EqualJson(new[] { Missing(null, "nonfoil", 2, 7) }, bolt.GetProperty("missingCopies"));
        Assert.Equal(14m, bolt.GetProperty("missingPriceUsd").GetDecimal());
        var totals = result.GetProperty("totals");
        Assert.Equal(29m, totals.GetProperty("priceUsd").GetDecimal());
        Assert.Equal(20m, totals.GetProperty("missingPriceUsd").GetDecimal());
    }

    [Fact]
    public async Task Exactly_enough_copies_of_an_unpriced_card_cost_zero_to_complete()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        Add(deck, A, 2, pin: P);
        Add(binder, A, 0, 2, pin: P);
        await SaveAsync(deck, binder);

        var result = await ReadAsync(deck);
        var card = Assert.Single(result.GetProperty("cards").EnumerateArray());
        Assert.True(card.GetProperty("exactPrintingOwned").GetBoolean());
        Assert.Empty(card.GetProperty("missingCopies").EnumerateArray());
        foreach (var row in new[] { card, result.GetProperty("totals") })
        {
            Assert.Equal(0, row.GetProperty("missing").GetInt32());
            Assert.Equal(0, row.GetProperty("unpricedMissingCopies").GetInt32());
            Assert.Equal(0m, row.GetProperty("missingPriceUsd").GetDecimal());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("priceUsd").ValueKind);
        }
    }

    [Fact]
    public async Task Unpinned_copies_keep_a_null_pin_but_use_the_default_set_number_and_finish_prices()
    {
        var deck = await DeckAsync();
        _cards.Add(A, "Default", 1.25m, 4.75m, 6.50m, set: "def", number: "23a");
        Add(deck, A, 0, 2);
        Add(deck, A, 0, 0, 1, board: "side");
        await SaveAsync(deck);

        var card = await CardAsync(deck);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("exactPrintingOwned").ValueKind);
        Assert.Equal(16m, card.GetProperty("priceUsd").GetDecimal());
        EqualJson(new[] { Missing(null, "etched", 1, 6.50m, "def", "23a"), Missing(null, "foil", 2, 4.75m, "def", "23a") },
            card.GetProperty("missingCopies"));
        Assert.Equal([A], _cards.Requests);
    }

    [Fact]
    public async Task Unavailable_pin_falls_back_to_the_default_printing_without_erasing_the_request()
    {
        var deck = await DeckAsync();
        _cards.Add(A, "Bolt", 1);
        Add(deck, A, pin: P);
        await SaveAsync(deck);

        EqualJson(new[] { Missing(P, "nonfoil", 1, 1) }, (await CardAsync(deck)).GetProperty("missingCopies"));
        Assert.Equal([P, A], _cards.Requests);
    }

    [Fact]
    public async Task A_printing_that_cannot_be_resolved_does_not_erase_the_cards_name()
    {
        var deck = await DeckAsync();
        _cards.Add(A, "Bolt", 1, pin: P);
        Add(deck, A, pin: P);
        Add(deck, A, pin: Q);
        await SaveAsync(deck);

        Assert.Equal("Bolt", (await CardAsync(deck)).GetProperty("name").GetString());
        Assert.Equal([P, Q, A], _cards.Requests);
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(1, 5)]
    [InlineData(2, 4)]
    [InlineData(3, 3)]
    public async Task Match_pinned_finish_once_then_cover_unpriced_then_dearest_then_cheapest(int spare, int missing)
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "Bolt", 1, 9, pin: P, set: "zzz");
        _cards.Add(A, "Bolt", 2, pin: Q, number: "8");
        _cards.Add(A, "Bolt", pin: R, number: "9");
        Add(deck, A, 2, 2, pin: P);
        Add(deck, A, 2, pin: Q);
        Add(deck, A, 1, pin: R);
        Add(binder, A, 1, pin: P);
        Add(binder, A, 0, 0, spare, pin: Q);
        await SaveAsync(deck, binder);

        var card = await CardAsync(deck);
        Assert.Equal(missing, card.GetProperty("missing").GetInt32());
        Assert.Equal(1 + spare, card.GetProperty("owned").GetInt32());
        Assert.Equal(23m - 9m * Math.Max(0, spare - 1), card.GetProperty("missingPriceUsd").GetDecimal());
        var expected = new List<object> { Missing(Q, "nonfoil", 2, 2, number: "8") };
        if (spare == 0)
            expected.Add(Missing(R, "nonfoil", 1, null, number: "9"));
        if (spare < 3)
            expected.Add(Missing(P, "foil", spare < 2 ? 2 : 1, 9, "zzz"));
        expected.Add(Missing(P, "nonfoil", 1, 1, "zzz"));
        EqualJson(expected, card.GetProperty("missingCopies"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Equal_prices_cover_null_pin_first_then_printing_id_and_finish_order(int have)
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "Bolt", 2, 2, 2);
        _cards.Add(A, "Bolt", 2, pin: Q);
        _cards.Add(A, "Bolt", 2, pin: P);
        Add(deck, A, pin: Q);
        Add(deck, A, pin: P);
        Add(deck, A, 1, 1, 1);
        Add(binder, A, have, pin: R);
        await SaveAsync(deck, binder);

        var rows = (await CardAsync(deck)).GetProperty("missingCopies");
        var expected = new List<object>();
        if (have <= 2)
            expected.Add(Missing(null, "etched", 1, 2));
        if (have == 1)
            expected.Add(Missing(null, "foil", 1, 2));
        if (have <= 3)
            expected.Add(Missing(P, "nonfoil", 1, 2));
        expected.Add(Missing(Q, "nonfoil", 1, 2));
        EqualJson(expected, rows);
    }

    [Theory]
    [InlineData(3, 1, false)]
    [InlineData(3, 2, true)]
    [InlineData(0, 2, false)]
    public async Task Exact_requires_enough_of_each_pin_across_finishes_even_if_the_deck_is_covered(int first, int second, bool exact)
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        Add(deck, A, 1, pin: P);
        Add(deck, A, 1, pin: Q);
        Add(deck, A, 0, 1, pin: Q, board: "side");
        Add(deck, A, 5, pin: R, board: "maybe");
        Add(binder, A, first, pin: P);
        Add(binder, A, 0, 0, second, pin: Q);
        Add(binder, A, 3, pin: R);
        await SaveAsync(deck, binder);

        var card = await CardAsync(deck);
        Assert.Equal(exact, card.GetProperty("exactPrintingOwned").GetBoolean());
        Assert.Equal(0, card.GetProperty("missing").GetInt32());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("{}", false)]
    [InlineData("{\"includeBasicLands\":false}", false)]
    [InlineData("{\"includeBasicLands\":true}", true)]
    public async Task Wishlist_from_deck_matches_ownership_by_card_and_count_on_add_and_retry(string? body, bool includeLands)
    {
        var deck = await DeckAsync();
        var trade = new Collection(deck.UserId, "Trade") { Kind = CollectionKinds.Trade };
        _cards.Add(A, "Forest", pin: P, land: true, basic: true);
        _cards.Add(B, "Commander", pin: Q);
        _cards.Add(C, "Spell");
        Add(deck, A, 6, pin: P);
        Add(deck, B, 0, 0, 1, pin: Q, board: "commander");
        Add(deck, C, 1, 2);
        Add(deck, C, 0, 0, 2, board: "side", language: "ja");
        Add(deck, C, 9, board: "maybe");
        Add(trade, C, 0, 1, 1, pin: R);
        await SaveAsync(deck, trade);

        var ownership = await ReadAsync(deck, includeLands ? "?includeBasicLands=true" : "");
        var missing = ownership.GetProperty("cards").EnumerateArray()
            .Where(c => c.GetProperty("missing").GetInt32() > 0)
            .ToDictionary(c => c.GetProperty("oracleId").GetString()!, c => c.GetProperty("missing").GetInt32());
        var expected = new Dictionary<string, int> { [B] = 1, [C] = 3 };
        if (includeLands)
            expected[A] = 6;
        Assert.Equal(expected, missing);

        async Task<JsonElement> PostAsync()
        {
            using var content = body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"/api/wishlist/from-deck/{deck.Id}", content);
            return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        }

        _commands.SnapshotReads.Clear();
        var first = await PostAsync();
        var commands = _commands.SnapshotReads.ToArray();
        var wishlistId = first.GetProperty("wishlistId").GetGuid();
        EqualJson(new { wishlistId, cardsAdded = missing.Count, cardsUnchanged = 0 }, first);
        EqualJson(new { wishlistId, cardsAdded = 0, cardsUnchanged = missing.Count }, await PostAsync());
        var stored = await _api.WithDbAsync(db => db.CollectionCards.Where(c => c.CollectionId == wishlistId)
            .ToDictionaryAsync(c => c.OracleId, c => c.Quantity + c.QuantityFoil + c.QuantityEtched));
        Assert.Equal(missing, stored);

        // Three ownership reads, then the wishlist and its rows, all under the insert's write lock.
        var insert = Array.FindIndex(commands, c => c.Insert);
        Assert.Equal(5, insert);
        Assert.All(commands, c => Assert.Same(commands[insert].Transaction, c.Transaction));
    }

    [Theory]
    [InlineData("", 1, 3, 0)]
    [InlineData("?includeBasicLands=FALSE", 1, 3, 0)]
    [InlineData("?includeBasicLands=true", 1, 0, 3)]
    [InlineData("?includeBasicLands=TrUe", 1, 0, 3)]
    [InlineData("", 5, 0, 0)]
    public async Task Only_the_basic_land_shortfall_is_assumed_unless_requested(string query, int have, int assumed, int missing)
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Owned");
        _cards.Add(A, "Forest", 0.25m, land: true, basic: true);
        Add(deck, A, 4);
        Add(binder, A, have);
        await SaveAsync(deck, binder);

        var card = await CardAsync(deck, query);
        Assert.Equal(have, card.GetProperty("owned").GetInt32());
        Assert.Equal(assumed, card.GetProperty("assumed").GetInt32());
        Assert.Equal(missing, card.GetProperty("missing").GetInt32());
        Assert.Equal(1m, card.GetProperty("priceUsd").GetDecimal());
        Assert.Equal(missing * 0.25m, card.GetProperty("missingPriceUsd").GetDecimal());
        Assert.Equal(missing, card.GetProperty("missingCopies").EnumerateArray().Sum(m => m.GetProperty("copies").GetInt32()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_land_without_basic_or_a_basic_nonland_must_be_bought(bool land, bool basic)
    {
        var deck = await DeckAsync();
        _cards.Add(A, "Card", 1, land: land, basic: basic);
        Add(deck, A, 3);
        await SaveAsync(deck);

        var card = await CardAsync(deck);
        Assert.Equal(0, card.GetProperty("assumed").GetInt32());
        Assert.Equal(3, card.GetProperty("missing").GetInt32());
    }

    [Theory]
    [InlineData("oops")]
    [InlineData("oversized-secret")]
    [InlineData("true!")]
    public async Task Invalid_basic_land_option_returns_a_fixed_error_without_echoing_the_value(string value)
    {
        var deck = await DeckAsync();
        await SaveAsync(deck);

        using var response = await _http.GetAsync(Path(deck.Id) + "?includeBasicLands=" + value);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        var errors = problem.RootElement.GetProperty("errors").GetProperty("includeBasicLands").EnumerateArray().ToArray();
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.Equal("includeBasicLands must be true or false.", e.GetString()));
        Assert.DoesNotContain(value, body, StringComparison.Ordinal);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.Equal(detail, problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_real_deck_is_private_even_when_its_id_is_known()
    {
        var deck = await DeckAsync();
        await SaveAsync(deck);
        using var anonymous = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var response = await anonymous.GetAsync(Path(deck.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(deck.Id, (await ReadAsync(deck)).GetProperty("deckId").GetGuid());
    }

    [Fact]
    public async Task An_empty_deck_returns_zero_totals_and_must_not_be_cached()
    {
        var deck = await DeckAsync();
        await SaveAsync(deck);
        using var response = await _http.GetAsync(Path(deck.Id));
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(result.GetProperty("cards").EnumerateArray());
        EqualJson(new
        {
            needed = 0,
            maybe = 0,
            owned = 0,
            assumed = 0,
            missing = 0,
            priceUsd = 0,
            missingPriceUsd = 0,
            unpricedCopies = 0,
            unpricedMissingCopies = 0,
            unpricedCards = Array.Empty<string>(),
        }, result.GetProperty("totals"));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("collection")]
    [InlineData("deleted")]
    [InlineData("foreign")]
    [InlineData("published")]
    public async Task Only_a_live_deck_of_the_caller_is_found(string kind)
    {
        var own = await DeckAsync();
        var target = new Collection(own.UserId, "Target", isDeck: kind != "collection");
        if (kind is "foreign" or "published")
            target.UserId = (await _api.AddUserAsync("other")).Id.ToString();
        if (kind == "deleted")
            target.DeletedAt = DateTime.UtcNow;
        await SaveAsync(own);
        if (kind != "unknown")
            await SaveAsync(target);
        if (kind == "published")
            await SaveAsync(new ForumPost { DeckId = target.Id, AuthorId = target.UserId, AuthorUsername = "other" });

        using var response = await _http.GetAsync(Path(target.Id));
        await AssertProblemAsync(response, HttpStatusCode.NotFound, "Deck not found");
    }

    [Fact]
    public async Task Three_reads_share_one_snapshot_and_unrelated_cards_never_reach_the_reader()
    {
        var deck = await DeckAsync();
        var binder = new Collection(deck.UserId, "Binder");
        var other = new Collection(deck.UserId, "Other", isDeck: true);
        Add(deck, A);
        Add(binder, A);
        Add(other, A);
        await SaveAsync(deck, binder, other);
        _commands.SnapshotReads.Clear();
        var before = await CardAsync(deck);
        Assert.Equal(1, before.GetProperty("owned").GetInt32());
        Assert.Single(before.GetProperty("otherDecks").EnumerateArray());
        var reads = _commands.SnapshotReads.ToArray();
        Assert.Equal(3, reads.Length);
        Assert.All(reads, r => Assert.Same(reads[0].Transaction, r.Transaction));

        var unrelated = new Collection(deck.UserId, "More inventory");
        var unrelatedDeck = new Collection(deck.UserId, "More decks", isDeck: true);
        Add(unrelated, B);
        Add(unrelatedDeck, C);
        await SaveAsync(unrelated, unrelatedDeck);
        _commands.SnapshotReads.Clear();
        var after = await CardAsync(deck);
        Assert.True(JsonElement.DeepEquals(before, after));
        Assert.Equal(reads.Select(r => r.Reads), _commands.SnapshotReads.Select(r => r.Reads));
    }

    [Fact]
    public async Task One_and_one_hundred_cards_use_the_same_five_commands_even_with_ten_thousand_collection_rows()
    {
        var small = await DeckAsync();
        var tiny = new Collection(small.UserId, "Tiny");
        Add(small, A);
        Add(tiny, A);
        await SaveAsync(small, tiny);
        _commands.Count = 0;
        Assert.Equal(1, (await CardAsync(small)).GetProperty("owned").GetInt32());
        var baseline = _commands.Count;
        // Account and session validation, then deck, inventory and other decks.
        Assert.Equal(5, baseline);

        var large = new Collection(small.UserId, "Large", isDeck: true);
        var ids = Enumerable.Range(1, 100).Select(i => $"20000000-0000-0000-0000-{i:D12}").ToArray();
        foreach (var id in ids)
            Add(large, id);
        await _api.WithDbAsync(async db =>
        {
            db.Add(large);
            for (int i = 0; i < 100; i++)
            {
                var binder = new Collection(small.UserId, $"Binder {i}");
                foreach (var id in ids)
                    Add(binder, id);
                var other = new Collection(small.UserId, $"Deck {i}", isDeck: true);
                Add(other, ids[0]);
                db.AddRange(binder, other);
            }
            return await db.SaveChangesAsync();
        });

        _commands.Count = 0;
        var result = await ReadAsync(large);
        Assert.Equal(baseline, _commands.Count);
        var cards = result.GetProperty("cards");
        Assert.Equal(100, cards.GetArrayLength());
        Assert.Equal(10000, result.GetProperty("totals").GetProperty("owned").GetInt32());
        Assert.Equal(100, cards[0].GetProperty("locations").GetArrayLength());
        Assert.Equal(100, cards[0].GetProperty("otherDecks").GetArrayLength());
        Assert.Empty(cards[1].GetProperty("otherDecks").EnumerateArray());
    }
}

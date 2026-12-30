using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>Deck edits through CollectionService and CollectionMutationUndoService, observed over HTTP.</summary>
public sealed partial class DeckCardEditTests : IDisposable
{
    private const string Bolt = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Ring = "6ad8011d-3471-4369-9d68-b264cc027487";
    private const string First = "11111111-1111-1111-1111-111111111111";
    private const string Second = "22222222-2222-2222-2222-222222222222";
    private const string Other = "33333333-3333-3333-3333-333333333333";
    private const string Unknown = "44444444-4444-4444-4444-444444444444";
    private const string AllFinishesA = "55555555-5555-5555-5555-555555555555";
    private const string AllFinishesB = "66666666-6666-6666-6666-666666666666";

    private sealed class Catalogue : StubScryfallService, ICardLookup
    {
        public CardDefinition? Example { get; set; }

        /// <summary>What the local catalogue calls a card; null when it does not have it.</summary>
        public Func<string, string?> LocalName { get; set; } = oracleId => oracleId == Ring ? "Sol Ring" : "Lightning Bolt";

        /// <summary>The local catalogue's printing for a Scryfall id; null when it does not have it.</summary>
        public Func<string, CardDefinition?> Printing { get; set; } = _ => null;

        /// <summary>What a name finds, and the printings offered for it.</summary>
        public CardDefinition? Named { get; set; }
        public PrintingDto[] Printings { get; set; } = [];

        public Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct = default) => Task.FromResult(Named);

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => Task.FromResult(Printings);

        public Task<CardDefinition?> GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct = default) =>
            Task.FromResult(Printing(scryfallId));

        public Task<CardDefinition?> GetLocalByOracleIdAsync(string oracleId, CancellationToken ct = default) =>
            Task.FromResult(LocalName(oracleId) is { } name ? new CardDefinition { OracleId = oracleId, Name = name } : null);

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            GetByScryfallIdAsync(oracleId == Bolt ? First : Other);

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            ArgumentNullException.ThrowIfNull(scryfallId);
            return Task.FromResult<CardDefinition?>(Example ?? (scryfallId == Unknown ? null : new CardDefinition
            {
                OracleId = scryfallId == Other ? Ring : Bolt.ToUpperInvariant(),
                Name = scryfallId == Other ? "Sol Ring" : "Lightning Bolt",
                OracleText = scryfallId == Other ? "{T}: Add {C}{C}." : "Lightning Bolt deals 3 damage to any target.",
                SetCode = scryfallId == First ? "lea" : "leb",
                Prices = new CardPrices { Usd = scryfallId == First ? 2m : 7m, UsdFoil = 9m, UsdEtched = 12m },
                Finishes = scryfallId is AllFinishesA or AllFinishesB ? ["nonfoil", "foil", "etched"] : ["nonfoil"],
            }));
        }
    }

    private sealed class NoMail : IAccountEmailSender
    {
        public Task SendAsync(string address, string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    private readonly ApiFactory _api = new();
    private readonly Catalogue _catalogue = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public DeckCardEditTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_catalogue);
            services.AddSingleton<IAccountEmailSender>(new NoMail());
        }));
        _http = Client(_host);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private static HttpClient Client(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

    private static async Task RegisterAsync(HttpClient http, string username)
    {
        var login = await JsonAsync(await http.PostAsJsonAsync("/api/auth/register",
            new { username, email = $"{username}@example.test", password = ApiFactory.Password, acceptedTerms = true }));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private static Guid Id(JsonElement row) => row.GetProperty("id").GetGuid();
    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement[] Rows(JsonElement deck) => [.. deck.GetProperty("cards").EnumerateArray()];

    private static object Seen(int quantity = 1, int quantityFoil = 0, int quantityEtched = 0, string? board = "main") =>
        new { board, quantity, quantityFoil, quantityEtched };

    private async Task<string> DeckAsync(string? primary = null, string? secondary = null)
    {
        await RegisterAsync(_http, "editor");
        var deck = await JsonAsync(await _http.PostAsJsonAsync("/api/decks",
            new { name = "Test", format = "commander", commanderOracleId = primary, secondaryCommanderOracleId = secondary }));
        return $"/api/decks/{Id(deck)}";
    }

    private async Task<JsonElement> AddAsync(string deck, int quantity = 1, int foil = 0, int etched = 0, string board = "main",
        string? printing = First, string? notes = null, string language = "en", string oracleId = Bolt) =>
        await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards",
            new { oracleId, scryfallId = printing, quantity, quantityFoil = foil, quantityEtched = etched, board, notes, language }));

    private async Task<JsonElement> ReadAsync(string path) => await _http.GetFromJsonAsync<JsonElement>(path);

    private static void AssertRow(JsonElement row, string board, string? printing, int normal, int foil, int etched)
    {
        Assert.Equal(board, Text(row, "board"));
        Assert.Equal(printing, Text(row, "scryfallId"));
        Assert.Equal(normal, row.GetProperty("quantity").GetInt32());
        Assert.Equal(foil, row.GetProperty("quantityFoil").GetInt32());
        Assert.Equal(etched, row.GetProperty("quantityEtched").GetInt32());
    }

    private string UndoPath(HttpResponseMessage response, string deck, string kind)
    {
        Assert.Equal(kind, Assert.Single(response.Headers.GetValues("X-Compleat-Undo-Kind")));
        Assert.Equal(deck.Split('/')[^1], Assert.Single(response.Headers.GetValues("X-Compleat-Undo-Collections")));
        // Five seconds, not the hour an addition gets.
        var expires = DateTimeOffset.Parse(Assert.Single(response.Headers.GetValues("X-Compleat-Undo-Expires")),
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(_api.UndoClock.GetUtcNow().AddSeconds(5), expires);
        return "/api/collections/undo/" + Assert.Single(response.Headers.GetValues("X-Compleat-Undo"));
    }

    private static async Task ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equal(detail, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "detail"));
    }

    [Fact]
    public async Task Repeating_a_partial_move_rejects_the_stale_counts_without_another_undo()
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck, 4, 2, 1));
        var path = $"{deck}/cards/{id}";
        var request = new { board = "side", seen = Seen(4, 2, 1), quantity = 1, quantityEtched = 0 };
        var first = await _http.PutAsJsonAsync(path, request);
        var moved = await JsonAsync(first);
        var undo = UndoPath(first, deck, "edit");
        var stamp = await UpdatedAtAsync(deck);
        var count = await _api.WithDbAsync(db => db.CollectionUndos.CountAsync());

        await ErrorAsync(await _http.PutAsJsonAsync(path, request), HttpStatusCode.Conflict, "This card changed. Reload and try again.");
        Assert.Equal(count, await _api.WithDbAsync(db => db.CollectionUndos.CountAsync()));
        Assert.Equal(stamp, await UpdatedAtAsync(deck));
        var rows = Rows(await ReadAsync(deck));
        Assert.Equal(2, rows.Length);
        AssertRow(Assert.Single(rows, r => Id(r) == id), "main", First, 3, 2, 1);
        AssertRow(Assert.Single(rows, r => Id(r) == Id(moved)), "side", First, 1, 0, 0);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(undo, null)).StatusCode);
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 4, 2, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_partial_move_cannot_replace_counts_after_a_whole_move_on_the_same_id(bool bulk)
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck, 4, 2, 1));
        var path = $"{deck}/cards/{id}";
        var seen = Seen(4, 2, 1);
        if (bulk)
        {
            var result = await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk", new { action = "move", board = "side", cardIds = new[] { id } }));
            AssertMarked(Assert.Single(result.GetProperty("rows").EnumerateArray()));
        }
        else
            await JsonAsync(await _http.PutAsJsonAsync(path, new { board = "side", seen, quantity = 4, quantityFoil = 2, quantityEtched = 1 }));

        await ErrorAsync(await _http.PutAsJsonAsync(path, new { board = "side", seen, quantity = 1, quantityEtched = 0 }),
            HttpStatusCode.Conflict, "This card changed. Reload and try again.");
        var row = Assert.Single(Rows(await ReadAsync(deck)));
        Assert.Equal(id, Id(row));
        AssertRow(row, "side", First, 4, 2, 1);
    }

    [Theory]
    [InlineData("side", 4, 2, 1)]
    [InlineData("main", 3, 2, 1)]
    [InlineData("main", 4, 3, 1)]
    [InlineData("main", 4, 2, 0)]
    public async Task Even_without_a_destination_each_stale_seen_field_blocks_the_edit(string board, int normal, int foil, int etched)
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck, 4, 2, 1))}";
        await ErrorAsync(await _http.PutAsJsonAsync(path, new { quantity = 9, seen = Seen(normal, foil, etched, board) }),
            HttpStatusCode.Conflict, "This card changed. Reload and try again.");
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 4, 2, 1);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("side")]
    public async Task Sending_a_board_requires_seen_even_when_repeating_the_board(string board)
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck, 2))}";
        await ErrorAsync(await _http.PutAsJsonAsync(path, new { quantity = 1, board }),
            HttpStatusCode.BadRequest, "Include the board and counts you saw in 'seen'.");
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 2, 0, 0);
    }

    [Theory]
    [InlineData(null, 1, 0, 0)]
    [InlineData("commander", 1, 0, 0)]
    [InlineData("main", -1, 0, 0)]
    [InlineData("main", 1, -1, 0)]
    [InlineData("main", 1, 0, -1)]
    public async Task Invalid_seen_values_are_bad_requests_before_comparison(string? board, int normal, int foil, int etched)
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck))}";
        var response = await _http.PutAsJsonAsync(path, new { quantity = 1, board = "side", seen = Seen(normal, foil, etched, board) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 1, 0, 0);
    }

    [Fact]
    public async Task Omitting_etched_on_a_move_leaves_every_etched_copy_behind()
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck, 4, 2, 1));
        var moved = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{id}",
            new { board = "side", seen = Seen(4, 2, 1), quantity = 4, quantityFoil = 2 }));
        AssertRow(moved, "side", First, 4, 2, 0);
        AssertRow(moved.GetProperty("remainder"), "main", First, 0, 0, 1);
        Assert.Empty(moved.GetProperty("clearedCommanders").EnumerateArray());
        var saved = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        var rows = Rows(saved);
        Assert.Equal(2, rows.Length);
        AssertRow(Assert.Single(rows, r => Id(r) == id), "main", First, 0, 0, 1);
        AssertRow(Assert.Single(rows, r => Id(r) == Id(moved)), "side", First, 4, 2, 0);
    }

    [Fact]
    public async Task Moving_an_unpinned_card_leaves_another_unpinned_card_on_the_destination_board_untouched()
    {
        var deck = await DeckAsync();
        var source = Id(await AddAsync(deck, 2, printing: null));
        var other = Id(await AddAsync(deck, 3, board: "side", printing: null, oracleId: Ring));
        var ring = Assert.Single(await StoredRowsAsync(deck), r => r.Id == other);

        var moved = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{source}",
            new { board = "side", seen = Seen(2), quantity = 2 }));
        Assert.Equal(source, Id(moved));
        AssertRow(moved, "side", null, 2, 0, 0);
        var rows = await StoredRowsAsync(deck);
        Assert.Equal(2, rows.Length);
        var bolt = Assert.Single(rows, r => r.Id == source);
        Assert.Equal(Bolt, bolt.OracleId);
        Assert.Null(bolt.ScryfallId);
        Assert.Equal(("side", 2, 0, 0), (bolt.Board, bolt.Quantity, bolt.QuantityFoil, bolt.QuantityEtched));
        Assert.Equivalent(ring, Assert.Single(rows, r => r.Id == other), strict: true);
    }

    [Fact]
    public async Task Whole_move_keeps_the_row_and_its_acquisition_without_an_extra_history_event()
    {
        var deck = await DeckAsync();
        var card = await AddAsync(deck, 2, 3, 4, notes: "keep");
        var response = await _http.PutAsJsonAsync($"{deck}/cards/{Id(card)}",
            new { board = "side", seen = Seen(2, 3, 4), quantity = 2, quantityFoil = 3, quantityEtched = 4 });
        var moved = await JsonAsync(response);
        AssertRow(moved, "side", First, 2, 3, 4);
        Assert.Equal(Id(card), Id(moved));
        Assert.Equal("keep", Text(moved, "notes"));
        Assert.Equal(Text(card, "addedAt"), Text(moved, "addedAt"));
        Assert.Equal(2m, moved.GetProperty("priceUsdAtAdd").GetDecimal());
        Assert.Equal(9m, moved.GetProperty("priceUsdFoilAtAdd").GetDecimal());
        Assert.Equal(12m, moved.GetProperty("priceUsdEtchedAtAdd").GetDecimal());
        Assert.Equal(JsonValueKind.Null, moved.GetProperty("remainder").ValueKind);
        Assert.Empty(moved.GetProperty("removedIds").EnumerateArray());
        Assert.Empty(moved.GetProperty("clearedCommanders").EnumerateArray());
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "side", First, 2, 3, 4);
        Assert.Equal("Added", Text(Assert.Single((await ReadAsync($"/api/cards/{Bolt}/history")).EnumerateArray()), "eventType"));
    }

    [Fact]
    public async Task Split_can_repin_only_those_copies_and_undo_reverses_both_finish_deltas()
    {
        var deck = await DeckAsync(Bolt);
        var card = await AddAsync(deck, 4, 3, 2);
        var box = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Box" })));
        var response = await _http.PutAsJsonAsync($"{deck}/cards/{Id(card)}",
            new
            {
                board = "maybe",
                seen = Seen(4, 3, 2),
                quantity = 1,
                quantityFoil = 2,
                quantityEtched = 2,
                scryfallId = Second,
                notes = "both",
                storageLocationId = box
            });
        var moved = await JsonAsync(response);
        AssertRow(moved, "maybe", Second, 1, 2, 2);
        Assert.NotEqual(Id(card), Id(moved));
        Assert.Equal("leb", Text(moved.GetProperty("cardDetails"), "setCode"));
        var rest = moved.GetProperty("remainder");
        AssertMarked(card);
        AssertMarked(moved);
        AssertMarked(rest);
        AssertRow(rest, "main", First, 3, 1, 0);
        Assert.Equal(Id(card), Id(rest));
        Assert.Equal("lea", Text(rest.GetProperty("cardDetails"), "setCode"));
        // The answer filters empty finishes out, so read what was stored.
        Assert.DoesNotContain("etched", await StoredFinishesAsync(Id(card)));
        Assert.False(rest.GetProperty("finishData").TryGetProperty("etched", out _));
        Assert.Empty(moved.GetProperty("removedIds").EnumerateArray());
        Assert.Empty(moved.GetProperty("clearedCommanders").EnumerateArray());
        var saved = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        var rows = Rows(saved);
        Assert.Equal(2, rows.Length);
        AssertRow(Assert.Single(rows, r => Id(r) == Id(rest)), "main", First, 3, 1, 0);
        AssertRow(Assert.Single(rows, r => Id(r) == Id(moved)), "maybe", Second, 1, 2, 2);
        Assert.All(rows, row =>
        {
            Assert.Equal("both", Text(row, "notes"));
            Assert.Equal(box, row.GetProperty("storageLocationId").GetGuid());
        });

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "edit"), null)).StatusCode);
        var original = Assert.Single(Rows(await ReadAsync(deck)));
        AssertRow(original, "main", First, 4, 3, 2);
        Assert.Null(Text(original, "notes"));
        Assert.Null(Text(original, "storageLocationId"));
        var history = await ReadAsync($"/api/cards/{Bolt}/history");
        Assert.Equal(6, history.GetArrayLength());
        AssertEvent(history, "QuantityChanged", "main", First, -1, -2, -2);
        AssertEvent(history, "Added", "maybe", Second, 1, 2, 2);
        AssertEvent(history, "PrintingChanged", "maybe", Second, 0, 0, 0);
        AssertEvent(history, "Removed", "maybe", Second, -1, -2, -2);
        AssertEvent(history, "QuantityChanged", "main", First, 1, 2, 2);
    }

    // A deck row always says where its card can lead, if only nowhere.
    private static void AssertMarked(JsonElement row) =>
        Assert.Equal(JsonValueKind.Array, row.GetProperty("cardDetails").GetProperty("commanderFormats").ValueKind);

    [Fact]
    public async Task A_move_between_decks_marks_both_rows()
    {
        var deck = await DeckAsync();
        var target = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Target", format = "commander" })));
        var card = Id(await AddAsync(deck, 2));
        var moved = await JsonAsync(await _http.PostAsJsonAsync(
            $"/api/collections/{deck.Split('/')[^1]}/cards/{card}/move", new { targetCollectionId = target, quantity = 1 }));
        AssertMarked(moved.GetProperty("target"));
        AssertMarked(moved.GetProperty("sourceRemainder"));
    }

    private static void AssertEvent(JsonElement history, string kind, string board, string printing, int normal, int foil, int etched)
    {
        Assert.Single(history.EnumerateArray(), e => Text(e, "eventType") == kind && Text(e, "board") == board
            && Text(e, "scryfallId") == printing && e.GetProperty("quantityDelta").GetInt32() == normal
            && e.GetProperty("quantityFoilDelta").GetInt32() == foil && e.GetProperty("quantityEtchedDelta").GetInt32() == etched);
    }

    [Theory]
    [InlineData("destination", "destination\nsource")]
    [InlineData("first\n source \nlast", "first\n source \nlast")]
    [InlineData(null, "source")]
    public async Task Fold_keeps_destination_finish_data_and_unions_tags_with_the_earlier_prices(string? note, string expected)
    {
        var deck = await DeckAsync();
        var source = Id(await AddAsync(deck, 2, 1, 3, notes: "source"));
        var target = Id(await AddAsync(deck, 1, 0, 1, "side", Second, note));
        // Deck row tags and historical acquisition dates have no deck write endpoint.
        var earlier = new DateTime(2020, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        await _api.WithDbAsync(async db =>
        {
            var from = await db.CollectionCards.SingleAsync(c => c.Id == source);
            from.AddedAt = earlier;
            from.TagsJson = """["Shared","red"]""";
            (await db.CollectionCards.SingleAsync(c => c.Id == target)).TagsJson = """["blue","shared"]""";
            return await db.SaveChangesAsync();
        });
        var result = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{source}",
            new { board = "side", seen = Seen(2, 1, 3), quantity = 2, quantityFoil = 1, quantityEtched = 3, scryfallId = Second }));
        Assert.Equal(target, Id(result));
        Assert.Equal(source, Assert.Single(result.GetProperty("removedIds").EnumerateArray()).GetGuid());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("remainder").ValueKind);
        var row = Assert.Single(Rows(await ReadAsync(deck)));
        AssertRow(row, "side", Second, 3, 1, 4);
        Assert.Equal(expected, Text(row, "notes"));
        Assert.Equal(earlier, row.GetProperty("addedAt").GetDateTime());
        Assert.Equal(2m, row.GetProperty("priceUsdAtAdd").GetDecimal());
        Assert.Equal(7m, row.GetProperty("finishData").GetProperty("nonfoil").GetProperty("priceAtAdd").GetDecimal());
        Assert.Equal(["blue", "shared", "red"], row.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var history = await ReadAsync($"/api/cards/{Bolt}/history");
        AssertEvent(history, "Removed", "main", First, -2, -1, -3);
        AssertEvent(history, "QuantityChanged", "side", Second, 2, 1, 3);
        AssertEvent(history, "PrintingChanged", "side", Second, 0, 0, 0);
    }

    [Theory]
    [InlineData("side", 1, false)]
    [InlineData("side", 1, true)]
    [InlineData("side", 2, false)]
    [InlineData("side", 2, true)]
    [InlineData("main", 2, false)]
    [InlineData("main", 2, true)]
    public async Task Merging_a_move_or_printing_change_sets_or_clears_the_survivors_note_and_location(
        string board, int quantity, bool clear)
    {
        var deck = await DeckAsync();
        // An explicit replacement or clear never needs room for the two old notes.
        var source = Id(await AddAsync(deck, 2, notes: new string('s', 4000)));
        var oldBox = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Old" })));
        var printing = board == "main" ? Second : First;
        var target = Id(await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards",
            new { oracleId = Bolt, board, scryfallId = printing, quantity = 3, notes = "destination", storageLocationId = oldBox })));
        Guid? box = clear ? null : Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "New" })));
        var notes = clear ? null : "edited";

        var result = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{source}", new
        {
            board,
            seen = Seen(2),
            quantity,
            scryfallId = printing,
            notes,
            updateNotes = clear,
            storageLocationId = box,
            updateLocation = clear
        }));

        var saved = Assert.Single(Rows(await ReadAsync(deck)), row => Id(row) == target);
        foreach (var row in new[] { result, saved })
        {
            Assert.Equal(target, Id(row));
            AssertRow(row, board, printing, 3 + quantity, 0, 0);
            Assert.Equal(notes, Text(row, "notes"));
            Assert.Equal(box?.ToString(), Text(row, "storageLocationId"));
        }
    }

    [Fact]
    public async Task Partial_fold_leaves_unmoved_etched_copies_and_files_both_rows()
    {
        var deck = await DeckAsync(Bolt);
        var source = Id(await AddAsync(deck, 1, 2, 3));
        var target = Id(await AddAsync(deck, 0, 1, 1, "side"));
        var box = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Binder" })));
        var result = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{source}",
            new { board = "side", seen = Seen(1, 2, 3), quantity = 1, quantityFoil = 2, quantityEtched = 2, storageLocationId = box }));
        AssertRow(result, "side", First, 1, 3, 3);
        Assert.Equal(target, Id(result));
        Assert.Equal(box, result.GetProperty("storageLocationId").GetGuid());
        Assert.Empty(result.GetProperty("removedIds").EnumerateArray());
        Assert.Empty(result.GetProperty("clearedCommanders").EnumerateArray());
        var rest = result.GetProperty("remainder");
        Assert.Equal(source, Id(rest));
        AssertRow(rest, "main", First, 0, 0, 1);
        Assert.Equal(box, rest.GetProperty("storageLocationId").GetGuid());
        Assert.Equal(Bolt, Text(await ReadAsync(deck), "commanderOracleId"));
    }

    [Fact]
    public async Task Editing_counts_and_printing_on_the_same_board_merges_with_the_pinned_row()
    {
        var deck = await DeckAsync();
        var source = Id(await AddAsync(deck, 1, 0, 2));
        var target = Id(await AddAsync(deck, 5, printing: Second));
        var result = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{source}",
            new { board = "main", seen = Seen(1, 0, 2), quantity = 3, quantityFoil = 1, scryfallId = Second }));
        Assert.Equal(target, Id(result));
        Assert.Equal(source, Assert.Single(result.GetProperty("removedIds").EnumerateArray()).GetGuid());
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", Second, 8, 1, 2);
        var history = await ReadAsync($"/api/cards/{Bolt}/history");
        Assert.Equal(5, history.GetArrayLength());
        AssertEvent(history, "Removed", "main", First, -1, 0, -2);
        AssertEvent(history, "QuantityChanged", "main", Second, 3, 1, 2);
        AssertEvent(history, "PrintingChanged", "main", Second, 0, 0, 0);
    }

    [Fact]
    public async Task Catalogue_rejects_another_card_but_allows_an_unknown_printing()
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck))}";
        await ErrorAsync(await _http.PutAsJsonAsync(path, new { quantity = 1, scryfallId = Other }),
            HttpStatusCode.BadRequest, "That printing belongs to a different card.");
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 1, 0, 0);
        var result = await JsonAsync(await _http.PutAsJsonAsync(path, new { quantity = 1, scryfallId = Unknown }));
        AssertRow(result, "main", Unknown, 1, 0, 0);
    }

    [Theory]
    [InlineData(3, 0, 0)]
    [InlineData(0, 3, 0)]
    [InlineData(0, 0, 3)]
    public async Task Move_cannot_overdraw_any_finish(int quantity, int quantityFoil, int quantityEtched)
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck, 2, 2, 2))}";
        await ErrorAsync(await _http.PutAsJsonAsync(path, new { quantity, quantityFoil, quantityEtched, board = "side", seen = Seen(2, 2, 2) }),
            HttpStatusCode.Conflict, "Cannot move more copies than the collection holds.");
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 2, 2, 2);
    }

    [Theory]
    [InlineData("side")]
    [InlineData("commander")]
    public async Task Legacy_edit_sets_counts_and_preserves_the_board_and_omitted_etched_count(string board)
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck, 1, 2, 3, "side"));
        if (board == "commander")
            await SeedCommanderAsync(id);
        // A seeded "commander" row is shown on main; the stored board must not change.
        var shown = board == "side" ? "side" : "main";
        var response = await _http.PutAsJsonAsync($"{deck}/cards/{id}", new { quantity = 5, quantityFoil = 1 });
        var edited = await JsonAsync(response);
        AssertRow(edited, shown, First, 5, 1, 3);
        Assert.Equal(id, Id(edited));
        Assert.Empty(edited.GetProperty("clearedCommanders").EnumerateArray());
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), shown, First, 5, 1, 3);
        Assert.Equal(board, await StoredBoardAsync(id));
        AssertEvent(await ReadAsync($"/api/cards/{Bolt}/history"), "QuantityChanged", board, First, 4, -1, 0);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "edit"), null)).StatusCode);
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), shown, First, 1, 2, 3);

        // Sending back the board the row is shown on sets the counts; it is not a move.
        var echoed = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{id}",
            new { board = shown, seen = Seen(1, 2, 3, shown), quantity = 7, quantityFoil = 2 }));
        AssertRow(echoed, shown, First, 7, 2, 3);
        Assert.Equal(board, await StoredBoardAsync(id));
    }

    private Task<string> StoredBoardAsync(Guid id) =>
        _api.WithDbAsync(async db => (await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == id)).Board);

    private Task<int> SeedCommanderAsync(Guid id) => _api.WithDbAsync(async db =>
    {
        (await db.CollectionCards.SingleAsync(c => c.Id == id)).Board = "commander";
        return await db.SaveChangesAsync();
    });

    private async Task<string> BinderAsync()
    {
        await RegisterAsync(_http, "owner");
        var id = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Cards" })));
        return $"/api/collections/{id}";
    }

    private Task<CollectionCard[]> StoredRowsAsync(string path)
    {
        var id = Guid.Parse(path.Split('/')[^1]);
        return _api.WithDbAsync(db => db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == id).ToArrayAsync());
    }

    private static string TooLong(string name) => $"The joined note of {name} is longer than 4,000 characters. Shorten one of the two notes.";

    private Task AssertNoteOverflowAsync(Func<Task<HttpResponseMessage>> send, string name = "Lightning Bolt") =>
        AssertRefusedAsync(send, TooLong(name));

    private async Task AssertRefusedAsync(Func<Task<HttpResponseMessage>> send, string detail)
    {
        Task<object> StateAsync() => _api.WithDbAsync<object>(async db => new
        {
            Rows = await db.CollectionCards.AsNoTracking().ToArrayAsync(),
            Collections = await db.Collections.Select(c => new { c.Id, c.UpdatedAt }).ToArrayAsync(),
            Undos = await db.CollectionUndos.CountAsync(),
            Events = await db.CollectionCardEvents.CountAsync(),
            History = await db.DeckHistory.CountAsync(),
        });

        var before = await StateAsync();
        using var response = await send();
        await ErrorAsync(response, HttpStatusCode.BadRequest, detail);
        Assert.Equivalent(before, await StateAsync(), strict: true);
    }

    [Fact]
    public async Task A_language_move_rejects_4001_characters_including_the_line_break_without_changing_either_row()
    {
        var binder = await BinderAsync();
        var source = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA, notes: new string('s', 2000)));
        await AddAsync(binder, printing: AllFinishesA, notes: new string('d', 2000), language: "ja");

        var edit = new { language = "ja", finish = "foil", tags = new[] { "trade" } };
        await AssertNoteOverflowAsync(() => _http.PutAsJsonAsync($"{binder}/cards/{source}/metadata", edit));
    }

    [Fact]
    public async Task A_language_move_saves_both_notes_at_exactly_4000_characters()
    {
        var binder = await BinderAsync();
        var from = new string('s', 1999);
        var to = new string('d', 2000);
        var source = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA, notes: from));
        var target = Id(await AddAsync(binder, printing: AllFinishesA, notes: to, language: "ja"));

        var edit = new { language = "ja", finish = "foil", tags = Array.Empty<string>() };
        var response = await _http.PutAsJsonAsync($"{binder}/cards/{source}/metadata", edit);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var row = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(target, row.Id);
        Assert.Equal((1, 1), (row.Quantity, row.QuantityFoil));
        Assert.Equal(to + "\n" + from, row.Notes);
    }

    [Fact]
    public async Task A_printing_change_rejects_a_note_overflow_before_saving_the_new_count()
    {
        var binder = await BinderAsync();
        var source = Id(await AddAsync(binder, notes: "source"));
        await AddAsync(binder, printing: Second, notes: new string('d', 4000));

        var edit = new { quantity = 3, scryfallId = Second };
        await AssertNoteOverflowAsync(() => _http.PutAsJsonAsync($"{binder}/cards/{source}", edit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_board_move_rejects_the_whole_edit_on_note_overflow(bool bulk)
    {
        var deck = await DeckAsync();
        var first = Id(await AddAsync(deck, printing: Second));
        var source = Id(await AddAsync(deck, notes: new string('s', 4000)));
        await AddAsync(deck, board: "side", notes: "sideboard");

        var batch = new { action = "move", board = "side", cardIds = new[] { first, source } };
        var edit = new { board = "side", seen = Seen(), quantity = 1 };
        await AssertNoteOverflowAsync(() => bulk
            ? _http.PostAsJsonAsync($"{deck}/cards/bulk", batch)
            : _http.PutAsJsonAsync($"{deck}/cards/{source}", edit));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bulk")]
    [InlineData("merge")]
    public async Task A_transfer_rejects_the_whole_change_on_note_overflow(string route)
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        // The card before the refused one is a different card, so the answer has to name the second.
        var first = Id(await AddAsync(source, printing: Second));
        var conflict = Id(await AddAsync(source, printing: Other, oracleId: Ring, notes: "source"));
        var target = $"/api/collections/{targetCollectionId}";
        await AddAsync(target, printing: Other, oracleId: Ring, notes: new string('d', 4000));
        // Only one Sol Ring printing is held, so the answer does not need to name it.
        _catalogue.Printing = _ => new CardDefinition { OracleId = Ring, Name = "Sol Ring", SetCode = "c21", CollectorNumber = "263" };

        await AssertNoteOverflowAsync(() => route switch
        {
            "single" => _http.PostAsJsonAsync($"{source}/cards/{conflict}/move", new { targetCollectionId }),
            "merge" => _http.PostAsJsonAsync($"{target}/merge", new { sourceCollectionId = Guid.Parse(source.Split('/')[^1]) }),
            _ => _http.PostAsJsonAsync($"{source}/cards/move", new { targetCollectionId, cardIds = new[] { first, conflict } }),
        }, "Sol Ring");
    }

    [Theory]
    [InlineData("Asmoranomardicadaistinaculdacar, the Underworld Cookbook Keeper of the Very Long and Winding Name That Is Never Cut")]
    [InlineData(null)]
    public async Task The_overflow_answer_gives_the_whole_name_or_this_card_when_the_catalogue_lacks_it(string? name)
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var card = Id(await AddAsync(source, notes: "source"));
        await AddAsync($"/api/collections/{targetCollectionId}", notes: new string('d', 4000));
        _catalogue.LocalName = _ => name;

        await AssertNoteOverflowAsync(() => _http.PostAsJsonAsync($"{source}/cards/{card}/move", new { targetCollectionId }), name ?? "this card");
    }

    [Theory]
    [InlineData(First, First, "main")]
    [InlineData(null, First, "main")]
    [InlineData(First, First, "side")]
    public async Task Adding_to_an_existing_row_appends_the_new_note(string? held, string added, string board)
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck, printing: held, board: board, notes: "signed"));

        var again = await AddAsync(deck, printing: added, board: board, notes: "from a trade");
        await AddAsync(deck, printing: added, board: board, notes: "signed");
        var silent = await AddAsync(deck, printing: added, board: board);

        Assert.Equal(row, Id(again));
        Assert.Equal("signed\nfrom a trade", Text(again, "notes"));
        Assert.Equal("signed\nfrom a trade", Text(silent, "notes"));
        var stored = Assert.Single(await StoredRowsAsync(deck));
        Assert.Equal(("signed\nfrom a trade", 4), (stored.Notes, stored.Quantity));
    }

    [Fact]
    public async Task Adding_a_foil_to_a_regular_row_keeps_the_first_note_once_across_retries()
    {
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, printing: AllFinishesA));

        var foil = await AddAsync(binder, 0, 1, printing: AllFinishesA, notes: "signed");
        Assert.Equal(row, Id(foil));
        AssertRow(foil, "main", AllFinishesA, 1, 1, 0);
        Assert.Equal("signed", Text(foil, "notes"));

        await AddAsync(binder, 0, 1, printing: AllFinishesA, notes: "signed");
        var stored = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal((row, 1, 2, "signed"), (stored.Id, stored.Quantity, stored.QuantityFoil, stored.Notes));
    }

    [Fact]
    public async Task Undoing_a_noted_add_restores_the_note_the_row_had()
    {
        var binder = await BinderAsync();
        await AddAsync(binder, notes: "signed");
        var response = await _http.PostAsJsonAsync($"{binder}/cards",
            new { oracleId = Bolt, scryfallId = First, quantity = 1, notes = "from a trade" });
        Assert.Equal("signed\nfrom a trade", Assert.Single(await StoredRowsAsync(binder)).Notes);

        var undone = await _http.PostAsync("/api/collections/undo/" + Assert.Single(response.Headers.GetValues("X-Compleat-Undo")), null);

        Assert.Equal(HttpStatusCode.NoContent, undone.StatusCode);
        var stored = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(("signed", 1), (stored.Notes, stored.Quantity));
    }

    [Fact]
    public async Task An_add_that_would_overflow_the_note_is_refused_and_writes_nothing()
    {
        var binder = await BinderAsync();
        await AddAsync(binder, notes: new string('d', 2000));

        await AssertNoteOverflowAsync(() => _http.PostAsJsonAsync($"{binder}/cards",
            new { oracleId = Bolt, scryfallId = First, quantity = 1, notes = new string('s', 2000) }));
    }

    [Fact]
    public async Task A_refused_add_outside_the_undo_path_writes_no_copies_either()
    {
        var binder = await BinderAsync();
        await AddAsync(binder, notes: new string('d', 4000));
        var id = Guid.Parse(binder.Split('/')[^1]);
        var owner = await _api.WithDbAsync(async db => (await db.Collections.AsNoTracking().SingleAsync(c => c.Id == id)).UserId);
        using var scope = _host.Services.CreateScope();
        var collections = scope.ServiceProvider.GetRequiredService<ICollectionService>();

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            collections.AddCardToCollectionAsync(id, owner, new(Bolt, First, 1, Notes: "source"), default));

        Assert.Equal(1, Assert.Single(await StoredRowsAsync(binder)).Quantity);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bulk")]
    [InlineData("merge")]
    public async Task A_refused_transfer_names_the_printing_when_the_card_has_several(string route)
    {
        _catalogue.Printing = id => new CardDefinition { OracleId = Ring, Name = "Sol Ring", SetCode = "c21", CollectorNumber = "263" };
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var target = $"/api/collections/{targetCollectionId}";
        var conflict = Id(await AddAsync(source, printing: Other, oracleId: Ring, notes: "source"));
        await AddAsync(target, printing: Other, oracleId: Ring, notes: new string('d', 4000));
        await AddAsync(target, printing: Unknown, oracleId: Ring);

        await AssertNoteOverflowAsync(() => route switch
        {
            "single" => _http.PostAsJsonAsync($"{source}/cards/{conflict}/move", new { targetCollectionId }),
            "merge" => _http.PostAsJsonAsync($"{target}/merge", new { sourceCollectionId = Guid.Parse(source.Split('/')[^1]) }),
            _ => _http.PostAsJsonAsync($"{source}/cards/move", new { targetCollectionId, cardIds = new[] { conflict } }),
        }, "Sol Ring (C21 263)");
    }

    private async Task<(string Source, string Target)> TwoBindersAsync()
    {
        var source = await BinderAsync();
        var targetId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        return (source, $"/api/collections/{targetId}");
    }

    private async Task MoveOneAsync(string source, Guid card, string target) =>
        (await _http.PostAsJsonAsync($"{source}/cards/{card}/move",
            new { targetCollectionId = Guid.Parse(target.Split('/')[^1]), quantity = 1, quantityFoil = 0 })).EnsureSuccessStatusCode();

    [Fact]
    public async Task A_two_line_note_moved_one_copy_at_a_time_is_appended_once()
    {
        var (source, target) = await TwoBindersAsync();
        var card = Id(await AddAsync(source, 4, notes: "signed\nfrom a trade"));
        await AddAsync(target, notes: "shelf");

        for (var move = 1; move <= 3; move++)
        {
            await MoveOneAsync(source, card, target);
            Assert.Equal("shelf\nsigned\nfrom a trade", Assert.Single(await StoredRowsAsync(target)).Notes);
        }
    }

    [Fact]
    public async Task Notes_moved_there_and_back_stop_changing_after_the_first_round_trip()
    {
        var (first, second) = await TwoBindersAsync();
        var there = Id(await AddAsync(first, 2, notes: "alpha"));
        var back = Id(await AddAsync(second, notes: "beta"));

        for (var trip = 1; trip <= 10; trip++)
        {
            await MoveOneAsync(first, there, second);
            await MoveOneAsync(second, back, first);
            Assert.Equal("alpha\nbeta", Assert.Single(await StoredRowsAsync(first)).Notes);
            Assert.Equal("beta\nalpha", Assert.Single(await StoredRowsAsync(second)).Notes);
        }
    }

    [Theory]
    [InlineData("a\nb", "b\nc", "a\nb\nc")]
    [InlineData("old", "new\n\nmore", "old\nnew\n\nmore")]
    [InlineData("old", "new\n\n\nmore", "old\nnew\n\n\nmore")]
    [InlineData("old", "a\n\nb\nc", "old\na\n\nb\nc")]
    [InlineData("old", "\nnew\n", "old\nnew")]
    [InlineData("old", "new\n\nold", "old\nnew")]
    [InlineData("b", "a\n\nb\nc", "b\na\nc")]
    [InlineData("old", "x\nx", "old\nx\nx")]
    [InlineData("x\r\ny", "y\r\n x ", "x\r\ny")]
    [InlineData("keep", "new\r\nkeep", "keep\nnew")]
    public async Task A_move_appends_only_the_lines_the_note_does_not_have(string kept, string moved, string expected)
    {
        var (source, target) = await TwoBindersAsync();
        var card = Id(await AddAsync(source, 2, notes: moved));
        await AddAsync(target, notes: kept);

        await MoveOneAsync(source, card, target);

        Assert.Equal(expected, Assert.Single(await StoredRowsAsync(target)).Notes);
    }

    [Fact]
    public async Task A_fold_into_a_row_without_a_note_carries_a_note_already_past_the_limit()
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var card = Id(await AddAsync(source));
        var target = $"/api/collections/{targetCollectionId}";
        await AddAsync(target);
        // Only a migration can leave a note this long; nothing is joined, so the move goes ahead.
        var note = new string('m', 4001);
        await _api.WithDbAsync(db => db.CollectionCards.Where(c => c.Id == card)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Notes, note)));

        var response = await _http.PostAsJsonAsync($"{source}/cards/{card}/move", new { targetCollectionId });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(note, Assert.Single(await StoredRowsAsync(target)).Notes);
    }

    private static void AssertCollectionEditFields(JsonElement row, string extraField)
    {
        string[] expected =
        [
            "language", "condition", "tags", "id", "oracleId", "scryfallId", "quantity", "quantityFoil",
            "quantityEtched", "finishData", "notes", "board", "storageLocationId", "addedAt",
            "priceUsdAtAdd", "priceUsdFoilAtAdd", "priceUsdEtchedAtAdd", "cardDetails", "categoryIds", "suggestedCategory", extraField
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Binder_repin_folds_every_finish_into_the_existing_row_and_undo_restores_both()
    {
        var binder = await BinderAsync();
        var target = Id(await AddAsync(binder, 2, 3, 4, printing: AllFinishesA, notes: "destination"));
        var source = Id(await AddAsync(binder, 5, 7, 9, printing: AllFinishesB, notes: "source"));

        // A client that omits quantityEtched still transfers every etched copy.
        var response = await _http.PutAsJsonAsync($"{binder}/cards/{source}",
            new { quantity = 5, quantityFoil = 7, scryfallId = AllFinishesA });
        var result = await JsonAsync(response);
        Assert.Equal(target, Id(result));
        AssertRow(result, "main", AllFinishesA, 7, 10, 13);
        AssertCollectionEditFields(result, "removedIds");
        Assert.Equal(source, Assert.Single(result.GetProperty("removedIds").EnumerateArray()).GetGuid());
        var saved = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(target, saved.Id);
        Assert.Equal(AllFinishesA, saved.ScryfallId);
        Assert.Equal((7, 10, 13), (saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));
        Assert.Equal("destination\nsource", saved.Notes);

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, binder, "edit"), null)).StatusCode);
        var restored = await StoredRowsAsync(binder);
        Assert.Equal(2, restored.Length);
        var first = Assert.Single(restored, r => r.Id == target);
        Assert.Equal(AllFinishesA, first.ScryfallId);
        Assert.Equal((2, 3, 4), (first.Quantity, first.QuantityFoil, first.QuantityEtched));
        Assert.Equal("destination", first.Notes);
        var second = Assert.Single(restored, r => r.Id == source);
        Assert.Equal(AllFinishesB, second.ScryfallId);
        Assert.Equal((5, 7, 9), (second.Quantity, second.QuantityFoil, second.QuantityEtched));
        Assert.Equal("source", second.Notes);
    }

    [Fact]
    public async Task Binder_fold_inherits_missing_location_and_condition_combines_tags_and_restores_both_rows_on_undo()
    {
        var binder = await BinderAsync();
        var box = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Box" })));
        var target = Id(await AddAsync(binder, 2, printing: First));
        var source = Id(await AddAsync(binder, 3, printing: Second, notes: "source"));
        var earlier = new DateTime(2020, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        await _api.WithDbAsync(async db =>
        {
            var from = await db.CollectionCards.SingleAsync(c => c.Id == source);
            from.AddedAt = earlier;
            from.StorageLocationId = box;
            from.Condition = "LP";
            from.TagsJson = """["Shared","red"]""";
            (await db.CollectionCards.SingleAsync(c => c.Id == target)).TagsJson = """["blue","shared"]""";
            return await db.SaveChangesAsync();
        });
        var before = await StoredRowsAsync(binder);
        Assert.Equal(2, before.Length);

        var response = await _http.PutAsJsonAsync($"{binder}/cards/{source}", new { quantity = 3, scryfallId = First });
        var result = await JsonAsync(response);
        var saved = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(target, saved.Id);
        Assert.Equal(5, saved.Quantity);
        Assert.Equal(box, saved.StorageLocationId);
        Assert.Equal(box, result.GetProperty("storageLocationId").GetGuid());
        Assert.Equal("source", saved.Notes);
        Assert.Equal("LP", saved.Condition);
        Assert.Equal(new[] { "blue", "shared", "red" }, JsonSerializer.Deserialize<string[]>(saved.TagsJson));
        Assert.Equal(earlier, saved.AddedAt);

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, binder, "edit"), null)).StatusCode);
        Assert.Equivalent(before, await StoredRowsAsync(binder), strict: true);
    }

    [Theory]
    [InlineData("collection", false)]
    [InlineData("collection", true)]
    [InlineData("wishlist", false)]
    public async Task Move_into_an_existing_row_fills_only_an_empty_non_wishlist_location(string kind, bool alreadyFiled)
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target", kind })));
        var target = $"/api/collections/{targetCollectionId}";
        var box = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Box" })));
        Guid? shelf = alreadyFiled ? Id(await JsonAsync(await _http.PostAsJsonAsync("/api/storage-locations", new { name = "Shelf" }))) : null;
        var from = Id(await JsonAsync(await _http.PostAsJsonAsync($"{source}/cards",
            new { oracleId = Bolt, scryfallId = First, quantity = 2, storageLocationId = box })));
        var to = Id(await JsonAsync(await _http.PostAsJsonAsync($"{target}/cards",
            new { oracleId = Bolt, scryfallId = First, quantity = 3, storageLocationId = shelf })));

        await JsonAsync(await _http.PostAsJsonAsync($"{source}/cards/{from}/move", new { targetCollectionId }));
        Assert.Empty(await StoredRowsAsync(source));
        var saved = Assert.Single(await StoredRowsAsync(target));
        Assert.Equal(to, saved.Id);
        Assert.Equal(5, saved.Quantity);
        Guid? expected = kind == "wishlist" ? null : shelf ?? box;
        Assert.Equal(expected, saved.StorageLocationId);
    }

    [Fact]
    public async Task Adding_an_unknown_printing_held_by_another_card_rejects_the_insert_without_changing_rows()
    {
        var binder = await BinderAsync();
        await AddAsync(binder, 2, printing: Unknown, language: "fr", oracleId: Ring);
        var before = Assert.Single(await StoredRowsAsync(binder));

        await ErrorAsync(await _http.PostAsJsonAsync($"{binder}/cards",
            new { oracleId = Bolt, scryfallId = Unknown, quantity = 3, board = "main", language = "fr" }),
            HttpStatusCode.Conflict, "That printing is already saved under a different card.");
        Assert.Equivalent(before, Assert.Single(await StoredRowsAsync(binder)), strict: true);
    }

    [Fact]
    public async Task Editing_an_unpinned_card_uses_its_default_details_without_looking_up_a_null_printing()
    {
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder, printing: null));

        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{binder}/cards/{id}", new { quantity = 2 }));
        AssertBoltEdit(edit, Assert.Single(await StoredRowsAsync(binder)), id, null);
    }

    [Fact]
    public async Task Repinning_to_an_unknown_printing_returns_the_cards_own_details()
    {
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder));

        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{binder}/cards/{id}",
            new { quantity = 2, scryfallId = Unknown }));
        AssertBoltEdit(edit, Assert.Single(await StoredRowsAsync(binder)), id, Unknown);
    }

    [Fact]
    public async Task Editing_a_row_stored_with_another_cards_printing_returns_its_own_details()
    {
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder));
        await _api.WithDbAsync(async db =>
        {
            (await db.CollectionCards.SingleAsync(c => c.Id == id)).ScryfallId = Other;
            return await db.SaveChangesAsync();
        });

        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{binder}/cards/{id}", new { quantity = 2 }));
        AssertBoltEdit(edit, Assert.Single(await StoredRowsAsync(binder)), id, Other);
    }

    private static void AssertBoltEdit(JsonElement edit, CollectionCard saved, Guid id, string? printing)
    {
        Assert.Equal(id, Id(edit));
        AssertRow(edit, "main", printing, 2, 0, 0);
        var details = edit.GetProperty("cardDetails");
        Assert.Equal(Bolt.ToUpperInvariant(), Text(details, "oracleId"));
        Assert.Equal("Lightning Bolt", Text(details, "name"));
        Assert.Equal("lea", Text(details, "setCode"));
        Assert.Equal(id, saved.Id);
        Assert.Equal(Bolt, saved.OracleId);
        Assert.Equal(printing, saved.ScryfallId);
        Assert.Equal((2, 0, 0), (saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));
    }

    [Fact]
    public async Task Collection_edit_of_a_deck_row_without_a_fold_keeps_an_explicit_null_summary()
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck));
        var collection = $"/api/collections/{deck.Split('/')[^1]}";
        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{collection}/cards/{row}", new { quantity = 2 }));
        AssertCollectionEditFields(edit, "summary");
        Assert.Equal(JsonValueKind.Null, edit.GetProperty("summary").ValueKind);
        Assert.Equal(2, Assert.Single(await StoredRowsAsync(deck)).Quantity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Binder_rejects_another_cards_printing_before_checking_its_finishes(int foil)
    {
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder));
        await ErrorAsync(await _http.PutAsJsonAsync($"{binder}/cards/{id}",
            new { quantity = 3, quantityFoil = foil, scryfallId = Other }),
            HttpStatusCode.BadRequest, "That printing belongs to a different card.");

        var saved = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(id, saved.Id);
        Assert.Equal(First, saved.ScryfallId);
        Assert.Equal((1, 0, 0), (saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repinning_to_an_unknown_printing_saved_under_another_card_leaves_both_rows_intact(bool deck)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var target = Id(await AddAsync(path, 2, printing: Unknown, oracleId: Ring));
        var source = Id(await AddAsync(path));
        await ErrorAsync(await _http.PutAsJsonAsync($"{path}/cards/{source}", new { quantity = 3, scryfallId = Unknown }),
            HttpStatusCode.Conflict, "That printing is already saved under a different card.");

        var rows = await StoredRowsAsync(path);
        Assert.Equal(2, rows.Length);
        var bolt = Assert.Single(rows, r => r.Id == source);
        Assert.Equal(Bolt, bolt.OracleId);
        Assert.Equal(First, bolt.ScryfallId);
        Assert.Equal(1, bolt.Quantity);
        var ring = Assert.Single(rows, r => r.Id == target);
        Assert.Equal(Ring, ring.OracleId);
        Assert.Equal(Unknown, ring.ScryfallId);
        Assert.Equal(2, ring.Quantity);

        // The same unknown id is still available in another language.
        var french = Id(await AddAsync(path, language: "fr"));
        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{path}/cards/{french}", new { quantity = 1, scryfallId = Unknown }));
        Assert.Equal(french, Id(edit));
        Assert.Equal(Unknown, Assert.Single(await StoredRowsAsync(path), r => r.Id == french).ScryfallId);
    }

    [Fact]
    public async Task Binder_refuses_a_board_change_and_deck_bulk_but_keeps_its_flat_edit_with_summary()
    {
        var binder = await BinderAsync();
        var id = Guid.Parse(binder.Split('/')[^1]);
        var row = Id(await AddAsync(binder));
        await ErrorAsync(await _http.PutAsJsonAsync($"{binder}/cards/{row}", new { quantity = 1, board = "maybe", seen = Seen() }),
            HttpStatusCode.BadRequest, "Only deck cards can change boards.");
        await ErrorAsync(await _http.PostAsJsonAsync($"/api/decks/{id}/cards/bulk", new { cardIds = new[] { row }, action = "remove" }),
            HttpStatusCode.NotFound, "Deck not found");
        var edit = await JsonAsync(await _http.PutAsJsonAsync($"{binder}/cards/{row}", new { quantity = 3, board = "main", seen = Seen(), scryfallId = Second }));
        AssertRow(edit, "main", Second, 3, 0, 0);
        Assert.Equal("leb", Text(edit.GetProperty("cardDetails"), "setCode"));
        var saved = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal(row, saved.Id);
        Assert.Equal(Second, saved.ScryfallId);
        Assert.Equal(3, saved.Quantity);
        Assert.Equal(1, edit.GetProperty("summary").GetProperty("totalRows").GetInt32());
        AssertCollectionEditFields(edit, "summary");
    }

    [Fact]
    public async Task Invalid_board_and_empty_or_negative_moves_are_rejected()
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck))}";
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync(path, new { quantity = 1, board = "commander", seen = Seen() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync(path, new { quantity = 0, board = "maybe", seen = Seen() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PutAsJsonAsync(path, new { quantity = -1, quantityFoil = 2, board = "maybe", seen = Seen() })).StatusCode);
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 1, 0, 0);
    }

    [Fact]
    public async Task Deck_bulk_move_rejects_the_whole_batch_when_another_card_holds_the_unknown_printing()
    {
        var deck = await DeckAsync();
        var valid = Id(await AddAsync(deck));
        var source = Id(await AddAsync(deck, 2, printing: Unknown));
        await AddAsync(deck, 3, board: "maybe", printing: Unknown, oracleId: Ring);
        var before = await StoredRowsAsync(deck);
        Assert.Equal(3, before.Length);

        await ErrorAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "maybe", cardIds = new[] { valid, source } }),
            HttpStatusCode.Conflict, "That printing is already saved under a different card.");

        Assert.Equivalent(before, await StoredRowsAsync(deck), strict: true);
    }

    [Fact]
    public async Task Deck_bulk_move_rejects_two_selected_cards_sharing_an_unknown_printing_on_different_boards()
    {
        var deck = await DeckAsync();
        var main = Id(await AddAsync(deck, 2, printing: Unknown));
        var side = Id(await AddAsync(deck, 3, board: "side", printing: Unknown, oracleId: Ring));
        var before = await StoredRowsAsync(deck);
        Assert.Equal(2, before.Length);

        await ErrorAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "maybe", cardIds = new[] { main, side } }),
            HttpStatusCode.Conflict, "That printing is already saved under a different card.");

        Assert.Equivalent(before, await StoredRowsAsync(deck), strict: true);
    }

    [Theory]
    [InlineData("bulk")]
    [InlineData("single")]
    [InlineData("merge")]
    public async Task Binder_transfer_leaves_both_binders_intact_when_another_card_holds_the_unknown_printing(string route)
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var target = $"/api/collections/{targetCollectionId}";
        var valid = Id(await AddAsync(source));
        var conflict = Id(await AddAsync(source, 2, printing: Unknown));
        await AddAsync(target, 3, printing: Unknown, oracleId: Ring);
        var sourceBefore = await StoredRowsAsync(source);
        var targetBefore = await StoredRowsAsync(target);
        Assert.Equal(2, sourceBefore.Length);
        Assert.Single(targetBefore);

        var response = route switch
        {
            "single" => await _http.PostAsJsonAsync($"{source}/cards/{conflict}/move", new { targetCollectionId }),
            "merge" => await _http.PostAsJsonAsync($"{target}/merge", new { sourceCollectionId = Guid.Parse(source.Split('/')[^1]) }),
            _ => await _http.PostAsJsonAsync($"{source}/cards/move", new { targetCollectionId, cardIds = new[] { valid, conflict } }),
        };
        await ErrorAsync(response, HttpStatusCode.Conflict, "That printing is already saved under a different card.");

        Assert.Equivalent(sourceBefore, await StoredRowsAsync(source), strict: true);
        Assert.Equivalent(targetBefore, await StoredRowsAsync(target), strict: true);
    }

    [Fact]
    public async Task Deck_bulk_move_keeps_the_unknown_printing_when_another_card_holds_it_in_a_different_language()
    {
        var deck = await DeckAsync();
        var source = Id(await AddAsync(deck, 2, printing: Unknown));
        var french = Id(await AddAsync(deck, 3, board: "maybe", printing: Unknown, language: "fr", oracleId: Ring));

        var result = await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "maybe", cardIds = new[] { source } }));
        var moved = Assert.Single(result.GetProperty("rows").EnumerateArray());
        Assert.Equal(source, Id(moved));
        AssertRow(moved, "maybe", Unknown, 2, 0, 0);
        var rows = await StoredRowsAsync(deck);
        Assert.Equal(2, rows.Length);
        var bolt = Assert.Single(rows, r => r.Id == source);
        var ring = Assert.Single(rows, r => r.Id == french);
        Assert.Equal((Bolt, Unknown, "maybe", "en", 2), (bolt.OracleId, bolt.ScryfallId, bolt.Board, bolt.Language, bolt.Quantity));
        Assert.Equal((Ring, Unknown, "maybe", "fr", 3), (ring.OracleId, ring.ScryfallId, ring.Board, ring.Language, ring.Quantity));
    }

    [Fact]
    public async Task Bulk_move_folds_two_selected_rows_once_leaving_other_languages_and_already_there_rows_alone()
    {
        var deck = await DeckAsync(Bolt);
        var main = Id(await AddAsync(deck, 2, 0, 1, printing: null));
        var side = Id(await AddAsync(deck, 1, 3, 0, "side", null));
        var french = Id(await AddAsync(deck, 4, board: "maybe", printing: null, language: "fr"));
        var response = await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "maybe", cardIds = new[] { main, side, french, side } });
        var result = await JsonAsync(response);
        var row = Assert.Single(result.GetProperty("rows").EnumerateArray());
        AssertRow(row, "maybe", null, 3, 3, 1);
        Assert.Equal(main, Id(row));
        Assert.Equal(side, Assert.Single(result.GetProperty("removedIds").EnumerateArray()).GetGuid());
        Assert.Equal(Bolt, Assert.Single(result.GetProperty("clearedCommanders").EnumerateArray()).GetString());
        var saved = await ReadAsync(deck);
        Assert.Null(Text(saved, "commanderOracleId"));
        Assert.Equal(2, Rows(saved).Length);
        AssertRow(Assert.Single(Rows(saved), r => Id(r) == french), "maybe", null, 4, 0, 0);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "move"), null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(restored, "commanderOracleId"));
        AssertRow(Assert.Single(Rows(restored), r => Id(r) == main), "main", null, 2, 0, 1);
        AssertRow(Assert.Single(Rows(restored), r => Id(r) == side), "side", null, 1, 3, 0);
    }

    [Fact]
    public async Task Bulk_move_to_main_leaves_a_seeded_commander_row_alone_and_keeps_the_commander()
    {
        var deck = await DeckAsync(Bolt);
        var commander = Id(await AddAsync(deck, 1, 0, 2, "side"));
        await SeedCommanderAsync(commander);
        var side = Id(await AddAsync(deck, 1, 1, board: "side"));
        var result = await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "main", cardIds = new[] { commander, side } }));
        Assert.Empty(result.GetProperty("clearedCommanders").EnumerateArray());
        Assert.Empty(result.GetProperty("removedIds").EnumerateArray());
        var row = Assert.Single(result.GetProperty("rows").EnumerateArray());
        Assert.Equal(side, Id(row));
        AssertRow(row, "main", First, 1, 1, 0);
        Assert.Equal("commander", await StoredBoardAsync(commander));
        Assert.Equal("main", await StoredBoardAsync(side));
        Assert.Equal(Bolt, Text(await ReadAsync(deck), "commanderOracleId"));
    }

    [Fact]
    public async Task Bulk_remove_keeps_both_commanders_and_undo_restores_the_rows()
    {
        var deck = await DeckAsync(Bolt, Ring);
        var first = Id(await AddAsync(deck));
        var second = Id(await AddAsync(deck, 2, printing: Other, oracleId: Ring));
        await SeedCommanderAsync(second);
        var response = await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { cardIds = new[] { first, second }, action = "remove" });
        var result = await JsonAsync(response);
        Assert.Empty(result.GetProperty("rows").EnumerateArray());
        Assert.Equal([first, second], result.GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Empty(result.GetProperty("clearedCommanders").EnumerateArray());
        var saved = await ReadAsync(deck);
        Assert.Empty(Rows(saved));
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        Assert.Equal(Ring, Text(saved, "secondaryCommanderOracleId"));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "remove"), null)).StatusCode);
        var restored = Rows(await ReadAsync(deck));
        AssertRow(Assert.Single(restored, r => Id(r) == first), "main", First, 1, 0, 0);
        AssertRow(Assert.Single(restored, r => Id(r) == second), "main", Other, 2, 0, 0);
        Assert.Equal("commander", await StoredBoardAsync(second));
    }

    [Fact]
    public async Task Bulk_move_clears_only_the_secondary_and_undo_restores_both_rows_and_the_pair()
    {
        var deck = await DeckAsync(Bolt, Ring);
        var first = Id(await AddAsync(deck, board: "side"));
        var second = Id(await AddAsync(deck, 2, printing: Other, oracleId: Ring));
        await SeedCommanderAsync(second);
        var response = await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { cardIds = new[] { first, second }, action = "move", board = "maybe" });
        var result = await JsonAsync(response);
        Assert.Equal(2, result.GetProperty("rows").GetArrayLength());
        Assert.Empty(result.GetProperty("removedIds").EnumerateArray());
        Assert.Equal(Ring, Assert.Single(result.GetProperty("clearedCommanders").EnumerateArray()).GetString());
        var saved = await ReadAsync(deck);
        AssertRow(Assert.Single(Rows(saved), r => Id(r) == first), "maybe", First, 1, 0, 0);
        AssertRow(Assert.Single(Rows(saved), r => Id(r) == second), "maybe", Other, 2, 0, 0);
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        Assert.Null(Text(saved, "secondaryCommanderOracleId"));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "move"), null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(restored, "commanderOracleId"));
        Assert.Equal(Ring, Text(restored, "secondaryCommanderOracleId"));
        AssertRow(Assert.Single(Rows(restored), r => Id(r) == first), "side", First, 1, 0, 0);
        AssertRow(Assert.Single(Rows(restored), r => Id(r) == second), "main", Other, 2, 0, 0);
        Assert.Equal("commander", await StoredBoardAsync(second));
    }

    [Fact]
    public async Task Missing_selection_rejects_the_entire_batch_without_an_undo_record()
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck));
        var count = await _api.WithDbAsync(db => db.CollectionUndos.CountAsync());
        await ErrorAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk", new { action = "remove", cardIds = new[] { id, Guid.NewGuid() } }),
            HttpStatusCode.NotFound, "One or more cards no longer exist.");
        var saved = await ReadAsync(deck);
        Assert.Equal(id, Id(Assert.Single(Rows(saved))));
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        Assert.Equal(count, await _api.WithDbAsync(db => db.CollectionUndos.CountAsync()));
    }

    [Fact]
    public async Task Bulk_validates_the_action_board_and_raw_selection_length_before_deduplication()
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck));
        var path = $"{deck}/cards/bulk";
        var cardIds = new[] { id };
        await ErrorAsync(await _http.PostAsJsonAsync(path, new { action = "move", cardIds }),
            HttpStatusCode.BadRequest, "Choose a board to move the cards to.");
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync(path, new { action = "move", board = "other", cardIds })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync(path, new { action = "copy", cardIds })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync(path, new { action = "remove", cardIds = Array.Empty<Guid>() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsJsonAsync(path, new { action = "remove", cardIds = Enumerable.Repeat(id, 501) })).StatusCode);
        var result = await JsonAsync(await _http.PostAsJsonAsync(path, new { action = "remove", cardIds = Enumerable.Repeat(id, 500) }));
        Assert.Equal(id, Assert.Single(result.GetProperty("removedIds").EnumerateArray()).GetGuid());
    }

    [Fact]
    public async Task Another_users_deck_is_not_found_on_all_three_routes()
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck));
        using var stranger = Client(_host);
        await RegisterAsync(stranger, "reader");
        await ErrorAsync(await stranger.PutAsJsonAsync($"{deck}/cards/{id}", new { quantity = 2, board = "side", seen = Seen(9) }),
            HttpStatusCode.NotFound, "Collection not found.");
        await ErrorAsync(await stranger.DeleteAsync($"{deck}/cards/{id}"), HttpStatusCode.NotFound, "Collection not found.");
        await ErrorAsync(await stranger.PostAsJsonAsync($"{deck}/cards/bulk", new { action = "remove", cardIds = new[] { id } }),
            HttpStatusCode.NotFound, "Collection not found.");
        AssertRow(Assert.Single(Rows(await ReadAsync(deck))), "main", First, 1, 0, 0);
    }

    [Fact]
    public async Task Last_main_copy_leaving_clears_the_primary_and_undo_restores_it()
    {
        var deck = await DeckAsync(Bolt, Ring);
        var id = Id(await AddAsync(deck));
        var response = await _http.PutAsJsonAsync($"{deck}/cards/{id}", new { board = "side", seen = Seen(), quantity = 1 });
        var result = await JsonAsync(response);
        Assert.Equal(Bolt, Assert.Single(result.GetProperty("clearedCommanders").EnumerateArray()).GetString());
        var saved = await ReadAsync(deck);
        Assert.Null(Text(saved, "commanderOracleId"));
        Assert.Equal(Ring, Text(saved, "secondaryCommanderOracleId"));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "edit"), null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(restored, "commanderOracleId"));
        Assert.Equal(Ring, Text(restored, "secondaryCommanderOracleId"));
        AssertRow(Assert.Single(Rows(restored)), "main", First, 1, 0, 0);
    }

    [Fact]
    public async Task Commander_to_main_then_moving_another_printing_away_keeps_the_designation()
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck));
        await SeedCommanderAsync(id);
        var main = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{id}", new { board = "main", seen = Seen(), quantity = 1 }));
        AssertRow(main, "main", First, 1, 0, 0);
        Assert.Empty(main.GetProperty("clearedCommanders").EnumerateArray());
        Assert.Equal(Bolt, Text(await ReadAsync(deck), "commanderOracleId"));
        var other = Id(await AddAsync(deck, printing: Second));
        var move = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{other}", new { board = "side", seen = Seen(), quantity = 1 }));
        Assert.Empty(move.GetProperty("clearedCommanders").EnumerateArray());
        Assert.Equal(Bolt, Text(await ReadAsync(deck), "commanderOracleId"));
    }

    private Task<(int Events, int Revisions, int Undos)> ChangeCountsAsync() =>
        _api.WithDbAsync(async db => (await db.CollectionCardEvents.CountAsync(),
            await db.DeckHistory.CountAsync(), await db.CollectionUndos.CountAsync()));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bulk_remove_rejects_an_intervening_add_and_accepts_the_refreshed_selection(bool deck)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var id = Id(await AddAsync(path, printing: AllFinishesA));
        var other = Id(await AddAsync(path, printing: Other, oracleId: Ring));
        var body = new { action = "remove", cardIds = new[] { other, id }, seen = new[] { Seen(), Seen() } };
        Assert.Equal(id, Id(await AddAsync(path, 0, 0, 1, printing: AllFinishesA)));
        var before = await ChangeCountsAsync();
        var url = $"{path}/cards/bulk";
        await ErrorAsync(await _http.PostAsJsonAsync(url, body), HttpStatusCode.Conflict, "Some cards changed. Reload and try again.");
        Assert.Equal(before, await ChangeCountsAsync());
        Assert.Equal(1, (await StoredRowsAsync(path)).Single(c => c.Id == id).QuantityEtched);
        using var retry = await _http.PostAsJsonAsync(url, body with { seen = new[] { Seen(), Seen(1, 0, 1) } });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Empty(await StoredRowsAsync(path));
    }

    /// <summary>A row can hold more of a finish than one request may set, after a second add or a move
    /// (#997). The snapshot of such a row is compared, not refused.</summary>
    [Theory]
    [InlineData(true, "bulk")]
    [InlineData(false, "bulk")]
    [InlineData(true, "move many")]
    [InlineData(false, "move many")]
    [InlineData(true, "move one")]
    [InlineData(false, "move one")]
    [InlineData(true, "delete")]
    [InlineData(false, "delete")]
    public async Task A_row_holding_more_than_the_add_limit_is_compared_not_refused(bool deck, string action)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var target = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var id = Id(await AddAsync(path, 9999, 9999, 9999, printing: AllFinishesA));
        Assert.Equal(id, Id(await AddAsync(path, 1, 2, 3, printing: AllFinishesA)));
        var collectionRoute = $"/api/collections/{path.Split('/')[^1]}/cards";
        Task<HttpResponseMessage> Send(int foil) => action switch
        {
            "bulk" => _http.PostAsJsonAsync($"{path}/cards/bulk",
                new { action = "remove", cardIds = new[] { id }, seen = new[] { Seen(10000, foil, 10002) } }),
            "move many" => _http.PostAsJsonAsync($"{collectionRoute}/move",
                new { targetCollectionId = target, cardIds = new[] { id }, seen = new[] { Seen(10000, foil, 10002) } }),
            "move one" => _http.PostAsJsonAsync($"{collectionRoute}/{id}/move",
                new { targetCollectionId = target, seen = Seen(10000, foil, 10002) }),
            _ => _http.DeleteAsync($"{path}/cards/{id}?seen.board=main&seen.quantity=10000&seen.quantityFoil={foil}&seen.quantityEtched=10002"),
        };

        await ErrorAsync(await Send(10000), HttpStatusCode.Conflict,
            action is "bulk" or "move many" ? "Some cards changed. Reload and try again." : "This card changed. Reload and try again.");
        using var response = await Send(10001);

        response.EnsureSuccessStatusCode();
        Assert.Empty(await StoredRowsAsync(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_checked_move_pairs_one_snapshot_with_each_id_over_http(bool deck)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var target = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var id = Id(await AddAsync(path, 2));
        var url = $"/api/collections/{path.Split('/')[^1]}/cards/move";
        var before = await ChangeCountsAsync();
        foreach (var seen in new object?[][] { [], [null], [Seen(2), Seen(2)] })
        {
            await ErrorAsync(await _http.PostAsJsonAsync(url, new { targetCollectionId = target, cardIds = new[] { id }, seen }),
                HttpStatusCode.BadRequest, "Include one snapshot per selected card.");
        }
        // A repeated id is compared against each of its snapshots.
        await ErrorAsync(await _http.PostAsJsonAsync(url, new { targetCollectionId = target, cardIds = new[] { id, id }, seen = new[] { Seen(2), Seen(1) } }),
            HttpStatusCode.Conflict, "Some cards changed. Reload and try again.");
        Assert.Equal(before, await ChangeCountsAsync());

        using var moved = await _http.PostAsJsonAsync(url, new { targetCollectionId = target, cardIds = new[] { id, id }, seen = new[] { Seen(2), Seen(2) } });
        Assert.Equal(2, (await JsonAsync(moved)).GetProperty("copiesTransferred").GetInt32());
        Assert.Empty(await StoredRowsAsync(path));

        var undo = Assert.Single(moved.Headers.GetValues("X-Compleat-Undo"));
        (await _http.PostAsync("/api/collections/undo/" + undo, null)).EnsureSuccessStatusCode();
        var restored = Assert.Single(await StoredRowsAsync(path));
        Assert.Equal((id, 2), (restored.Id, restored.Quantity));
        Assert.Empty(await StoredRowsAsync($"/api/collections/{target}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bulk_snapshot_with_a_missing_count_reads_as_zero_and_is_compared(bool deck)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var id = Id(await AddAsync(path, 2));
        var url = $"{path}/cards/bulk";

        await ErrorAsync(await _http.PostAsJsonAsync(url, new { action = "remove", cardIds = new[] { id }, seen = new[] { new { board = "main" } } }),
            HttpStatusCode.Conflict, "Some cards changed. Reload and try again.");

        Assert.Equal(2, Assert.Single(await StoredRowsAsync(path)).Quantity);
    }

    [Theory]
    [InlineData(true, 1, 0, 0)]
    [InlineData(false, 1, 0, 0)]
    [InlineData(true, 0, 1, 0)]
    [InlineData(false, 0, 0, 1)]
    public async Task Stale_delete_preserves_the_other_tabs_add_and_its_undo(bool deck, int normal, int foil, int etched)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var id = Id(await AddAsync(path, printing: AllFinishesA));
        var add = await _http.PostAsJsonAsync($"{path}/cards", new
        {
            oracleId = Bolt,
            scryfallId = AllFinishesA,
            quantity = normal,
            quantityFoil = foil,
            quantityEtched = etched,
        });
        Assert.Equal(id, Id(await JsonAsync(add)));
        var token = Assert.Single(add.Headers.GetValues("X-Compleat-Undo"));
        var before = await ChangeCountsAsync();

        var url = $"{path}/cards/{id}?seen.board=main&seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=0";
        await ErrorAsync(await _http.DeleteAsync(url), HttpStatusCode.Conflict, "This card changed. Reload and try again.");
        Assert.Equal(before, await ChangeCountsAsync());
        var saved = Assert.Single(await StoredRowsAsync(path));
        Assert.Equal((id, 1 + normal, foil, etched), (saved.Id, saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));

        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync($"/api/collections/undo/{token}", null)).StatusCode);
        var restored = Assert.Single(await StoredRowsAsync(path));
        Assert.Equal((id, 1, 0, 0), (restored.Id, restored.Quantity, restored.QuantityFoil, restored.QuantityEtched));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_requires_the_displayed_board_and_accepts_matching_counts_at_the_limit(bool deck)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var id = Id(await AddAsync(path, 9999, 9999, 9999, printing: AllFinishesA));
        if (deck)
            await SeedCommanderAsync(id);
        var url = $"{path}/cards/{id}?seen.quantity=9999&seen.quantityFoil=9999&seen.quantityEtched=9999";
        await ErrorAsync(await _http.DeleteAsync(url + "&seen.board=side"),
            HttpStatusCode.Conflict, "This card changed. Reload and try again.");

        var response = await _http.DeleteAsync(url + "&seen.board=main");
        Assert.Equal(deck ? HttpStatusCode.NoContent : HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await StoredRowsAsync(path));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, path, "remove"), null)).StatusCode);
        var restored = Assert.Single(await StoredRowsAsync(path));
        Assert.Equal((id, deck ? "commander" : "main", 9999, 9999, 9999),
            (restored.Id, restored.Board, restored.Quantity, restored.QuantityFoil, restored.QuantityEtched));
    }

    [Theory]
    [InlineData("seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=1&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=1&seen.quantityFoil=0")]
    [InlineData("seen.board=commander&seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=-1&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=2147483648&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=1&seen.quantityFoil=-1&seen.quantityEtched=0")]
    [InlineData("seen.board=main&seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=-1")]
    [InlineData("seen=%7B%22board%22:%22main%22%7D")]
    [InlineData("SEEN.qty=1")]
    [InlineData("query=x&seen.board=main&seen.quantity=1&seen.quantityFoil=0&seen.quantityEtched=0")]
    [InlineData("seen=x", true)]
    public async Task Partial_or_invalid_delete_check_never_defaults_to_a_removal(string query, bool deck = false)
    {
        var path = deck ? await DeckAsync() : await BinderAsync();
        var id = Id(await AddAsync(path));
        var before = await ChangeCountsAsync();
        var response = await _http.DeleteAsync($"{path}/cards/{id}?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equal(before, await ChangeCountsAsync());
        Assert.Equal(id, Assert.Single(await StoredRowsAsync(path)).Id);
    }

    [Fact]
    public async Task Whole_row_move_can_require_the_counts_shown_before_an_add()
    {
        var source = await BinderAsync();
        var targetCollectionId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var target = $"/api/collections/{targetCollectionId}";
        var id = Id(await AddAsync(source));
        Assert.Equal(id, Id(await AddAsync(source)));
        var url = $"{source}/cards/{id}/move";
        var before = await ChangeCountsAsync();
        await ErrorAsync(await _http.PostAsJsonAsync(url, new { targetCollectionId, seen = Seen(1) }),
            HttpStatusCode.Conflict, "This card changed. Reload and try again.");
        Assert.Equal(before, await ChangeCountsAsync());
        Assert.Equal(2, Assert.Single(await StoredRowsAsync(source)).Quantity);
        Assert.Empty(await StoredRowsAsync(target));

        await JsonAsync(await _http.PostAsJsonAsync(url, new { targetCollectionId, seen = Seen(2) }));
        Assert.Empty(await StoredRowsAsync(source));
        Assert.Equal(2, Assert.Single(await StoredRowsAsync(target)).Quantity);
    }

    [Fact]
    public async Task Single_delete_preserves_the_commander_and_undo_restores_the_card()
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck, 1, 2, 3));
        var response = await _http.DeleteAsync($"{deck}/cards/{id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var saved = await ReadAsync(deck);
        Assert.Empty(Rows(saved));
        Assert.Equal(Bolt, Text(saved, "commanderOracleId"));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"{deck}/cards/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, deck, "remove"), null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal(Bolt, Text(restored, "commanderOracleId"));
        var row = Assert.Single(Rows(restored));
        Assert.Equal(id, Id(row));
        AssertRow(row, "main", First, 1, 2, 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Undo_refuses_a_newer_change_to_either_commander(bool primary)
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck));
        var response = await _http.PutAsJsonAsync($"{deck}/cards/{id}", new { board = "maybe", seen = Seen(), quantity = 1 });
        var undo = UndoPath(response, deck, "edit");
        object change = primary ? new { commanderOracleId = Ring } : new { secondaryCommanderOracleId = Ring };
        await JsonAsync(await _http.PutAsJsonAsync(deck, change));
        await ErrorAsync(await _http.PostAsync(undo, null), HttpStatusCode.Conflict, "The deck's commanders changed after the action.");
        var saved = await ReadAsync(deck);
        AssertRow(Assert.Single(Rows(saved)), "maybe", First, 1, 0, 0);
        Assert.Equal(Ring, Text(saved, primary ? "commanderOracleId" : "secondaryCommanderOracleId"));
    }

    [Fact]
    public async Task Undo_of_a_stored_version_two_delete_without_commander_fields_preserves_a_later_designation()
    {
        var deck = await DeckAsync(Bolt);
        var id = Id(await AddAsync(deck));
        var response = await _http.DeleteAsync($"{deck}/cards/{id}");
        var path = UndoPath(response, deck, "remove");
        var token = Guid.Parse(path.Split('/')[^1]);
        await _api.WithDbAsync(async db =>
        {
            var undo = await db.CollectionUndos.SingleAsync(u => u.Id == token);
            var state = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(undo.BeforeJson)!;
            Assert.Equal(2, state["Version"].GetInt32());
            state.Remove("CommanderChanges");
            undo.BeforeJson = JsonSerializer.Serialize(state);
            return await db.SaveChangesAsync();
        });
        await JsonAsync(await _http.PutAsJsonAsync(deck, new { commanderOracleId = Ring }));
        _api.UndoClock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(path, null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal(Ring, Text(restored, "commanderOracleId"));
        Assert.Equal(id, Id(Assert.Single(Rows(restored))));
    }

    [Fact]
    public async Task A_card_delete_expires_at_exactly_five_seconds()
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck));
        var path = UndoPath(await _http.DeleteAsync($"{deck}/cards/{id}"), deck, "remove");

        _api.UndoClock.Advance(TimeSpan.FromSeconds(5));

        await ErrorAsync(await _http.PostAsync(path, null), HttpStatusCode.Conflict, "The undo window has ended.");
        Assert.Empty(Rows(await ReadAsync(deck)));
    }

    private Task<string> StoredFinishesAsync(Guid id) =>
        _api.WithDbAsync(async db => (await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == id)).FinishMetadataJson);

    private async Task<DateTime> UpdatedAtAsync(string deck) => (await ReadAsync(deck)).GetProperty("updatedAt").GetDateTime();

    [Theory]
    [InlineData(1, 2, 2)]
    [InlineData(2, 1, 2)]
    [InlineData(2, 2, 1)]
    public async Task Move_short_of_any_one_finish_leaves_a_remainder(int quantity, int quantityFoil, int quantityEtched)
    {
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck, 2, 2, 2));
        var result = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{id}",
            new { board = "side", seen = Seen(2, 2, 2), quantity, quantityFoil, quantityEtched }));
        AssertRow(result, "side", First, quantity, quantityFoil, quantityEtched);
        AssertRow(result.GetProperty("remainder"), "main", First, 2 - quantity, 2 - quantityFoil, 2 - quantityEtched);
    }

    [Fact]
    public async Task Plain_edit_dates_and_prices_a_new_finish_and_forgets_an_emptied_one()
    {
        var deck = await DeckAsync();
        var path = $"{deck}/cards/{Id(await AddAsync(deck))}";
        var withFoil = await JsonAsync(await _http.PutAsJsonAsync(path, new { quantity = 1, quantityFoil = 1 }));
        Assert.Equal(9m, withFoil.GetProperty("finishData").GetProperty("foil").GetProperty("priceAtAdd").GetDecimal());
        var foilOnly = await JsonAsync(await _http.PutAsJsonAsync(path, new { quantity = 0, quantityFoil = 1 }));
        Assert.DoesNotContain("nonfoil", await StoredFinishesAsync(Id(foilOnly)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_move_folds_into_an_unselected_row_of_this_deck_only(bool otherDeckFirst)
    {
        var deck = await DeckAsync();
        async Task<string> OtherAsync()
        {
            var other = $"/api/decks/{Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Other" })))}";
            await AddAsync(other, 9, board: "side");
            return other;
        }
        var before = otherDeckFirst ? await OtherAsync() : null;
        var target = Id(await AddAsync(deck, 2, board: "side"));
        var maybe = Id(await AddAsync(deck, 4, board: "maybe"));
        var source = Id(await AddAsync(deck, 1));
        var otherDeck = before ?? await OtherAsync();

        var result = await JsonAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk",
            new { action = "move", board = "side", cardIds = new[] { source } }));

        Assert.Equal(target, Id(Assert.Single(result.GetProperty("rows").EnumerateArray())));
        var rows = Rows(await ReadAsync(deck));
        Assert.Equal(2, rows.Length);
        AssertRow(Assert.Single(rows, r => Id(r) == target), "side", First, 3, 0, 0);
        AssertRow(Assert.Single(rows, r => Id(r) == maybe), "maybe", First, 4, 0, 0);
        AssertRow(Assert.Single(Rows(await ReadAsync(otherDeck))), "side", First, 9, 0, 0);
    }

    [Fact]
    public async Task Bulk_stamps_the_deck_only_when_a_row_changes()
    {
        var deck = await DeckAsync();
        var moved = Id(await AddAsync(deck));
        var removed = Id(await AddAsync(deck, printing: Second));
        Task<HttpResponseMessage> BulkAsync(string action, Guid id) =>
            _http.PostAsJsonAsync($"{deck}/cards/bulk", new { action, board = "side", cardIds = new[] { id } });

        var start = await UpdatedAtAsync(deck);
        await JsonAsync(await BulkAsync("move", moved));
        var afterMove = await UpdatedAtAsync(deck);
        Assert.True(afterMove > start);
        await JsonAsync(await BulkAsync("move", moved));
        Assert.Equal(afterMove, await UpdatedAtAsync(deck));
        await JsonAsync(await BulkAsync("remove", removed));
        Assert.True(await UpdatedAtAsync(deck) > afterMove);
    }

    [Fact]
    public async Task A_commander_printing_left_on_main_keeps_the_designation_but_another_decks_copy_does_not()
    {
        var deck = await DeckAsync(Bolt);
        var first = Id(await AddAsync(deck));
        var second = Id(await AddAsync(deck, printing: Second));
        var other = $"/api/decks/{Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Other" })))}";
        await AddAsync(other);

        var one = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{first}", new { board = "side", seen = Seen(), quantity = 1 }));
        Assert.Empty(one.GetProperty("clearedCommanders").EnumerateArray());
        var last = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{second}", new { board = "maybe", seen = Seen(), quantity = 1 }));
        Assert.Equal(Bolt, Assert.Single(last.GetProperty("clearedCommanders").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task A_missing_deck_card_is_reported_by_name()
    {
        var deck = await DeckAsync();
        await ErrorAsync(await _http.PutAsJsonAsync($"{deck}/cards/{Guid.NewGuid()}", new { quantity = 1 }),
            HttpStatusCode.NotFound, "Collection card not found");
    }

    [Fact]
    public Task Parallel_relative_moves_and_adds_apply_one_move_per_snapshot_and_keep_every_addition() =>
        WithFileDatabaseAsync(async http =>
        {
            var deck = Id(await JsonAsync(await http.PostAsJsonAsync("/api/decks", new { name = "Race" })));
            var path = $"/api/decks/{deck}/cards";
            var id = Id(await JsonAsync(await http.PostAsJsonAsync(path, new { oracleId = Bolt, scryfallId = First, quantity = 8 })));

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = Enumerable.Range(0, 16).Select(async i =>
            {
                await start.Task;
                return i % 2 == 0
                    ? await http.PutAsJsonAsync($"{path}/{id}", new { board = "side", seen = Seen(8), quantity = 1 })
                    : await http.PostAsJsonAsync(path, new { oracleId = Bolt, scryfallId = First, board = "side", quantity = 1 });
            }).ToArray();
            start.SetResult();
            var answers = await Task.WhenAll(requests);
            var moves = answers.Where((_, i) => i % 2 == 0).ToArray();
            Assert.Single(moves, answer => answer.StatusCode == HttpStatusCode.OK);
            foreach (var rejected in moves.Where(answer => answer.StatusCode != HttpStatusCode.OK))
                await ErrorAsync(rejected, HttpStatusCode.Conflict, "This card changed. Reload and try again.");
            Assert.All(answers.Where((_, i) => i % 2 != 0), answer => Assert.True(answer.IsSuccessStatusCode, answer.StatusCode.ToString()));
            var rows = Rows(await http.GetFromJsonAsync<JsonElement>($"/api/decks/{deck}"));
            Assert.Equal(2, rows.Length);
            AssertRow(Assert.Single(rows, r => Id(r) == id), "main", First, 7, 0, 0);
            AssertRow(Assert.Single(rows, r => Id(r) != id), "side", First, 9, 0, 0);
            Assert.All(rows, row => Assert.Equal("en", Text(row, "language")));
        });

    [Fact]
    public Task Racing_bulk_and_partial_moves_conserve_every_finish_on_separate_sqlite_connections() =>
        WithFileDatabaseAsync(async http =>
        {
            for (var i = 0; i < 20; i++)
            {
                var deck = Id(await JsonAsync(await http.PostAsJsonAsync("/api/decks", new { name = $"Race {i}" })));
                var path = $"/api/decks/{deck}/cards";
                var id = Id(await JsonAsync(await http.PostAsJsonAsync(path,
                    new { oracleId = Bolt, scryfallId = First, quantity = 4, quantityFoil = 2, quantityEtched = 1 })));

                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<HttpResponseMessage> MoveAsync(bool bulk)
                {
                    await start.Task;
                    return bulk
                        ? await http.PostAsJsonAsync($"{path}/bulk", new { action = "move", board = "side", cardIds = new[] { id } })
                        : await http.PutAsJsonAsync($"{path}/{id}", new { board = "side", seen = Seen(4, 2, 1), quantity = 1 });
                }

                var whole = MoveAsync(true);
                var split = MoveAsync(false);
                start.SetResult();
                var answers = await Task.WhenAll(whole, split);

                // Bulk first keeps the id. Split first creates the row the remainder folds into.
                var row = Assert.Single(Rows(await http.GetFromJsonAsync<JsonElement>($"/api/decks/{deck}")));
                AssertRow(row, "side", First, 4, 2, 1);
                Assert.Equal(HttpStatusCode.OK, answers[0].StatusCode);
                if (Id(row) == id)
                    await ErrorAsync(answers[1], HttpStatusCode.Conflict, "This card changed. Reload and try again.");
                else
                {
                    var moved = await JsonAsync(answers[1]);
                    Assert.Equal(Id(row), Id(moved));
                    AssertRow(moved, "side", First, 1, 0, 0);
                    AssertRow(moved.GetProperty("remainder"), "main", First, 3, 2, 1);
                }
            }
        });

    private async Task WithFileDatabaseAsync(Func<HttpClient, Task> run)
    {
        var folder = Directory.CreateTempSubdirectory("deck-edit-");
        try
        {
            var file = Path.Combine(folder.FullName, "deck.db");
            using var host = _host.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
                services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={file};Pooling=False"));
            }));
            using var http = Client(host);
            await RegisterAsync(http, "parallel");
            Assert.True(File.Exists(file));
            await run(http);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}

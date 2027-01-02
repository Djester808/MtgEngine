using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>DeckCategoriesController, DeckCategoryService, DeckCategoryRules, DeckLibraryService,
/// CollectionService, CollectionMutationUndoService, DomainMapper, DeckExportService and ForumService over HTTP.</summary>
public sealed partial class DeckCardEditTests
{
    private async Task<Guid> Category(string deck, string name)
    {
        using var response = await _http.PostAsJsonAsync($"{deck}/categories", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Id(await JsonAsync(response));
    }

    private Task<HttpResponseMessage> Assign(string deck, Guid[] cardIds, Guid[] categoryIds, string action = "set") =>
        _http.PutAsJsonAsync($"{deck}/categories/cards", new { cardIds, categoryIds, action });

    private static Guid[] Categories(JsonElement row) => row.GetProperty("categoryIds").Deserialize<Guid[]>()!;
    private static JsonElement RowById(JsonElement deck, Guid id) => Assert.Single(Rows(deck), r => Id(r) == id);

    [Fact]
    public async Task Batch_add_and_remove_preserve_each_main_choice_and_old_clients_keep_the_ids()
    {
        var deck = await DeckAsync();
        var main = Id(await AddAsync(deck));
        var maybe = Id(await AddAsync(deck, board: "maybe"));
        var a = await Category(deck, "Ramp");
        var b = await Category(deck, "Combo");
        var c = await Category(deck, "Backup");
        var path = $"{deck}/categories";
        (await _http.PutAsJsonAsync($"{path}/cards", new { cardIds = new[] { main }, categoryIds = new[] { b, a } })).EnsureSuccessStatusCode();
        (await Assign(deck, [maybe], [a])).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await Assign(deck, [main, maybe], [a, c], "add")).StatusCode);
        (await _http.PutAsJsonAsync($"{path}/{a}", new { name = "Mana" })).EnsureSuccessStatusCode();
        var edited = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{main}", new { quantity = 2 }));
        Assert.Equal([b, a, c], Categories(edited));
        var detail = await JsonAsync(await _http.PutAsJsonAsync(deck, new { name = "Legacy edit" }));
        Assert.Equal([b, a, c], Categories(RowById(detail, main)));
        Assert.Equal([a, c], Categories(RowById(detail, maybe)));
        (await Assign(deck, [main, maybe], [a], "remove")).EnsureSuccessStatusCode();
        var after = await ReadAsync(deck);
        Assert.Equal([b, c], Categories(RowById(after, main)));
        Assert.Equal([c], Categories(RowById(after, maybe)));
        (await _http.DeleteAsync($"{path}/{b}")).EnsureSuccessStatusCode();
        var remaining = await ReadAsync(deck);
        Assert.Equal(2, Rows(remaining).Length);
        Assert.Equal([c], Categories(RowById(remaining, main)));
        Assert.Equal([c], Categories(RowById(remaining, maybe)));
        (await Assign(deck, [main, maybe], [])).EnsureSuccessStatusCode();
        var cleared = Rows(await ReadAsync(deck));
        Assert.Equal(2, cleared.Length);
        Assert.All(cleared, r => Assert.Empty(Categories(r)));
    }

    [Fact]
    public async Task Bad_members_and_overflow_reject_the_entire_batch_and_fold()
    {
        var deck = await DeckAsync();
        var first = Id(await AddAsync(deck));
        var second = Id(await AddAsync(deck, board: "maybe"));
        var other = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Other" })));
        var foreign = await Category($"/api/decks/{other}", "Other");
        var elsewhere = Id(await AddAsync($"/api/decks/{other}"));
        var ids = new List<Guid>();
        for (var i = 0; i < 11; i++)
            ids.Add(await Category(deck, $"Group {i}"));
        (await Assign(deck, [second], [.. ids.Take(10)])).EnsureSuccessStatusCode();
        (await Assign(deck, [second], [ids[9]], "add")).EnsureSuccessStatusCode();
        (await Assign(deck, [.. Enumerable.Repeat(first, 500)], [ids[10]])).EnsureSuccessStatusCode();
        await ErrorAsync(await Assign(deck, [first, elsewhere], []), HttpStatusCode.NotFound, "One or more cards no longer exist.");
        await ErrorAsync(await Assign(deck, [first], [foreign]), HttpStatusCode.NotFound, "Category not found");
        await ErrorAsync(await Assign(deck, [first], [ids[0], ids[0]]), HttpStatusCode.BadRequest, "Choose each category only once.");
        const string limit = "A card can have up to 10 categories.";
        await ErrorAsync(await Assign(deck, [first, second], [ids[1], ids[10]], "add"), HttpStatusCode.Conflict, limit);
        await ErrorAsync(await _http.PostAsJsonAsync($"{deck}/cards/bulk", new { cardIds = new[] { first }, board = "maybe", action = "move" }),
            HttpStatusCode.Conflict, limit);
        var detail = await ReadAsync(deck);
        Assert.Equal([ids[10]], Categories(RowById(detail, first)));
        Assert.Equal(ids.Take(10), Categories(RowById(detail, second)));
        Assert.Equal(1, RowById(detail, second).GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task Splits_keep_categories_folds_keep_the_target_first_and_undo_restores_both_orders()
    {
        var deck = await DeckAsync();
        var main = Id(await AddAsync(deck, 2));
        var side = Id(await AddAsync(deck, board: "side"));
        var a = await Category(deck, "A");
        var b = await Category(deck, "B");
        var c = await Category(deck, "C");
        (await Assign(deck, [main], [a, b])).EnsureSuccessStatusCode();
        (await Assign(deck, [side], [c, a])).EnsureSuccessStatusCode();
        var split = await JsonAsync(await _http.PutAsJsonAsync($"{deck}/cards/{main}", new { board = "maybe", seen = Seen(2), quantity = 1 }));
        Assert.Equal([a, b], Categories(split));
        Assert.Equal([a, b], Categories(split.GetProperty("remainder")));
        using var fold = await _http.PostAsJsonAsync($"{deck}/cards/bulk", new { cardIds = new[] { main }, action = "move", board = "side" });
        var survivor = Assert.Single((await JsonAsync(fold)).GetProperty("rows").EnumerateArray());
        Assert.Equal(side, Id(survivor));
        Assert.Equal([c, a, b], Categories(survivor));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(fold, deck, "move"), null)).StatusCode);
        var restored = await ReadAsync(deck);
        Assert.Equal([c, a], Categories(RowById(restored, side)));
        Assert.Equal([a, b], Categories(RowById(restored, main)));
        Assert.Equal([a, b], Categories(RowById(restored, Id(split))));
    }

    [Fact]
    public async Task Undo_skips_deleted_categories_and_rejects_newer_row_choices()
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck));
        var a = await Category(deck, "A");
        var b = await Category(deck, "B");
        (await Assign(deck, [row], [a, b])).EnsureSuccessStatusCode();
        using var removed = await _http.DeleteAsync($"{deck}/cards/{row}");
        (await _http.DeleteAsync($"{deck}/categories/{a}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(removed, deck, "remove"), null)).StatusCode);
        Assert.Equal([b], Categories(RowById(await ReadAsync(deck), row)));
        using var moved = await _http.PutAsJsonAsync($"{deck}/cards/{row}", new { board = "side", quantity = 1, seen = Seen() });
        Assert.Equal([b], Categories(await JsonAsync(moved)));
        (await Assign(deck, [row], [])).EnsureSuccessStatusCode();
        await ErrorAsync(await _http.PostAsync(UndoPath(moved, deck, "edit"), null), HttpStatusCode.Conflict,
            "These cards changed after the action. Undo would overwrite newer work.");
        Assert.Empty(Categories(RowById(await ReadAsync(deck), row)));
    }

    [Fact]
    public async Task Moving_to_another_deck_never_imports_source_ids_on_new_or_existing_rows()
    {
        var source = await DeckAsync();
        var row = Id(await AddAsync(source, 2));
        var a = await Category(source, "A");
        (await Assign(source, [row], [a])).EnsureSuccessStatusCode();
        var destination = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Destination" })));
        var target = $"/api/decks/{destination}";
        var path = $"/api/collections/{source.Split('/')[^1]}/cards/{row}/move";
        var request = new { targetCollectionId = destination, quantity = 1 };
        (await _http.PostAsJsonAsync(path, request)).EnsureSuccessStatusCode();
        var moved = Assert.Single(Rows(await ReadAsync(target)));
        Assert.Empty(Categories(moved));
        Assert.Equal([a], Categories(RowById(await ReadAsync(source), row)));
        var b = await Category(target, "B");
        (await Assign(target, [Id(moved)], [b])).EnsureSuccessStatusCode();
        (await _http.PostAsJsonAsync(path, request)).EnsureSuccessStatusCode();
        var combined = Assert.Single(Rows(await ReadAsync(target)));
        Assert.Equal(2, combined.GetProperty("quantity").GetInt32());
        Assert.Equal([b], Categories(combined));
    }

    [Fact]
    public async Task Duplicate_remaps_all_categories_including_empty_ones_and_keeps_row_order()
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck));
        var a = await Category(deck, "A");
        var b = await Category(deck, "B");
        var empty = await Category(deck, "Empty");
        (await Assign(deck, [row], [b, a])).EnsureSuccessStatusCode();
        var copy = Id(await JsonAsync(await _http.PostAsync($"{deck}/duplicate", null)));
        (await _http.DeleteAsync($"{deck}/categories/{b}")).EnsureSuccessStatusCode();
        var detail = await ReadAsync($"/api/decks/{copy}");
        var categories = detail.GetProperty("categories").EnumerateArray().ToArray();
        Assert.Equal(["A", "B", "Empty"], categories.Select(c => Text(c, "name")));
        Assert.Empty(categories.Select(Id).Intersect([a, b, empty]));
        Assert.Equal([Id(categories[1]), Id(categories[0])], Categories(Assert.Single(Rows(detail))));
    }

    [Fact]
    public async Task Published_rows_and_csv_show_ordered_categories_without_owner_notes()
    {
        var deck = await DeckAsync();
        await _api.WithDbAsync(async db =>
        {
            var editor = await db.Users.SingleAsync(u => u.Username == "editor");
            editor.EmailVerifiedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });
        var row = Id(await AddAsync(deck, foil: 1, notes: "private"));
        var a = await Category(deck, "A");
        var b = await Category(deck, "=B, 2 | more");
        (await Assign(deck, [row], [b, a])).EnsureSuccessStatusCode();
        var csv = await _http.GetStringAsync($"{deck}/export?format=csv");
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.All(lines.Skip(1), line => Assert.EndsWith(",\"'=B, 2 || more | A\"", line));
        var post = await JsonAsync(await _http.PostAsJsonAsync("/api/forum", new { deckId = deck.Split('/')[^1] }));
        using var anonymous = Client(_host);
        var published = await anonymous.GetFromJsonAsync<JsonElement>($"/api/forum/{Id(post)}");
        Assert.Equal(["A", "=B, 2 | more"], published.GetProperty("categories").EnumerateArray().Select(c => Text(c, "name")));
        Assert.Equal([b, a], Categories(Assert.Single(Rows(published))));
        Assert.DoesNotContain("private", published.GetRawText());
    }

    [Theory]
    [InlineData("Sol Ring", CardType.Artifact, "{T}: Add {C}{C}.", "Ramp")]
    [InlineData("Divination", CardType.Sorcery, "Draw two cards.", "Card draw")]
    [InlineData("Murder", CardType.Instant, "Destroy target creature.", "Removal")]
    [InlineData("Wrath of God", CardType.Sorcery, "Destroy all creatures. They can't be regenerated.", "Board wipe")]
    [InlineData("Farewell", CardType.Sorcery, "Choose one or more —\n• Exile all artifacts.", "Board wipe")]
    [InlineData("Heroic Intervention", CardType.Instant, "Permanents you control gain hexproof and indestructible until end of turn.", "Protection")]
    [InlineData("Boros Charm", CardType.Instant, "Permanents you control gain indestructible until end of turn.", "Protection")]
    [InlineData("Regrowth", CardType.Sorcery, "Return target card from your graveyard to your hand.", "Recursion")]
    [InlineData("Reanimate", CardType.Sorcery, "Put target creature card from a graveyard onto the battlefield under your control.", "Recursion")]
    [InlineData("Laboratory Maniac", CardType.Creature, "If you would draw a card while your library has no cards in it, you win the game instead.", "Win condition")]
    [InlineData("Forest", CardType.Land, "({T}: Add {G}.)", "Lands")]
    [InlineData("Savannah Lions", CardType.Creature, "", null)]
    [InlineData("Lightning Bolt", CardType.Instant, "Lightning Bolt deals 3 damage to any target.", "Removal")]
    [InlineData("Exsanguinate", CardType.Sorcery, "Each opponent loses X life. You gain life equal to the life lost this way.", null)]
    [InlineData("Treasure Cruise", CardType.Sorcery, "Delve (Each card you exile from your graveyard while casting this spell pays for {1}.)\nDraw three cards.", "Card draw")]
    [InlineData("Craterhoof Behemoth", CardType.Creature, "When this creature enters, creatures you control gain trample and get +X/+X until end of turn, where X is the number of creatures you control.", null)]
    public async Task Suggestions_use_only_local_types_and_rules_text(string name, CardType type, string text, string? expected)
    {
        _catalogue.Example = new CardDefinition { Name = name, CardTypes = type, OracleText = text, OracleId = Bolt };
        var deck = await DeckAsync();
        var id = Id(await AddAsync(deck, printing: null));
        var detail = await ReadAsync(deck);
        Assert.Empty(detail.GetProperty("categories").EnumerateArray());
        var card = RowById(detail, id);
        Assert.Equal(expected, Text(card, "suggestedCategory"));
        Assert.Empty(Categories(card));
    }

    [Fact]
    public async Task Suggestions_never_replace_a_stored_choice()
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck, printing: Other, oracleId: Ring));
        Assert.Equal("Ramp", Text(RowById(await ReadAsync(deck), row), "suggestedCategory"));
        var chosen = await Category(deck, "Combo");
        (await Assign(deck, [row], [chosen])).EnsureSuccessStatusCode();
        var detail = await ReadAsync(deck);
        Assert.Null(Text(RowById(detail, row), "suggestedCategory"));
        Assert.Equal([chosen], Categories(RowById(detail, row)));
        Assert.Equal("Combo", Text(Assert.Single(detail.GetProperty("categories").EnumerateArray()), "name"));
    }
}

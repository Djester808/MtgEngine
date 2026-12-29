using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Lists of more than 20 tags (#1057) and the tags of repeated import lines (#1055).</summary>
public sealed partial class DeckCardEditTests
{
    private const string NewFoilInBinder =
        "Lightning Bolt has 30 tags, and a new foil finish takes at most 20. Remove some with the Remove tag bulk action first.";

    private void KnowPrintings() => _catalogue.Printing = id => id == AllFinishesA
        ? new CardDefinition { OracleId = Bolt, Name = "Lightning Bolt", SetCode = "leb", Finishes = ["nonfoil", "foil", "etched"] }
        : null;

    private Task SeedRowTagsAsync(Guid row, string[] tags) => _api.WithDbAsync(async db =>
    {
        var card = await db.CollectionCards.SingleAsync(c => c.Id == row);
        card.TagsJson = JsonSerializer.Serialize(tags);
        return await db.SaveChangesAsync();
    });

    private async Task<string[]> RowTagsAsync(Guid row) => await _api.WithDbAsync(async db =>
        JsonSerializer.Deserialize<string[]>((await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == row)).TagsJson)!);

    private static object Line(string[]? tags, string finish = "foil", string board = "main", string language = "en",
        decimal? purchasePrice = null) =>
        new { scryfallId = AllFinishesA, language, finish, quantity = 1, board, tags, purchasePrice, currency = purchasePrice is null ? null : "USD" };

    private Task<HttpResponseMessage> ImportAsync(string binder, params object[] lines) =>
        _http.PostAsJsonAsync($"{binder}/import", new { lines });

    private async Task<JsonElement[]> PreviewAsync(string binder, string file)
    {
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(file));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(content, "file", "cards.txt");
        return [.. (await JsonAsync(await _http.PostAsync($"{binder}/import/preview", form))).GetProperty("rows").EnumerateArray()];
    }

    private static (int Line, string Status, string? Reason) Outcome(JsonElement row) =>
        (row.GetProperty("line").GetInt32(), Text(row, "status")!, Text(row, "reason"));

    [Fact]
    public async Task Import_lines_for_one_finish_join_their_tags()
    {
        KnowPrintings();
        var binder = await BinderAsync();

        (await ImportAsync(binder, Line(["trade", " b "], purchasePrice: 2m), Line(null), Line(["Trade", "a"], purchasePrice: 9m),
            Line(["plain"], "nonfoil"))).EnsureSuccessStatusCode();

        var row = Assert.Single(await StoredRowsAsync(binder));
        var foil = await StoredFinishAsync(row.Id, "foil");
        Assert.Equal(["a", "b", "trade"], foil.Tags!);
        Assert.Equal(2m, foil.PurchasePrice);
        Assert.Equal(["plain"], await TagsAsync(row.Id, "nonfoil"));
        Assert.Equal((1, 3), (row.Quantity, row.QuantityFoil));
    }

    [Fact]
    public async Task Import_lines_that_join_past_20_tags_are_refused_and_write_nothing()
    {
        KnowPrintings();
        var binder = await BinderAsync();

        // A commit line carries no line number, and an ambiguous row gets here without a preview mark.
        await ErrorAsync(await ImportAsync(binder, Line(Numbered(20)), Line(["extra"])), HttpStatusCode.BadRequest,
            "Lightning Bolt would have more than 20 foil tags in this file. Edit the file to remove some, then import again.");

        Assert.Empty(await StoredRowsAsync(binder));
        (await ImportAsync(binder, Line(Numbered(19)), Line(["extra", "T01"]))).EnsureSuccessStatusCode();
        Assert.Equal(20, (await TagsAsync(Assert.Single(await StoredRowsAsync(binder)).Id, "foil")).Length);
    }

    [Fact]
    public async Task Preview_refuses_the_line_that_takes_a_finish_past_20_tags()
    {
        KnowPrintings();
        var binder = await BinderAsync();
        string Card(string finish, IEnumerable<string> tags, string board = "main", string language = "en") =>
            $"1 Lightning Bolt | scryfallId={AllFinishesA} | finish={finish} | language={language} | board={board} | tags={string.Join(";", tags)}";

        var rows = await PreviewAsync(binder, string.Join("\n", Card("foil", Numbered(19)), Card("foil", ["x"]), Card("foil", ["y"]),
            Card("foil", ["T01", "x"]), Card("nonfoil", ["y"]), Card("foil", ["y"], "side"), Card("foil", ["y"], language: "de")));

        const string Refused = "With the lines above, this card would have more than 20 foil tags. Remove some from this line.";
        (int, string, string?)[] expected = [(1, "matched", null), (2, "matched", null), (3, "invalid", Refused), (4, "matched", null),
            (5, "matched", null), (6, "matched", null), (7, "matched", null)];
        Assert.Equal(expected, rows.Select(Outcome).ToArray());
    }

    [Fact]
    public async Task The_export_of_a_long_list_is_refused_by_line_with_a_step_to_take()
    {
        KnowPrintings();
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA));
        await SeedFinishAsync(id, "foil", Numbered(22));

        var rows = await PreviewAsync(binder, await _http.GetStringAsync($"{binder}/export?format=csv"));

        Assert.Equal((2, "invalid", "The line has 22 tags, and a card takes at most 20. Remove 2 and import again."),
            Outcome(Assert.Single(rows)));
    }

    [Fact]
    public async Task An_import_that_states_no_tags_leaves_a_long_list_alone()
    {
        KnowPrintings();
        var binder = await BinderAsync();
        var id = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA));
        await SeedFinishAsync(id, "foil", Numbered(22));

        (await ImportAsync(binder, Line(null))).EnsureSuccessStatusCode();

        Assert.Equal(Numbered(22), await TagsAsync(id, "foil"));
    }

    private Task<HttpResponseMessage> BulkAsync(string binder, Guid row, string action, string? tag = null, string? condition = null) =>
        _http.PostAsJsonAsync($"{binder}/cards/bulk", new { action, cardIds = new[] { row }, tag, condition });

    private async Task<(string Binder, Guid Row)> LongRowAsync(int tags = 22)
    {
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA));
        await SeedFinishAsync(row, "foil", Numbered(tags));
        await SeedRowTagsAsync(row, Numbered(tags));
        return (binder, row);
    }

    [Theory]
    [InlineData("condition", null, 22)]
    [InlineData("tag", "T01", 22)]
    [InlineData("untag", "t01", 21)]
    [InlineData("untag", "absent", 22)]
    public async Task A_bulk_step_that_adds_no_tag_works_on_a_long_list(string action, string? tag, int left)
    {
        var (binder, row) = await LongRowAsync();

        (await BulkAsync(binder, row, action, tag, "LP")).EnsureSuccessStatusCode();

        Assert.Equal(left, (await TagsAsync(row, "foil")).Length);
        Assert.Equal(left, (await RowTagsAsync(row)).Length);
        Assert.Equal(action == "condition" ? "LP" : null, (await StoredFinishAsync(row, "foil")).Condition);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(22)]
    public async Task A_bulk_tag_that_adds_past_20_is_refused_by_card_and_finish(int held)
    {
        var (binder, row) = await LongRowAsync(held);

        await ErrorAsync(await BulkAsync(binder, row, "tag", "extra"), HttpStatusCode.BadRequest, TooManyFoilTags);

        Assert.Equal(Numbered(held), await TagsAsync(row, "foil"));
        Assert.Equal(Numbered(held), await RowTagsAsync(row));
    }

    private Task<HttpResponseMessage> AddFoilAsync(string collection, string board = "main") => _http.PostAsJsonAsync(
        $"{collection}/cards", new { oracleId = Bolt, scryfallId = AllFinishesA, quantity = 0, quantityFoil = 1, board });

    [Theory]
    [InlineData("add")]
    [InlineData("edit")]
    [InlineData("import")]
    public async Task A_new_finish_is_not_given_more_than_20_tags(string route)
    {
        KnowPrintings();
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, printing: AllFinishesA));
        await SeedRowTagsAsync(row, Numbered(30));

        using var response = route switch
        {
            "add" => await AddFoilAsync(binder),
            "edit" => await _http.PutAsJsonAsync($"{binder}/cards/{row}", new { quantity = 1, quantityFoil = 1 }),
            _ => await ImportAsync(binder, Line(null)),
        };

        await ErrorAsync(response, HttpStatusCode.BadRequest, NewFoilInBinder);
        var stored = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal((1, 0), (stored.Quantity, stored.QuantityFoil));
        Assert.Equal(Numbered(30), await RowTagsAsync(row));
    }

    [Fact]
    public async Task A_new_finish_takes_a_list_of_20_or_the_tags_the_import_states()
    {
        KnowPrintings();
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, printing: AllFinishesA));
        await SeedRowTagsAsync(row, Numbered(20));
        (await AddFoilAsync(binder)).EnsureSuccessStatusCode();
        Assert.Equal(Numbered(20), await TagsAsync(row, "foil"));

        await SeedRowTagsAsync(row, Numbered(30));
        (await ImportAsync(binder, Line(["stated"], "etched"))).EnsureSuccessStatusCode();

        Assert.Equal(["stated"], await TagsAsync(row, "etched"));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("edit")]
    public async Task A_deck_gives_a_new_finish_every_tag_of_the_row(string route)
    {
        var deck = await DeckAsync();
        var row = Id(await AddAsync(deck, printing: AllFinishesA));
        await SeedRowTagsAsync(row, Numbered(30));

        using var response = route == "add"
            ? await AddFoilAsync(deck)
            : await _http.PutAsJsonAsync($"{deck}/cards/{row}", new { quantity = 1, quantityFoil = 1 });

        response.EnsureSuccessStatusCode();
        Assert.Equal(Numbered(30), await TagsAsync(row, "foil"));
        Assert.Equal(Numbered(30), await RowTagsAsync(row));
    }

    private string Untagged(string finish) =>
        $"1 Lightning Bolt | scryfallId={AllFinishesA} | finish={finish} | language=en | board=main";

    [Fact]
    public async Task Preview_marks_a_new_finish_the_commit_would_refuse()
    {
        KnowPrintings();
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, printing: AllFinishesA));
        await SeedRowTagsAsync(row, Numbered(30));
        // A finish the row already holds keeps its own list, however long.
        await SeedFinishAsync(row, "nonfoil", Numbered(22));

        var rows = await PreviewAsync(binder, string.Join("\n", Untagged("foil"), Untagged("nonfoil"), Untagged("etched"),
            Untagged("etched") + " | tags=stated", Untagged("foil").Replace("board=main", "board=side", StringComparison.Ordinal)));

        (int, string, string?)[] expected = [(1, "invalid", NewFoilInBinder), (2, "matched", null), (3, "matched", null),
            (4, "matched", null), (5, "matched", null)];
        Assert.Equal(expected, rows.Select(Outcome).ToArray());

        await SeedRowTagsAsync(row, Numbered(20));
        Assert.Equal((1, "matched", null), Outcome(Assert.Single(await PreviewAsync(binder, Untagged("foil")))));
    }

    // A second line for the card names no printing; once chosen, its tags go to the finish of both.
    [Theory]
    [InlineData(" | finish=foil | tags=stated", true, true)]
    [InlineData(" | finish=foil", true, false)]
    [InlineData(" | finish=etched | tags=stated", true, false)]
    [InlineData(" | finish=foil | board=side | tags=stated", true, false)]
    [InlineData(" | finish=foil | language=de | tags=stated", true, false)]
    [InlineData(" | finish=foil | tags=stated", false, false)]
    public async Task Preview_accepts_a_new_finish_a_line_awaiting_its_printing_may_tag(string fields, bool offersThePrinting, bool accepted)
    {
        KnowPrintings();
        _catalogue.Named = new CardDefinition { OracleId = Bolt, Name = "Lightning Bolt" };
        string[] finishes = ["nonfoil", "foil", "etched"];
        _catalogue.Printings =
        [
            new PrintingDto { ScryfallId = offersThePrinting ? AllFinishesA : AllFinishesB, Finishes = finishes },
            new PrintingDto { ScryfallId = Unknown, Finishes = finishes },
        ];
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, printing: AllFinishesA));
        await SeedRowTagsAsync(row, Numbered(30));

        var rows = await PreviewAsync(binder, string.Join("\n", Untagged("foil"), "1 Lightning Bolt" + fields));

        Assert.Equal([accepted ? "matched" : "invalid", "ambiguous"], rows.Select(r => Text(r, "status")!).ToArray());
        if (!accepted)
            return;
        // The import takes both lines once the printing is chosen.
        (await ImportAsync(binder, Line(null), Line(["stated"]))).EnsureSuccessStatusCode();
        Assert.Equal(["stated"], await TagsAsync(row, "foil"));
    }

    [Fact]
    public async Task A_bulk_tag_refused_by_the_rows_own_list_names_the_card_and_the_way_out()
    {
        var binder = await BinderAsync();
        var row = Id(await AddAsync(binder, 0, 1, printing: AllFinishesA));
        await SeedFinishAsync(row, "foil", []);
        await SeedRowTagsAsync(row, Numbered(20));

        await ErrorAsync(await BulkAsync(binder, row, "tag", "extra"), HttpStatusCode.BadRequest,
            "Lightning Bolt has 20 tags, and a card takes at most 20. Remove some with the Remove tag bulk action first.");
        Assert.Empty(await TagsAsync(row, "foil"));

        (await BulkAsync(binder, row, "untag", "t01")).EnsureSuccessStatusCode();
        (await BulkAsync(binder, row, "tag", "extra")).EnsureSuccessStatusCode();
        Assert.Equal(["extra"], await TagsAsync(row, "foil"));
    }

    [Theory]
    [InlineData("boardEdit")]
    [InlineData("boardBulk")]
    [InlineData("deckPrinting")]
    public async Task A_move_inside_a_deck_keeps_every_tag_past_20(string route)
    {
        Merge merge;
        if (route == "deckPrinting")
        {
            var deck = await DeckAsync();
            var from = Id(await AddAsync(deck, 0, 1, printing: AllFinishesA));
            var into = Id(await AddAsync(deck, 0, 1, printing: AllFinishesB));
            merge = new(deck, from, into, () => _http.PutAsJsonAsync($"{deck}/cards/{from}",
                new { quantity = 0, quantityFoil = 1, scryfallId = AllFinishesB }));
        }
        else
            merge = await MergeAsync(route);
        await SeedFinishAsync(merge.Source, "foil", ["T01", "extra"]);
        await SeedFinishAsync(merge.Target, "foil", Numbered(20));

        (await merge.Send()).EnsureSuccessStatusCode();

        string[] expected = ["extra", .. Numbered(20)];
        Assert.Equal(expected, await TagsAsync(merge.Target, "foil"));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>A printing change and its undo in the card's history (#772).</summary>
public sealed partial class DeckCardEditTests
{
    private sealed record Entry(string? Kind, string? Printing, string? Previous, (int, int, int) Delta, (int, int, int) After);

    /// <summary>The card's history as the endpoint answers it, oldest first.</summary>
    private async Task<Entry[]> EntriesAsync()
    {
        static (int, int, int) Counts(JsonElement e, string kind) => (e.GetProperty("quantity" + kind).GetInt32(),
            e.GetProperty("quantityFoil" + kind).GetInt32(), e.GetProperty("quantityEtched" + kind).GetInt32());
        return [.. (await ReadAsync($"/api/cards/{Bolt}/history")).EnumerateArray().Reverse().Select(e => new Entry(
            Text(e, "eventType"), Text(e, "scryfallId"), e.TryGetProperty("previousScryfallId", out var previous) ? previous.GetString() : null, Counts(e, "Delta"), Counts(e, "After")))];
    }

    private async Task EditAndUndoAsync(string binder, Guid card, object edit)
    {
        var response = await _http.PutAsJsonAsync($"{binder}/cards/{card}", edit);
        response.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsync(UndoPath(response, binder, "edit"), null)).StatusCode);
    }

    [Fact]
    public async Task A_printing_change_and_its_undo_each_name_both_printings()
    {
        var binder = await BinderAsync();
        var card = Id(await AddAsync(binder, 1, 2, 3, printing: AllFinishesA));

        await EditAndUndoAsync(binder, card, new { quantity = 1, quantityFoil = 2, quantityEtched = 3, scryfallId = AllFinishesB });

        Assert.Equal([
            new("Added", AllFinishesA, null, (1, 2, 3), (1, 2, 3)),
            new("PrintingChanged", AllFinishesB, AllFinishesA, (0, 0, 0), (1, 2, 3)),
            new("PrintingChanged", AllFinishesA, AllFinishesB, (0, 0, 0), (1, 2, 3)),
        ], await EntriesAsync());
    }

    /// <summary>Each re-pin states the copies that changed printing; the event after it has the new count.</summary>
    [Fact]
    public async Task A_printing_and_count_edit_and_its_undo_record_the_re_pin_then_the_count()
    {
        var binder = await BinderAsync();
        var card = Id(await AddAsync(binder, 1, 2, 3, printing: AllFinishesA));

        await EditAndUndoAsync(binder, card, new { quantity = 5, quantityFoil = 1, quantityEtched = 7, scryfallId = AllFinishesB });

        Assert.Equal([
            new("Added", AllFinishesA, null, (1, 2, 3), (1, 2, 3)),
            new("PrintingChanged", AllFinishesB, AllFinishesA, (0, 0, 0), (1, 2, 3)),
            new("QuantityChanged", AllFinishesB, null, (4, -1, 4), (5, 1, 7)),
            new("PrintingChanged", AllFinishesA, AllFinishesB, (0, 0, 0), (5, 1, 7)),
            new("QuantityChanged", AllFinishesA, null, (-4, 1, -4), (1, 2, 3)),
        ], await EntriesAsync());
    }

    /// <summary>Adding a fixed printing to a row without one pins the copies it had. Both directions are recorded.</summary>
    [Fact]
    public async Task An_add_that_pins_an_unpinned_row_and_its_undo_both_record_the_printing_change()
    {
        var binder = await BinderAsync();
        await AddAsync(binder, 1, 2, 3, printing: null);
        var add = await _http.PostAsJsonAsync($"{binder}/cards",
            new { oracleId = Bolt, scryfallId = AllFinishesA, quantity = 4, quantityFoil = 5, quantityEtched = 6 });
        add.EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent,
            (await _http.PostAsync("/api/collections/undo/" + Assert.Single(add.Headers.GetValues("X-Compleat-Undo")), null)).StatusCode);

        Assert.Equal([
            new("Added", null, null, (1, 2, 3), (1, 2, 3)),
            new("PrintingChanged", AllFinishesA, null, (0, 0, 0), (1, 2, 3)),
            new("QuantityChanged", AllFinishesA, null, (4, 5, 6), (5, 7, 9)),
            new("PrintingChanged", null, AllFinishesA, (0, 0, 0), (5, 7, 9)),
            new("QuantityChanged", null, null, (-4, -5, -6), (1, 2, 3)),
        ], await EntriesAsync());
    }

    /// <summary>A re-pin onto a printing already held ends with the merged row's copies, whatever count was edited.</summary>
    [Fact]
    public async Task A_merging_printing_change_names_the_old_printing_and_its_undo_changes_no_printing()
    {
        var binder = await BinderAsync();
        var card = Id(await AddAsync(binder, 1, 2, 3, printing: AllFinishesA));
        await AddAsync(binder, 10, 10, 10, printing: AllFinishesB);

        await EditAndUndoAsync(binder, card, new { quantity = 2, quantityFoil = 4, quantityEtched = 6, scryfallId = AllFinishesB });

        var entries = await EntriesAsync();
        Assert.Equal(new("PrintingChanged", AllFinishesB, AllFinishesA, (0, 0, 0), (12, 14, 16)), Assert.Single(entries, e => e.Kind == "PrintingChanged"));
        Assert.Equal([
            new("Added", AllFinishesA, null, (1, 2, 3), (1, 2, 3)),
            new("QuantityChanged", AllFinishesB, null, (-2, -4, -6), (10, 10, 10)),
        ], entries[^2..].OrderBy(e => e.Kind));
    }
}

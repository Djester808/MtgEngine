using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

[Trait("Scope", "Deck")]
public sealed class DeckArrangementTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly Guid _deck = Guid.NewGuid();
    private string Deck => $"/api/decks/{_deck}";
    private string Path => Deck + "/arrangement";
    public void Dispose() => _api.Dispose();

    private async Task<HttpClient> LoginAsync(string name = "owner")
    {
        var user = await _api.AddUserAsync(name);
        var http = _api.Client();
        var login = await http.PostAsJsonAsync("/api/auth/login", new { username = name, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (name == "owner")
            await Seed(new Collection(user.Id.ToString(), "Original", isDeck: true) { Id = _deck, UpdatedAt = DateTime.UnixEpoch });
        return http;
    }

    private Task Seed(params object[] rows) => _api.WithDbAsync(db =>
    {
        db.AddRange(rows);
        return db.SaveChangesAsync();
    });

    private sealed record Column(Guid Id, string Name, int? Width, Guid[] CardIds);
    private static Column NewColumn(string name = "A", params Guid[] rows) => new(Guid.NewGuid(), name, null, rows);

    private async Task Save(HttpClient http, int version, params Column[] columns)
    {
        using var response = await http.PutAsJsonAsync(Path, new { version, columns });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(version + 1, body.GetProperty("version").GetInt32());
        Assert.Single(body.EnumerateObject());
    }

    private static async Task Check(HttpClient http, string path, int version, params Column[] columns)
    {
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var actual = await response.Content.ReadFromJsonAsync<JsonElement>();
        var expected = JsonSerializer.SerializeToElement(new { version, columns }, JsonSerializerOptions.Web);
        Assert.True(JsonElement.DeepEquals(expected, actual), $"Expected {expected}, got {actual}");
    }

    private static async Task Missing(HttpClient http, string deck)
    {
        var path = deck + "/arrangement";
        using var get = await http.GetAsync(path);
        using var put = await http.PutAsJsonAsync(path, new { version = 1, columns = new[] { NewColumn() } });
        foreach (var response in new[] { get, put })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("Deck not found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task New_deck_starts_empty_then_keeps_order_widths_and_repeated_row_ids_across_columns()
    {
        using var http = await LoginAsync();
        await Check(http, Path, 0);
        await Conflict(await http.PutAsJsonAsync(Path, new { version = 1, columns = new[] { NewColumn() } }));
        var a = new CollectionCard(_deck, "a");
        var b = new CollectionCard(_deck, "b", board: "side");
        await Seed(a, b);
        var first = NewColumn(" Z ", a.Id, b.Id, a.Id) with { Width = 321 };
        var second = NewColumn("A", a.Id);
        await Save(http, 0, first, second);
        await Check(http, Path, 1, first with { Name = "Z" }, second);
        await Save(http, 1, second, first);
        await Check(http, Path, 2, second, first with { Name = "Z" });
    }

    [Fact]
    public async Task Lost_answer_can_be_retried_without_a_write_but_a_different_stale_save_conflicts()
    {
        using var http = await LoginAsync();
        var column = NewColumn();
        await Save(http, 0, column);
        await _api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_retry BEFORE UPDATE ON DeckArrangements
            BEGIN SELECT RAISE(ABORT, 'Unexpected arrangement update'); END;
            """));
        await Save(http, 0, column);
        await Save(http, 0, column with { Name = " A ", CardIds = [Guid.NewGuid()] });
        var columns = new[] { column with { Width = 120 } };
        await Conflict(await http.PutAsJsonAsync(Path, new { version = 0, columns }));
        await Check(http, Path, 1, column);
    }

    internal static async Task Conflict(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("This arrangement was changed somewhere else. Load it again.", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Foreign_rows_never_reach_storage_and_removed_rows_leave_their_column_empty()
    {
        using var http = await LoginAsync();
        var other = await http.PostAsJsonAsync("/api/decks", new { name = "Other" });
        var otherDeck = await other.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var foreign = new CollectionCard(otherDeck.GetProperty("id").GetGuid(), "a");
        var own = new CollectionCard(_deck, "a");
        await Seed(own, foreign);
        var column = NewColumn("A", own.Id, foreign.Id);
        await Save(http, 0, column);
        var stored = await _api.WithDbAsync(db => db.DeckArrangements.Select(a => a.ColumnsJson).SingleAsync());
        Assert.DoesNotContain(foreign.Id.ToString(), stored, StringComparison.OrdinalIgnoreCase);
        await Check(http, Path, 1, column with { CardIds = [own.Id] });
        (await http.DeleteAsync($"{Deck}/cards/{own.Id}")).EnsureSuccessStatusCode();
        await Check(http, Path, 1, column with { CardIds = [] });
    }

    [Fact]
    public async Task Validation_rejects_each_invalid_field_and_accepts_the_inclusive_limits()
    {
        using var http = await LoginAsync();
        async Task Invalid(object request, string message)
        {
            using var response = await http.PutAsJsonAsync(Path, request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.Equal(message, Assert.Single(errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray())).GetString());
        }

        const string versionError = "Send the version you loaded.";
        const string countError = "An arrangement has 1 to 200 columns.";
        const string cardsError = "An arrangement holds up to 5000 cards.";
        const string idError = "Each column needs its own id.";
        var a = NewColumn();
        var columns = new[] { a };
        await Invalid(new { columns }, versionError);
        await Invalid(new { version = -1, columns }, versionError);
        await Invalid(new { version = 0 }, countError);
        Task Bad(Column?[] columns, string message) => Invalid(new { version = 0, columns }, message);
        await Bad([], countError);
        await Bad([a, null], countError);
        await Bad([a with { Id = Guid.Empty }], idError);
        await Bad([a, a with { Name = "B" }], idError);
        foreach (var name in new[] { "  ", new string('x', 101) })
            await Bad([a with { Name = name }], "Enter a column name of 1 to 100 characters.");
        foreach (var width in new[] { 119, 4001 })
            await Bad([a with { Width = width }], "A column is 120 to 4000 pixels wide.");
        await Invalid(new { version = 0, columns = new[] { new { a.Id, a.Name } } }, cardsError);
        var full = Enumerable.Range(1, 200).Select(_ => NewColumn()).ToArray();
        full[0] = a with { Name = $" {new string('x', 100)} ", Width = 120, CardIds = new Guid[2500] };
        full[1] = full[1] with { Width = 4000, CardIds = new Guid[2500] };
        await Bad([.. full, NewColumn()], countError);
        await Bad([full[0], full[1] with { CardIds = new Guid[2501] }], cardsError);
        await Save(http, 0, full);
    }

    [Fact]
    public async Task Only_the_owner_can_read_or_replace_an_arrangement_and_binders_are_excluded()
    {
        using var owner = await LoginAsync();
        var column = NewColumn("Private");
        await Save(owner, 0, column);
        using var other = await LoginAsync("other");
        await Missing(other, Deck);
        await Missing(owner, $"/api/decks/{Guid.NewGuid()}");
        var binder = await owner.PostAsJsonAsync("/api/collections", new { name = "Binder" });
        var id = (await binder.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Missing(owner, $"/api/decks/{id}");
        using var guest = _api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PutAsJsonAsync(Path, new { version = 1, columns = new[] { NewColumn() } })).StatusCode);
        await Check(owner, Path, 1, column);
    }

    [Fact]
    public async Task Saving_leaves_deck_timestamp_and_history_untouched()
    {
        using var http = await LoginAsync();
        async Task<DateTime> Updated() => (await http.GetFromJsonAsync<JsonElement>(Deck)).GetProperty("updatedAt").GetDateTime();
        var before = await Updated();
        var history = await http.GetFromJsonAsync<JsonElement>($"{Deck}/history");
        Assert.Single(history.EnumerateArray());
        await Save(http, 0, NewColumn());
        await Save(http, 1, NewColumn("B"));
        Assert.Equal(before, await Updated());
        Assert.Equal(history.GetRawText(), await http.GetStringAsync($"{Deck}/history"));
    }

    [Fact]
    public async Task Duplicates_and_public_posts_do_not_carry_private_columns()
    {
        using var http = await LoginAsync();
        var column = NewColumn("Secret plans");
        await Save(http, 0, column);
        await Check(http, Path, 1, column);
        var copy = await http.PostAsync($"{Deck}/duplicate", null);
        var id = (await copy.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Check(http, $"/api/decks/{id}/arrangement", 0);
        var post = await http.PostAsJsonAsync("/api/forum", new { deckId = _deck });
        var summary = await post.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        using var guest = _api.Client();
        var detail = await guest.GetFromJsonAsync<JsonElement>($"/api/forum/{summary.GetProperty("id").GetGuid()}");
        Assert.Equal(_deck, detail.GetProperty("deckId").GetGuid());
        Assert.DoesNotContain(column.Name, summary.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(column.Name, detail.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_hides_the_arrangement_undo_restores_it_and_account_deletion_erases_it()
    {
        using var http = await LoginAsync();
        var column = NewColumn("Keep");
        await Save(http, 0, column);
        using var deleted = await http.DeleteAsync(Deck);
        var token = Assert.Single(deleted.EnsureSuccessStatusCode().Headers.GetValues("X-Compleat-Undo"));
        await Missing(http, Deck);
        Assert.False(await _api.WithDbAsync(db => db.DeckArrangements.AnyAsync()));
        (await http.PostAsJsonAsync($"/api/collections/undo/{token}", new { })).EnsureSuccessStatusCode();
        await Check(http, Path, 1, column);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/account")
        {
            Content = JsonContent.Create(new { password = ApiFactory.Password }),
        };
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(request)).StatusCode);
        Assert.False(await _api.WithDbAsync(db => db.DeckArrangements.IgnoreQueryFilters().AnyAsync()));
    }
}

[Trait("Scope", "Deck")]
public sealed class DeckArrangementLockTests : DeckWriteLockTest
{
    [Fact]
    public async Task Overlapping_first_saves_keep_only_the_winner()
    {
        await LoginAsync();
        var deck = await _http.PostAsJsonAsync("/api/decks", new { name = "Race" });
        var id = (await deck.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var path = $"/api/decks/{id}/arrangement";
        var columnId = Guid.NewGuid();
        Task<HttpResponseMessage> Save(string name) =>
            _http.PutAsJsonAsync(path, new { version = 0, columns = new[] { new { id = columnId, name, cardIds = Array.Empty<Guid>() } } });
        var responses = await _overlap.RaceAsync(() => Save("First"), () => Save("Second"));
        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        await DeckArrangementTests.Conflict(responses[1]);
        var saved = await _http.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(1, saved.GetProperty("version").GetInt32());
        Assert.Equal("First", Assert.Single(saved.GetProperty("columns").EnumerateArray()).GetProperty("name").GetString());
    }
}

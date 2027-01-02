using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Exercise DecksController, DeckLibraryService and the CollectionService folder patch
/// over HTTP. The wire assertions can also run against the API before these routes existed.</summary>
[Trait("Scope", "Deck")]
public sealed class DeckLibraryTests : IDisposable
{
    private const string Decks = "/api/decks";
    private const string Folders = Decks + "/folders";
    private const string Changed = "The decks changed. Reload the list.";
    private const string Taken = "A folder already has that name.";
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public DeckLibraryTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private async Task<string> LoginAsync(string name = "owner")
    {
        var user = await _api.AddUserAsync(name);
        using var response = await _http.PostAsJsonAsync("/api/auth/login", new { username = name, password = ApiFactory.Password });
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await Body(response)).GetProperty("token").GetString());
        return user.Id.ToString();
    }

    private static Task<JsonElement> Body(HttpResponseMessage response) =>
        response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(detail, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    private static async Task Invalid(HttpResponseMessage response, string text)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Contains(text, errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray()).Select(e => e.GetString()));
    }

    private async Task<Guid> CreateAsync(string path, string name)
    {
        using var response = await _http.PostAsJsonAsync(path, new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Body(response)).GetProperty("id").GetGuid();
    }

    private async Task<Guid[]> IdsAsync(string path) =>
        [.. (await _http.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().Select(d => d.GetProperty("id").GetGuid())];

    [Fact]
    public async Task Account_deletion_removes_only_its_own_private_folders()
    {
        await LoginAsync();
        await CreateAsync(Folders, "Remaining");
        await LoginAsync("leaving");
        await CreateAsync(Folders, "Erase me");
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/account")
        {
            Content = JsonContent.Create(new { password = ApiFactory.Password }),
        };
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(request)).StatusCode);
        Assert.Equal("Remaining", await _api.WithDbAsync(db =>
            db.Database.SqlQueryRaw<string>("SELECT Name AS Value FROM DeckFolders").SingleAsync()));
    }

    [Fact]
    public async Task A_new_filed_deck_and_its_copy_follow_folder_order_and_show_live_format_changes()
    {
        await LoginAsync();
        var first = await CreateAsync(Folders, "First");
        var second = await CreateAsync(Folders, "Second");
        var deck = await Body(await _http.PostAsJsonAsync(Decks, new { name = "Idea", format = "commander", folderId = second }));
        var id = deck.GetProperty("id").GetGuid();
        Assert.Equal(second, deck.GetProperty("folderId").GetGuid());
        var initial = Assert.Single((await _http.GetFromJsonAsync<JsonElement>(Decks)).EnumerateArray());
        Assert.Equal(2, initial.GetProperty("brokenRuleCount").GetInt32());
        Assert.Equal(second, initial.GetProperty("folderId").GetGuid());
        var copy = await Body(await _http.PostAsync($"{Decks}/{id}/duplicate", null));
        Assert.Equal("Idea (Copy)", copy.GetProperty("name").GetString());
        Assert.Equal(second, copy.GetProperty("folderId").GetGuid());
        var other = await CreateAsync(Decks, "Other");
        (await Move(other, first)).EnsureSuccessStatusCode();
        var copied = copy.GetProperty("id").GetGuid();
        Assert.Equal([other, copied, id], await IdsAsync(Decks));
        (await _http.PutAsJsonAsync($"{Folders}/order", new { folderIds = new[] { second, first } })).EnsureSuccessStatusCode();
        (await _http.PutAsJsonAsync($"{Decks}/{id}", new { format = "oathbreaker" })).EnsureSuccessStatusCode();
        var rows = (await _http.GetFromJsonAsync<JsonElement>(Decks)).EnumerateArray().ToArray();
        Assert.Equal([id, copied, other], rows.Select(d => d.GetProperty("id").GetGuid()));
        Assert.Equal(0, rows[0].GetProperty("brokenRuleCount").GetInt32());
        Assert.Equal(2, rows[1].GetProperty("brokenRuleCount").GetInt32());
        Assert.True(rows[0].GetProperty("updatedAt").GetDateTime() > initial.GetProperty("updatedAt").GetDateTime());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("brokenRuleCount").ValueKind);
    }

    [Fact]
    public async Task Undo_after_folder_deletion_restores_the_deck_without_its_old_rank()
    {
        await LoginAsync();
        var folder = await CreateAsync(Folders, "Temporary");
        var id = await CreateAsync(Decks, "Filed");
        (await Move(id, folder)).EnsureSuccessStatusCode();
        (await Order(folder, [id], [id])).EnsureSuccessStatusCode();
        using var deleted = await _http.DeleteAsync($"{Decks}/{id}");
        var token = Assert.Single(deleted.Headers.GetValues("X-Compleat-Undo"));
        await Error(await _http.PostAsync($"{Decks}/{id}/duplicate", null), HttpStatusCode.NotFound, "Deck not found");
        (await _http.DeleteAsync($"{Folders}/{folder}")).EnsureSuccessStatusCode();
        (await _http.PostAsJsonAsync($"/api/collections/undo/{token}", new { })).EnsureSuccessStatusCode();
        var restored = Assert.Single((await _http.GetFromJsonAsync<JsonElement>(Decks)).EnumerateArray());
        Assert.Equal(id, restored.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("folderId").ValueKind);
        Assert.Null(await _api.WithDbAsync(db => db.Collections.Select(d => EF.Property<int?>(d, "DeckOrder")).SingleAsync()));
    }

    [Fact]
    public async Task Folder_names_are_trimmed_unique_per_owner_and_renaming_preserves_order()
    {
        await LoginAsync();
        var first = await CreateAsync(Folders, " É ");
        var name = new string('b', 60);
        var second = await CreateAsync(Folders, $" {name} ");
        await Error(await _http.PostAsJsonAsync(Folders, new { name = "é" }), HttpStatusCode.Conflict, Taken);
        await Error(await _http.PutAsJsonAsync($"{Folders}/{second}", new { name = " é " }), HttpStatusCode.Conflict, Taken);
        var before = await _http.GetFromJsonAsync<JsonElement>(Folders);
        Assert.Equal(["É", name], before.EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        (await _http.PutAsJsonAsync($"{Folders}/order", new { folderIds = new[] { second, first } })).EnsureSuccessStatusCode();
        (await _http.PutAsJsonAsync($"{Folders}/{first}", new { name = " é " })).EnsureSuccessStatusCode();
        var after = await _http.GetFromJsonAsync<JsonElement>(Folders);
        Assert.Equal([name, "é"], after.EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        await Error(await _http.PutAsJsonAsync($"{Folders}/order", new { folderIds = new[] { first, first } }),
            HttpStatusCode.Conflict, "The folders changed. Reload the list.");
        Assert.Equal([second, first], await IdsAsync(Folders));
        await LoginAsync("other");
        Assert.Empty(await IdsAsync(Folders));
        await CreateAsync(Folders, "É");
    }

    [Fact]
    public async Task Folder_100_fits_and_deleting_one_frees_a_slot()
    {
        await LoginAsync();
        var ids = new List<Guid>();
        for (var i = 1; i <= 100; i++)
            ids.Add(await CreateAsync(Folders, $"Folder {i}"));
        await Error(await _http.PostAsJsonAsync(Folders, new { name = "Over" }),
            HttpStatusCode.Conflict, "You can keep up to 100 deck folders.");
        ids.Reverse();
        (await _http.PutAsJsonAsync($"{Folders}/order", new { folderIds = ids })).EnsureSuccessStatusCode();
        Assert.Equal(ids, await IdsAsync(Folders));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"{Folders}/{ids[0]}")).StatusCode);
        await CreateAsync(Folders, "Replacement");
        Assert.Equal(100, (await IdsAsync(Folders)).Length);
    }

    [Fact]
    public async Task Missing_blank_and_overlong_inputs_have_fixed_validation_errors()
    {
        await LoginAsync();
        const string invalid = "Enter a folder name of 1 to 60 characters.";
        foreach (var name in new string?[] { null, "", "  ", new('x', 61) })
            await Invalid(await _http.PostAsJsonAsync(Folders, new { name }), invalid);
        var id = await CreateAsync(Folders, "A");
        await Invalid(await _http.PutAsJsonAsync($"{Folders}/{id}", new { name = new string('a', 61) }), invalid);
        await Invalid(await _http.PutAsJsonAsync($"{Folders}/order", new { folderIds = new Guid[101] }), "Send at most 100 folder ids.");
        await Invalid(await _http.PutAsJsonAsync($"{Folders}/order", new { }), "Send the folder ids.");
        await Invalid(await _http.PutAsJsonAsync($"{Decks}/order", new { }), "Send the deck ids.");
        await Invalid(await _http.PutAsJsonAsync($"{Decks}/order", new { deckIds = Array.Empty<Guid>() }), "Send the previous deck order.");
        await Invalid(await _http.PutAsJsonAsync($"{Decks}/order", new { deckIds = new Guid[10001], seen = Array.Empty<Guid>() }),
            "Send at most 10000 deck ids.");
        await Invalid(await _http.PutAsJsonAsync($"{Decks}/order", new { deckIds = Array.Empty<Guid>(), seen = new Guid[10001] }),
            "Send at most 10000 deck ids.");
        await Error(await Order(null, new Guid[10000], new Guid[10000]), HttpStatusCode.Conflict, Changed);
    }

    [Fact]
    public async Task Foreign_folders_decks_and_non_decks_are_hidden()
    {
        var owner = await LoginAsync();
        var id = await CreateAsync(Decks, "Private");
        var folder = await CreateAsync(Folders, "Private");
        var binder = await CreateAsync("/api/collections", "Binder");
        await Error(await _http.PostAsync($"{Decks}/{binder}/duplicate", null), HttpStatusCode.NotFound, "Deck not found");
        await LoginAsync("other");
        var mine = await CreateAsync(Decks, "Mine");
        await Error(await _http.PostAsync($"{Decks}/{id}/duplicate", null), HttpStatusCode.NotFound, "Deck not found");
        await Error(await Move(id, null), HttpStatusCode.NotFound, "Deck not found");
        await Error(await _http.PostAsJsonAsync(Decks, new { name = "Intruder", folderId = folder }), HttpStatusCode.NotFound, "Folder not found");
        await Error(await Move(mine, folder), HttpStatusCode.NotFound, "Folder not found");
        await Error(await _http.PutAsJsonAsync($"{Folders}/{folder}", new { name = "Taken" }), HttpStatusCode.NotFound, "Folder not found");
        await Error(await _http.DeleteAsync($"{Folders}/{folder}"), HttpStatusCode.NotFound, "Folder not found");
        await Error(await Order(folder, [], []), HttpStatusCode.NotFound, "Folder not found");
        await Error(await Order(null, [mine], [id]), HttpStatusCode.Conflict, Changed);
        Assert.Equal([mine], await IdsAsync(Decks));
        Assert.Equal(1, await _api.WithDbAsync(db => db.Collections.CountAsync(c => c.UserId == owner && c.IsDeck)));
    }

    private Task<HttpResponseMessage> Move(Guid id, Guid? folderId) =>
        _http.PutAsJsonAsync($"{Decks}/{id}", new { folderId });

    private Task<HttpResponseMessage> Order(Guid? folderId, Guid[] seen, Guid[] deckIds) =>
        _http.PutAsJsonAsync($"{Decks}/order", new { folderId, seen, deckIds });

    [Fact]
    public async Task Deleting_one_folder_keeps_the_owners_other_folder_and_rank()
    {
        await LoginAsync();
        var deleted = await CreateAsync(Folders, "Gone");
        var kept = await CreateAsync(Folders, "Keep");
        var deck = await CreateAsync(Decks, "Ranked");
        (await Move(deck, kept)).EnsureSuccessStatusCode();
        (await Order(kept, [deck], [deck])).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"{Folders}/{deleted}")).StatusCode);
        var saved = await _api.WithDbAsync(db => db.Collections.SingleAsync(d => d.Id == deck));
        Assert.Equal(kept, saved.FolderId);
        Assert.Equal(0, saved.DeckOrder);
    }

    [Fact]
    public async Task Saving_unfiled_deck_order_excludes_the_owners_binder()
    {
        var owner = await LoginAsync();
        var binder = new Collection(owner, "Binder");
        await _api.WithDbAsync(db =>
        {
            db.Collections.Add(binder);
            return db.SaveChangesAsync();
        });
        var deck = await CreateAsync(Decks, "Unfiled");

        Assert.Equal(HttpStatusCode.NoContent, (await Order(null, [deck], [deck])).StatusCode);
        var ranks = await _api.WithDbAsync(db => db.Collections.ToDictionaryAsync(d => d.Id, d => d.DeckOrder));
        Assert.Equal(0, ranks[deck]);
        Assert.Null(ranks[binder.Id]);
    }

    [Fact]
    public async Task Deleting_a_folder_preserves_the_last_deck_edit()
    {
        var owner = await LoginAsync();
        var folder = await CreateAsync(Folders, "Games");
        var deck = new Collection(owner, "Deck", isDeck: true) { FolderId = folder, UpdatedAt = DateTime.UnixEpoch };
        await _api.WithDbAsync(db =>
        {
            db.Collections.Add(deck);
            return db.SaveChangesAsync();
        });

        (await _http.DeleteAsync($"{Folders}/{folder}")).EnsureSuccessStatusCode();
        var unfiled = Assert.Single((await _http.GetFromJsonAsync<JsonElement>(Decks)).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, unfiled.GetProperty("folderId").ValueKind);
        Assert.Equal(deck.UpdatedAt, unfiled.GetProperty("updatedAt").GetDateTime());
    }

    [Fact]
    public async Task A_folder_only_patch_preserves_the_last_edit_but_a_rename_with_a_move_advances_it()
    {
        await LoginAsync();
        var folder = await CreateAsync(Folders, "Games");
        var id = await CreateAsync(Decks, "Deck");
        var before = (await _http.GetFromJsonAsync<JsonElement>($"{Decks}/{id}")).GetProperty("updatedAt").GetDateTime();
        foreach (var target in new Guid?[] { folder, null })
        {
            var moved = await Body(await Move(id, target));
            Assert.Equal(target, moved.GetProperty("folderId").Deserialize<Guid?>());
            Assert.Equal(before, moved.GetProperty("updatedAt").GetDateTime());
        }
        var edited = await Body(await _http.PutAsJsonAsync($"{Decks}/{id}", new { folderId = folder, name = "Edited" }));
        Assert.True(edited.GetProperty("updatedAt").GetDateTime() > before);
    }

    [Fact]
    public async Task An_edit_reorders_unranked_decks_but_only_a_saved_reorder_makes_the_other_tab_stale()
    {
        await LoginAsync();
        var a = await CreateAsync(Decks, "A");
        var b = await CreateAsync(Decks, "B");
        (await Order(null, [b, a], [a, b])).EnsureSuccessStatusCode();
        var c = await CreateAsync(Decks, "C");
        var d = await CreateAsync(Decks, "D");
        var seen = await IdsAsync(Decks);
        Assert.Equal([d, c, a, b], seen);
        (await _http.PutAsJsonAsync($"{Decks}/{c}", new { name = "Edited" })).EnsureSuccessStatusCode();
        Assert.Equal([c, d, a, b], await IdsAsync(Decks));
        await Error(await Order(null, [d, d, a, b], seen), HttpStatusCode.Conflict, Changed);
        await Error(await Order(null, [d, c, b, a], seen), HttpStatusCode.Conflict, Changed);
        Guid[] saved = [b, c, a, d];
        Assert.Equal(HttpStatusCode.NoContent, (await Order(null, seen, saved)).StatusCode);
        await Error(await Order(null, seen, seen), HttpStatusCode.Conflict, Changed);
        Assert.Equal(saved, await IdsAsync(Decks));
    }

    [Fact]
    public async Task Complete_orders_survive_legacy_edits_and_reject_stale_devices_and_wrong_members()
    {
        await LoginAsync();
        var a = await CreateAsync(Decks, "A");
        var b = await CreateAsync(Decks, "B");
        var folder = await CreateAsync(Folders, "Games");
        (await Order(null, [b, a], [a, b])).EnsureSuccessStatusCode();
        var c = await CreateAsync(Decks, "C");
        Assert.Equal([c, a, b], await IdsAsync(Decks));
        await Error(await Order(null, [a, b], [b, a]), HttpStatusCode.Conflict, Changed);
        (await Move(a, folder)).EnsureSuccessStatusCode();
        (await Move(b, folder)).EnsureSuccessStatusCode();
        (await Order(folder, [b, a], [a, b])).EnsureSuccessStatusCode();
        await Error(await Order(folder, [b, a], [b, a]), HttpStatusCode.Conflict, Changed);
        foreach (var wrong in new Guid[][] { [a], [b, b], [a, c], [a, b, c] })
            await Error(await Order(folder, [a, b], wrong), HttpStatusCode.Conflict, Changed);
        var patched = await Body(await _http.PutAsJsonAsync($"{Decks}/{b}", new { name = "Renamed" }));
        Assert.Equal(folder, patched.GetProperty("folderId").GetGuid());
        Assert.Equal([c, a, b], await IdsAsync(Decks));
        (await Move(b, null)).EnsureSuccessStatusCode();
        Assert.Equal([b, c, a], await IdsAsync(Decks));
        (await _http.DeleteAsync($"{Folders}/{folder}")).EnsureSuccessStatusCode();
        Assert.Empty(await IdsAsync(Folders));
        var list = (await _http.GetFromJsonAsync<JsonElement>(Decks)).EnumerateArray().ToArray();
        Assert.Equal(3, list.Length);
        Assert.All(list, d => Assert.Equal(JsonValueKind.Null, d.GetProperty("folderId").ValueKind));
    }

    [Theory]
    [InlineData(193, false)]
    [InlineData(192, true)]
    [InlineData(191, true)]
    public async Task Duplicate_is_private_and_preserves_each_board_printing_finish_and_note(int prefix, bool emoji)
    {
        var owner = await LoginAsync();
        var folder = await CreateAsync(Folders, "Friday");
        var lead = Guid.NewGuid().ToString();
        var partner = Guid.NewGuid().ToString();
        var start = new string('a', prefix);
        var deck = new Collection(owner, start + (emoji ? "😀Deck" : ""), "Description", true, "https://example.test/a")
        {
            CommanderOracleId = lead,
            SecondaryCommanderOracleId = partner,
            Format = "commander",
            Notes = "Deck notes",
            Tags = ["tag one", "tag two"],
        };
        // File it while empty so the ordinary detail read needs no external card lookup.
        await _api.WithDbAsync(async db =>
        {
            db.Collections.Add(deck);
            return await db.SaveChangesAsync();
        });
        (await Move(deck.Id, folder)).EnsureSuccessStatusCode();
        await _api.WithDbAsync(async db =>
        {
            var location = new StorageLocation { Name = "Box", UserId = owner };
            db.StorageLocations.Add(location);
            db.ForumPosts.Add(new ForumPost { DeckId = deck.Id, AuthorId = owner, AuthorUsername = "owner" });
            foreach (var board in new[] { "main", "side", "maybe", "commander" })
                db.CollectionCards.Add(new CollectionCard(deck.Id, board == "commander" ? lead : partner,
                    board == "maybe" ? null : Guid.NewGuid().ToString(), 2, 3, board + " notes", board)
                {
                    QuantityEtched = 4,
                    Condition = "NM",
                    Language = "de",
                    PurchasePrice = 1.25m,
                    PurchaseCurrency = "EUR",
                    PriceUsdAtAdd = 2,
                    PriceUsdFoilAtAdd = 3,
                    PriceUsdEtchedAtAdd = 4,
                    TagsJson = "[\"row\"]",
                    FinishMetadataJson = "{\"foil\":{\"notes\":\"shine\"}}",
                    AddedAt = DateTime.UnixEpoch,
                    StorageLocationId = location.Id,
                });
            return await db.SaveChangesAsync();
        });
        using var response = await _http.PostAsync($"{Decks}/{deck.Id}/duplicate", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await Body(response)).GetProperty("id").GetGuid();
        Assert.NotEqual(deck.Id, id);
        await _api.WithDbAsync(async db =>
        {
            var original = await db.Collections.Include(d => d.Cards).SingleAsync(d => d.Id == deck.Id);
            var copy = await db.Collections.Include(d => d.Cards).SingleAsync(d => d.Id == id);
            Assert.Equal(start + (prefix == 191 ? "😀" : "") + " (Copy)", copy.Name);
            Assert.True(copy.IsDeck);
            Assert.Equal(owner, copy.UserId);
            Assert.Equal(deck.Description, copy.Description);
            Assert.Equal(deck.CoverUri, copy.CoverUri);
            Assert.Equal(deck.Format, copy.Format);
            Assert.Equal(lead, copy.CommanderOracleId);
            Assert.Equal(partner, copy.SecondaryCommanderOracleId);
            Assert.Equal(deck.Notes, copy.Notes);
            Assert.Equal(deck.Tags, copy.Tags);
            Assert.Equal(folder, db.Entry(copy).Property<Guid?>("FolderId").CurrentValue);
            Assert.Equal(deck.Id, (await db.ForumPosts.IgnoreQueryFilters().SingleAsync()).DeckId);
            Assert.Equal(4, copy.Cards.Count);
            Assert.Equal(4, await db.CollectionCardEvents.CountAsync(e => e.CollectionId == id));
            foreach (var row in original.Cards)
            {
                var clone = Assert.Single(copy.Cards, c => c.Board == row.Board);
                Assert.NotEqual(row.Id, clone.Id);
                Assert.NotNull(row.StorageLocationId);
                Assert.Null(clone.StorageLocationId);
                foreach (var field in db.Entry(row).Properties.Where(p => p.Metadata.Name is not ("Id" or "CollectionId" or "StorageLocationId")))
                    Assert.Equal(field.CurrentValue, db.Entry(clone).Property(field.Metadata.Name).CurrentValue);
            }
            return true;
        });
    }

    [Fact]
    public async Task Failure_on_the_second_copied_card_rolls_back_the_deck_cards_and_history()
    {
        var owner = await LoginAsync();
        var deck = new Collection(owner, "Original", isDeck: true);
        await _api.WithDbAsync(async db =>
        {
            db.Collections.Add(deck);
            db.CollectionCards.AddRange(new CollectionCard(deck.Id, Guid.NewGuid().ToString()),
                new CollectionCard(deck.Id, Guid.NewGuid().ToString()));
            await db.SaveChangesAsync();
            return await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER reject_copy BEFORE INSERT ON CollectionCards
                WHEN EXISTS (SELECT 1 FROM CollectionCards WHERE CollectionId = NEW.CollectionId)
                BEGIN SELECT RAISE(ABORT, 'failed on second row'); END;
                """);
        });
        await Error(await _http.PostAsync($"{Decks}/{deck.Id}/duplicate", null),
            HttpStatusCode.Conflict, "The deck could not be copied.");
        Assert.Equal(deck.Id, await _api.WithDbAsync(db => db.Collections.IgnoreQueryFilters().Select(d => d.Id).SingleAsync()));
        Assert.Equal(2, await _api.WithDbAsync(db => db.CollectionCards.IgnoreQueryFilters().CountAsync()));
        Assert.False(await _api.WithDbAsync(db => db.CollectionCardEvents.AnyAsync()));
    }

    [Fact]
    public async Task New_decks_offer_all_eight_names_without_saving_any_categories()
    {
        await LoginAsync();
        var created = await Body(await _http.PostAsJsonAsync(Decks, new { name = "New" }));
        var saved = await _http.GetFromJsonAsync<JsonElement>($"{Decks}/{created.GetProperty("id").GetGuid()}");
        foreach (var detail in new[] { created, saved })
        {
            Assert.Equal(["Ramp", "Card draw", "Removal", "Board wipe", "Protection", "Recursion", "Win condition", "Lands"],
                detail.GetProperty("suggestedCategories").Deserialize<string[]>()!);
            Assert.Empty(detail.GetProperty("categories").EnumerateArray());
        }
    }

    [Fact]
    public async Task Category_names_and_order_are_local_to_one_deck()
    {
        await LoginAsync();
        var deck = $"{Decks}/{await CreateAsync(Decks, "First")}";
        var path = $"{deck}/categories";
        var other = $"{Decks}/{await CreateAsync(Decks, "Second")}/categories";
        Assert.Empty(await IdsAsync(path));
        var before = (await _http.GetFromJsonAsync<JsonElement>(deck)).GetProperty("updatedAt").GetDateTime();
        var first = await CreateAsync(path, " É ");
        Assert.True((await _http.GetFromJsonAsync<JsonElement>(deck)).GetProperty("updatedAt").GetDateTime() > before);
        var last = await CreateAsync(path, "Last");
        var foreign = await CreateAsync(other, "é");
        const string taken = "A category already has that name.";
        await Error(await _http.PostAsJsonAsync(path, new { name = "é" }), HttpStatusCode.Conflict, taken);
        await Error(await _http.PutAsJsonAsync($"{path}/{last}", new { name = " é " }), HttpStatusCode.Conflict, taken);
        var renamed = await Body(await _http.PutAsJsonAsync($"{path}/{first}", new { name = " é " }));
        Assert.Equal("é", renamed.GetProperty("name").GetString());
        Assert.Equal(first, renamed.GetProperty("id").GetGuid());
        Assert.Equal([first, last], await IdsAsync(path));
        Assert.Equal(HttpStatusCode.NoContent, (await _http.PutAsJsonAsync($"{path}/order", new { categoryIds = new[] { last, first } })).StatusCode);
        foreach (Guid[] categoryIds in new Guid[][] { [last], [first, first], [foreign, last], [first, last, first] })
            await Error(await _http.PutAsJsonAsync($"{path}/order", new { categoryIds }), HttpStatusCode.Conflict, "The categories changed. Reload the deck.");
        await Error(await _http.DeleteAsync($"{path}/{foreign}"), HttpStatusCode.NotFound, "Category not found");
        await Error(await _http.PutAsJsonAsync($"{path}/{foreign}", new { name = "X" }), HttpStatusCode.NotFound, "Category not found");
        Assert.Equal([last, first], await IdsAsync(path));
        Assert.Equal([foreign], await IdsAsync(other));
        (await _http.PutAsJsonAsync($"{path}/{last}", new { name = "Final" })).EnsureSuccessStatusCode();
        await Error(await _http.PostAsJsonAsync(path, new { name = "FINAL" }), HttpStatusCode.Conflict, taken);
        var detail = await Body(await _http.PutAsJsonAsync(deck, new { name = "Legacy" }));
        Assert.Equal(["Final", "é"], detail.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Forty_categories_fit_and_deleting_one_frees_a_slot_at_the_end()
    {
        await LoginAsync();
        var path = $"{Decks}/{await CreateAsync(Decks, "Limits")}/categories";
        var ids = new List<Guid>();
        for (var i = 0; i < 40; i++)
            ids.Add(await CreateAsync(path, $"Group {i}"));
        var name = new string('a', 40);
        (await _http.PutAsJsonAsync($"{path}/{ids[0]}", new { name = $" {name} " })).EnsureSuccessStatusCode();
        await Error(await _http.PostAsJsonAsync(path, new { name = "Over" }), HttpStatusCode.Conflict, "You can keep up to 40 deck categories.");
        ids.Reverse();
        (await _http.PutAsJsonAsync($"{path}/order", new { categoryIds = ids })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"{path}/{ids[1]}")).StatusCode);
        ids.RemoveAt(1);
        ids.Add(await CreateAsync(path, "New"));
        Assert.Equal(ids, await IdsAsync(path));
    }

    [Fact]
    public async Task Category_validation_reports_the_exact_bad_field_limits()
    {
        await LoginAsync();
        var path = $"{Decks}/{await CreateAsync(Decks, "Limits")}/categories";
        foreach (var name in new string?[] { null, "", "  ", new('x', 41) })
            await Invalid(await _http.PostAsJsonAsync(path, new { name }), "Enter a category name of 1 to 40 characters.");
        await Invalid(await _http.PutAsJsonAsync($"{path}/order", new { }), "Send the category ids.");
        await Invalid(await _http.PutAsJsonAsync($"{path}/order", new { categoryIds = new Guid[41] }), "Send at most 40 category ids.");
        var cards = $"{path}/cards";
        var cardIds = new[] { Guid.NewGuid() };
        var categoryIds = Array.Empty<Guid>();
        Guid[]?[] batches = [null, [], new Guid[501]];
        foreach (var batch in batches)
            await Invalid(await _http.PutAsJsonAsync(cards, new { cardIds = batch, categoryIds }), "Choose 1 to 500 cards.");
        await Invalid(await _http.PutAsJsonAsync(cards, new { cardIds }), "Send the category ids.");
        await Invalid(await _http.PutAsJsonAsync(cards, new { cardIds, categoryIds = new Guid[11] }), "Send at most 10 category ids.");
        await Invalid(await _http.PutAsJsonAsync(cards, new { cardIds, categoryIds, action = "bad" }), "Choose set, add or remove.");
    }

    [Fact]
    public async Task Categories_hide_foreign_deleted_and_non_decks_on_every_route()
    {
        var owner = await LoginAsync();
        var binder = new Collection(owner, "Binder");
        await _api.WithDbAsync(db =>
        {
            db.Collections.Add(binder);
            return db.SaveChangesAsync();
        });
        var id = await CreateAsync(Decks, "Hidden");
        var foreign = await CreateAsync(Decks, "Private");
        var category = await CreateAsync($"{Decks}/{foreign}/categories", "Secret");
        (await _http.DeleteAsync($"{Decks}/{id}")).EnsureSuccessStatusCode();
        foreach (var target in new[] { id, binder.Id, foreign })
        {
            if (target == foreign)
                await LoginAsync("visitor");
            var path = $"{Decks}/{target}/categories";
            var body = new { name = "Group" };
            var categoryIds = new[] { category };
            foreach (var response in new[]
            {
                await _http.GetAsync(path),
                await _http.PostAsJsonAsync(path, body),
                await _http.PutAsJsonAsync($"{path}/{category}", body),
                await _http.DeleteAsync($"{path}/{category}"),
                await _http.PutAsJsonAsync($"{path}/order", new { categoryIds }),
                await _http.PutAsJsonAsync($"{path}/cards", new { categoryIds, cardIds = new[] { Guid.NewGuid() } }),
            })
                await Error(response, HttpStatusCode.NotFound, "Deck not found");
        }
    }

    [Fact]
    public async Task OpenApi_describes_category_routes_failures_and_owner_and_public_rows()
    {
        using var host = _api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = spec.GetProperty("paths").EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        const string path = Decks + "/{deckId}/categories";
        foreach (var (suffix, method, status) in new[]
        {
            ("", "get", "200"), ("", "post", "201"), ("/{categoryId}", "put", "200"),
            ("/{categoryId}", "delete", "204"), ("/order", "put", "204"), ("/cards", "put", "204"),
        })
        {
            var responses = paths[path + suffix].GetProperty(method).GetProperty("responses");
            Assert.True(responses.TryGetProperty(status, out _));
            Assert.True(responses.TryGetProperty("404", out _));
            if (method is "post" or "put")
            {
                Assert.True(responses.TryGetProperty("400", out _));
                Assert.True(responses.TryGetProperty("409", out _));
            }
        }
        var schemas = spec.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.GetProperty("DeckDetailDto").GetProperty("properties").TryGetProperty("suggestedCategories", out _));
        Assert.True(schemas.GetProperty("CollectionCardDto").GetProperty("properties").TryGetProperty("suggestedCategory", out _));
        foreach (var type in new[] { "DeckDetailDto", "ForumPostDetailDto" })
            Assert.True(schemas.GetProperty(type).GetProperty("properties").TryGetProperty("categories", out _));
        foreach (var type in new[] { "CollectionCardDto", "PublicDeckCardDto" })
            Assert.True(schemas.GetProperty(type).GetProperty("properties").TryGetProperty("categoryIds", out _));
    }

    [Fact]
    public async Task OpenApi_describes_the_owner_list_and_library_writes()
    {
        using var host = _api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = spec.GetProperty("paths").EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        Assert.True(paths[Folders].TryGetProperty("post", out _));
        Assert.True(paths[Folders + "/order"].TryGetProperty("put", out _));
        Assert.True(paths[Decks + "/order"].GetProperty("put").GetProperty("responses").TryGetProperty("409", out _));
        Assert.True(paths[Decks + "/{deckId}/duplicate"].GetProperty("post").GetProperty("responses").TryGetProperty("201", out _));
        Assert.True(paths["/api/forum/{postId}/copy"].GetProperty("post").GetProperty("responses").TryGetProperty("503", out _));
        var fields = spec.GetProperty("components").GetProperty("schemas").GetProperty("DeckDto").GetProperty("properties");
        var cover = fields.GetProperty("autoCoverUri");
        Assert.Equal("string", cover.GetProperty("type").GetString());
        Assert.True(cover.GetProperty("nullable").GetBoolean());
        foreach (var name in new[] { "folderId", "priceUsd", "unpricedCount", "commanderName", "secondaryCommanderName", "brokenRuleCount", "updatedAt" })
            Assert.True(fields.TryGetProperty(name, out _), name);
    }
}

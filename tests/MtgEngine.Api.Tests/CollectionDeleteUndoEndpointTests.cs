using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Issue #27, through the real pipeline: deleting a collection or deck, and merging with
/// "delete source", hide rather than remove, answer with the X-Compleat-Undo headers, and
/// POST api/collections/undo/{token} brings back the cards, the metadata, the history and
/// the forum discussion.
/// </summary>
public sealed class CollectionDeleteUndoEndpointTests : IDisposable
{
    private const string Oracle = "0b2b6a6e-3b1c-4c55-9a0e-1f1d6d6a0001";
    private const string OtherOracle = "0b2b6a6e-3b1c-4c55-9a0e-1f1d6d6a0002";
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CollectionDeleteUndoEndpointTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token, string Username);

    private async Task<string> SignInAsync(string username)
    {
        await _api.AddUserAsync(username);
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await _http.SendAsync(request);
    }

    private async Task<Guid> CreateAsync(string token, string path, object body)
    {
        var created = await SendAsync(HttpMethod.Post, path, token, body);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private Task SeedCardAsync(Guid collectionId, string oracleId, int quantity, string? notes = null) =>
        _api.WithDbAsync(async db =>
        {
            db.CollectionCards.Add(new CollectionCard(collectionId, oracleId, "printing-" + oracleId[^1], quantity) { Notes = notes });
            return await db.SaveChangesAsync();
        });

    /// <summary>The caller's collections as the list endpoint shows them: id to card count.</summary>
    private async Task<Dictionary<Guid, int>> ListAsync(string token, string path = "/api/collections")
    {
        var list = await SendAsync(HttpMethod.Get, path, token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetGuid(), e => e.GetProperty("cardCount").GetInt32());
    }

    private static string Header(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    private Task<HttpResponseMessage> UndoAsync(string token, HttpResponseMessage change) =>
        SendAsync(HttpMethod.Post, "/api/collections/undo/" + Header(change, "X-Compleat-Undo"), token, new { });

    [Fact]
    public async Task DeletingACollectionHidesItAndUndoBringsBackItsCardsMetadataAndHistory()
    {
        var token = await SignInAsync("deleter");
        var binder = await CreateAsync(token, "/api/collections", new { name = "Binder", description = "Trade stock" });
        await SeedCardAsync(binder, Oracle, 3, "Keep these");

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/collections/{binder}", token);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("delete", Header(deleted, "X-Compleat-Undo-Kind"));
        Assert.Equal(binder.ToString(), Header(deleted, "X-Compleat-Undo-Collections"));
        var expires = DateTime.Parse(Header(deleted, "X-Compleat-Undo-Expires"), null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.InRange(expires - DateTime.UtcNow, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(6));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/collections/{binder}", token)).StatusCode);
        Assert.DoesNotContain(binder, (await ListAsync(token)).Keys);
        Assert.DoesNotContain(Oracle, await (await SendAsync(HttpMethod.Get, "/api/collections/owned-oracle-ids", token)).Content.ReadFromJsonAsync<string[]>() ?? []);

        var undone = await UndoAsync(token, deleted);

        Assert.Equal(HttpStatusCode.NoContent, undone.StatusCode);
        Assert.Equal(3, (await ListAsync(token))[binder]);
        var (collection, row, history) = await _api.WithDbAsync(async db => (
            await db.Collections.AsNoTracking().SingleAsync(c => c.Id == binder),
            await db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == binder),
            await db.CollectionCardEvents.AsNoTracking().Where(e => e.CollectionId == binder).OrderBy(e => e.CreatedAt).Select(e => e.EventType).ToArrayAsync()));
        Assert.Equal(("Binder", "Trade stock"), (collection.Name, collection.Description));
        Assert.Equal((3, "Keep these"), (row.Quantity, row.Notes));
        Assert.Equal([CollectionCardEventType.Removed, CollectionCardEventType.Added], history);
        // Single use: the same token cannot restore twice.
        Assert.Equal(HttpStatusCode.Conflict, (await UndoAsync(token, deleted)).StatusCode);
    }

    [Fact]
    public async Task DeletingAPublishedDeckHidesItsPostAndCommentsUntilUndoBringsThemBack()
    {
        var token = await SignInAsync("publisher");
        var deck = await CreateAsync(token, "/api/decks", new { name = "Shared deck" });
        var postId = await _api.WithDbAsync(async db =>
        {
            var post = new ForumPost { DeckId = deck, AuthorId = "publisher-id", AuthorUsername = "publisher" };
            db.ForumPosts.Add(post);
            db.ForumComments.Add(new ForumComment { ForumPostId = post.Id, AuthorId = "reader-id", AuthorUsername = "reader", Content = "Lovely curve" });
            await db.SaveChangesAsync();
            return post.Id;
        });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/forum/{postId}", null)).StatusCode);

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/decks/{deck}", token);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("delete", Header(deleted, "X-Compleat-Undo-Kind"));
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/forum/{postId}", null)).StatusCode);
        Assert.DoesNotContain(postId.ToString(), await (await SendAsync(HttpMethod.Get, "/api/forum", null)).Content.ReadAsStringAsync());
        Assert.DoesNotContain(deck, (await ListAsync(token, "/api/decks")).Keys);
        // Hidden, not deleted: the rows wait for Undo or the purge.
        Assert.Equal((1, 1), await _api.WithDbAsync(async db => (
            await db.ForumPosts.IgnoreQueryFilters().CountAsync(p => p.Id == postId),
            await db.ForumComments.IgnoreQueryFilters().CountAsync(c => c.ForumPostId == postId))));

        Assert.Equal(HttpStatusCode.NoContent, (await UndoAsync(token, deleted)).StatusCode);

        var restored = await SendAsync(HttpMethod.Get, $"/api/forum/{postId}", null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var doc = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
        Assert.Equal("Shared deck", doc.RootElement.GetProperty("deckName").GetString());
        Assert.Equal("Lovely curve", Assert.Single(doc.RootElement.GetProperty("comments").EnumerateArray()).GetProperty("content").GetString());
    }

    [Fact]
    public async Task MergeThatDeletesItsSourceOffersUndoThatRestoresBothCollections()
    {
        var token = await SignInAsync("merger");
        var source = await CreateAsync(token, "/api/collections", new { name = "Old binder" });
        var target = await CreateAsync(token, "/api/collections", new { name = "Main binder" });
        await SeedCardAsync(source, Oracle, 2);
        await SeedCardAsync(target, Oracle, 1);
        await SeedCardAsync(target, OtherOracle, 1);

        var merged = await SendAsync(HttpMethod.Post, $"/api/collections/{target}/merge", token, new { sourceCollectionId = source, deleteSource = true });

        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        Assert.Equal("merge", Header(merged, "X-Compleat-Undo-Kind"));
        Assert.Equal($"{target},{source}", Header(merged, "X-Compleat-Undo-Collections"));
        using (var doc = JsonDocument.Parse(await merged.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("sourceDeleted").GetBoolean());
            Assert.Equal("Main binder", doc.RootElement.GetProperty("target").GetProperty("name").GetString());
        }
        var afterMerge = await ListAsync(token);
        Assert.DoesNotContain(source, afterMerge.Keys);
        Assert.Equal(4, afterMerge[target]);

        Assert.Equal(HttpStatusCode.NoContent, (await UndoAsync(token, merged)).StatusCode);

        var afterUndo = await ListAsync(token);
        Assert.Equal(2, afterUndo[source]);
        Assert.Equal(2, afterUndo[target]);
    }

    [Fact]
    public async Task AnotherUserCanNeitherDeleteACollectionNorUndoItsDeletion()
    {
        var owner = await SignInAsync("owner");
        var stranger = await SignInAsync("stranger");
        var binder = await CreateAsync(owner, "/api/collections", new { name = "Binder" });

        var refused = await SendAsync(HttpMethod.Delete, $"/api/collections/{binder}", stranger);

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.False(refused.Headers.Contains("X-Compleat-Undo"));
        Assert.Contains(binder, (await ListAsync(owner)).Keys);

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/collections/{binder}", owner);
        Assert.Equal(HttpStatusCode.NotFound, (await UndoAsync(stranger, deleted)).StatusCode);
        Assert.DoesNotContain(binder, (await ListAsync(owner)).Keys);
    }
}

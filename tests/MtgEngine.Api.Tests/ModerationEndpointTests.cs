using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// MtgEngine#139 through the real pipeline: who gets past the Moderator policy, what the
/// request validation refuses, and that the forum reads see the signed-in reader's blocks.
/// </summary>
public sealed class ModerationEndpointTests : IDisposable
{
    private static readonly Guid ModeratorId = Guid.Parse("7a6e0f00-0000-4000-8000-000000000139");

    private readonly ApiFactory _api = new(
        ("Moderation:ModeratorUserIds:0", ModeratorId.ToString().ToUpperInvariant()),
        ("RateLimiting:ForumWrite:PermitLimit", "1000"),
        // The lowest valid cap: each test files at most one report per member.
        ("Moderation:MaxReportsPerDay", "1"));

    private readonly HttpClient _http;

    public ModerationEndpointTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private async Task<string> SignInAsync(string username, Guid? id = null)
    {
        if (id is { } fixedId)
            await _api.WithDbAsync(async db =>
            {
                db.Users.Add(new User { Id = fixedId, Username = username, Email = username + "@example.test", PasswordHash = PasswordHasher.Hash(ApiFactory.Password) });
                return await db.SaveChangesAsync();
            });
        else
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

    /// <summary>Publishes a deck for the signed-in <paramref name="token"/> holder; the post id.</summary>
    private async Task<Guid> PublishAsync(string token)
    {
        var deck = await SendAsync(HttpMethod.Post, "/api/decks", token, new { name = "Deck", format = "commander" });
        Assert.Equal(HttpStatusCode.Created, deck.StatusCode);
        var deckId = (await deck.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var post = await SendAsync(HttpMethod.Post, "/api/forum", token, new { deckId });
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        return (await post.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task The_queue_refuses_an_anonymous_caller()
    {
        var response = await SendAsync(HttpMethod.Get, "/api/moderation/reports", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_queue_forbids_a_member_who_is_not_a_moderator()
    {
        var member = await SignInAsync("member");

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/moderation/reports", member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/moderation/actions", member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/moderation/actions", member,
            new { kind = "Profile", targetId = ModeratorId.ToString(), action = "Dismiss" })).StatusCode);
    }

    [Fact]
    public async Task A_configured_moderator_sees_the_queue_and_hides_a_reported_post()
    {
        var author = await SignInAsync("author");
        var reader = await SignInAsync("reader");
        var moderator = await SignInAsync("moderator", ModeratorId);
        var post = await PublishAsync(author);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/safety/reports", reader,
            new { kind = "Post", targetId = post.ToString(), reason = "Spam" })).StatusCode);

        var queue = await SendAsync(HttpMethod.Get, "/api/moderation/reports", moderator);
        Assert.Equal(HttpStatusCode.OK, queue.StatusCode);
        var entry = Assert.Single((await queue.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        Assert.Equal(("Post", post.ToString(), 1), (entry.GetProperty("kind").GetString(), entry.GetProperty("targetId").GetString(), entry.GetProperty("reportCount").GetInt32()));

        var hide = await SendAsync(HttpMethod.Post, "/api/moderation/actions", moderator,
            new { kind = "Post", targetId = post.ToString(), action = "Hide" });

        Assert.Equal(HttpStatusCode.NoContent, hide.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/forum/{post}", null)).StatusCode);
    }

    [Fact]
    public async Task A_report_with_a_reason_outside_the_enum_is_a_bad_request()
    {
        var author = await SignInAsync("author");
        var reader = await SignInAsync("reader");
        var post = await PublishAsync(author);

        var response = await SendAsync(HttpMethod.Post, "/api/safety/reports", reader,
            new { kind = "Post", targetId = post.ToString(), reason = 99 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Reason", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await _api.WithDbAsync(db => Task.FromResult(db.ContentReports.Count())));
    }

    [Fact]
    public async Task A_report_of_a_kind_outside_the_enum_is_a_bad_request()
    {
        var reader = await SignInAsync("reader");

        var response = await SendAsync(HttpMethod.Post, "/api/safety/reports", reader,
            new { kind = 99, targetId = "author", reason = "Spam" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Kind", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_moderation_action_outside_the_enum_is_a_bad_request()
    {
        var moderator = await SignInAsync("moderator", ModeratorId);

        var response = await SendAsync(HttpMethod.Post, "/api/moderation/actions", moderator,
            new { kind = "Profile", targetId = ModeratorId.ToString(), action = 99 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Action", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_signed_in_forum_list_leaves_out_an_author_the_reader_blocked()
    {
        var author = await SignInAsync("author");
        var reader = await SignInAsync("reader");
        var post = await PublishAsync(author);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, "/api/safety/blocks/author", reader)).StatusCode);

        Assert.Empty((await (await SendAsync(HttpMethod.Get, "/api/forum", reader)).Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/forum/{post}", reader)).StatusCode);
        Assert.Single((await (await SendAsync(HttpMethod.Get, "/api/forum", null)).Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
    }

    [Fact]
    public async Task A_blocked_member_commenting_gets_a_conflict()
    {
        var author = await SignInAsync("author");
        var reader = await SignInAsync("reader");
        var post = await PublishAsync(author);
        await SendAsync(HttpMethod.Put, "/api/safety/blocks/reader", author);

        var response = await SendAsync(HttpMethod.Post, $"/api/forum/{post}/comments", reader, new { content = "hi" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("You can't comment on this deck.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deck_owner_block_makes_the_comment_not_found_for_reports_and_hides_until_unblock()
    {
        var alice = await SignInAsync("alice");
        var bob = await SignInAsync("bob");
        var carol = await SignInAsync("carol");
        var post = await PublishAsync(alice);
        var path = $"/api/forum/{post}/comments";
        using var created = await SendAsync(HttpMethod.Post, path, bob, new { content = "original" });
        var id = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var report = new { kind = "Comment", targetId = id.ToString(), reason = "Spam" };
        var hide = $"/api/safety/hidden/Comment/{id}";
        const string block = "/api/safety/blocks/bob";

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, block, alice)).StatusCode);
        using var refused = await SendAsync(HttpMethod.Post, "/api/safety/reports", carol, report);
        using var hidden = await SendAsync(HttpMethod.Put, hide, carol);
        foreach (var response in new[] { refused, hidden })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("That content was not found.", problem.GetProperty("detail").GetString());
        }
        using var edit = await SendAsync(HttpMethod.Put, $"{path}/{id}", bob, new { content = "changed" });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("You can't comment on this deck.", (await edit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, block, alice)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, hide, carol)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/safety/reports", alice, report)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, block, alice)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"{path}/{id}", alice)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"{path}/{id}", bob)).StatusCode);
        using var history = await SendAsync(HttpMethod.Get, "/api/users/bob/comments", bob);
        Assert.Empty((await history.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_reported_comment_disappears_from_personal_hides_and_public_pages_but_moderators_can_resolve_it()
    {
        var alice = await SignInAsync("alice");
        var bob = await SignInAsync("bob");
        var carol = await SignInAsync("carol");
        var mod = await SignInAsync("moderator", ModeratorId);
        var post = await PublishAsync(alice);
        // The part worth reporting stands after the first 140 characters.
        var text = new string('a', 300) + " the threat";
        using var created = await SendAsync(HttpMethod.Post, $"/api/forum/{post}/comments", bob, new { content = text });
        var id = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/safety/reports", carol,
            new { kind = "Comment", targetId = id.ToString(), reason = "Spam" })).StatusCode);

        async Task<JsonElement> ReadAsync(string path, string token)
        {
            using var response = await SendAsync(HttpMethod.Get, path, token);
            return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task CheckAsync(Guid[] expected)
        {
            var detail = await ReadAsync($"/api/forum/{post}", mod);
            Assert.Equal(expected, detail.GetProperty("comments").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()));
            var feed = Assert.Single((await ReadAsync("/api/forum", mod)).EnumerateArray());
            Assert.Equal(expected.Length, feed.GetProperty("commentCount").GetInt32());
            var hidden = await ReadAsync("/api/safety/hidden", carol);
            Assert.Equal(expected, hidden.EnumerateArray().Select(c => c.GetProperty("id").GetGuid()));
        }

        const string block = "/api/safety/blocks/bob";
        const string queue = "/api/moderation/reports";
        await CheckAsync([id]);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Put, block, alice)).StatusCode);
        await CheckAsync([]);
        var entry = Assert.Single((await ReadAsync(queue, mod)).EnumerateArray());
        Assert.Equal(id, entry.GetProperty("targetId").GetGuid());
        Assert.Equal(text[..140], entry.GetProperty("excerpt").GetString());
        Assert.Equal(text, entry.GetProperty("content").GetString());
        Assert.False(entry.GetProperty("isHidden").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/moderation/actions", mod,
            new { kind = "Comment", targetId = id.ToString(), action = "Dismiss" })).StatusCode);
        Assert.Empty((await ReadAsync(queue, mod)).EnumerateArray());
        await CheckAsync([]);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, block, alice)).StatusCode);
        await CheckAsync([id]);
    }

    [Fact]
    public void A_report_cap_below_one_stops_startup()
    {
        using var api = new ApiFactory(("Moderation:MaxReportsPerDay", "0"));

        var failure = Assert.ThrowsAny<Exception>(() => api.Client());

        Assert.Contains("Moderation:MaxReportsPerDay must be at least 1.", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hiding_a_profile_through_the_route_is_a_bad_request()
    {
        var reader = await SignInAsync("reader");

        var response = await SendAsync(HttpMethod.Put, $"/api/safety/hidden/Profile/{Guid.NewGuid()}", reader);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

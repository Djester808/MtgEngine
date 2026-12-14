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

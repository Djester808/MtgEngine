using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Only a post's or comment's author can change it. Another signed-in user, or the author
/// naming a comment that is not on that post, gets 404 and changes nothing.
/// </summary>
public sealed class ForumWriteOwnershipTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public ForumWriteOwnershipTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private async Task<string> SignInAsync(string name)
    {
        await _api.AddUserAsync(name);
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = name.ToLowerInvariant(), password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<Guid> CreateAsync(string path, object body, string token)
    {
        var response = await _http.SendAsync(ApiFactory.Post(path, body, token));
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>The author's published deck with the author's comment on it.</summary>
    private async Task<(Guid Post, Guid Comment)> PostWithCommentAsync(string author)
    {
        var deck = await CreateAsync("/api/decks", new { name = "Atraxa", format = "commander" }, author);
        var post = await CreateAsync("/api/forum", new { deckId = deck }, author);
        var comment = await CreateAsync($"/api/forum/{post}/comments", new { content = "Nice list" }, author);
        return (post, comment);
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return _http.SendAsync(request);
    }

    private Task<string> CommentTextAsync() => _api.WithDbAsync(db => db.ForumComments.Select(c => c.Content).SingleAsync());

    [Fact]
    public async Task Only_the_author_can_edit_a_comment()
    {
        var author = await SignInAsync("Jace");
        var stranger = await SignInAsync("Liliana");
        var (post, comment) = await PostWithCommentAsync(author);

        var byStranger = await SendAsync(HttpMethod.Put, $"/api/forum/{post}/comments/{comment}", stranger, new { content = "Vandalised" });
        var unknownComment = await SendAsync(HttpMethod.Put, $"/api/forum/{post}/comments/{Guid.NewGuid()}", author, new { content = "Elsewhere" });
        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownComment.StatusCode);
        Assert.Equal("Nice list", await CommentTextAsync());

        var byAuthor = await SendAsync(HttpMethod.Put, $"/api/forum/{post}/comments/{comment}", author, new { content = "Edited" });
        Assert.Equal(HttpStatusCode.OK, byAuthor.StatusCode);
        Assert.Equal("Edited", await CommentTextAsync());
    }

    [Fact]
    public async Task Only_the_author_can_delete_a_comment()
    {
        var author = await SignInAsync("Jace");
        var stranger = await SignInAsync("Liliana");
        var (post, comment) = await PostWithCommentAsync(author);

        var byStranger = await SendAsync(HttpMethod.Delete, $"/api/forum/{post}/comments/{comment}", stranger);
        var unknownComment = await SendAsync(HttpMethod.Delete, $"/api/forum/{post}/comments/{Guid.NewGuid()}", author);
        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownComment.StatusCode);
        Assert.Equal(1, await _api.WithDbAsync(db => db.ForumComments.CountAsync()));

        var byAuthor = await SendAsync(HttpMethod.Delete, $"/api/forum/{post}/comments/{comment}", author);
        Assert.Equal(HttpStatusCode.NoContent, byAuthor.StatusCode);
        Assert.Equal(0, await _api.WithDbAsync(db => db.ForumComments.CountAsync()));
    }

    [Fact]
    public async Task Only_the_author_can_delete_a_post()
    {
        var author = await SignInAsync("Jace");
        var stranger = await SignInAsync("Liliana");
        var (post, _) = await PostWithCommentAsync(author);

        var byStranger = await SendAsync(HttpMethod.Delete, $"/api/forum/{post}", stranger);
        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(1, await _api.WithDbAsync(db => db.ForumPosts.CountAsync()));

        var byAuthor = await SendAsync(HttpMethod.Delete, $"/api/forum/{post}", author);
        Assert.Equal(HttpStatusCode.NoContent, byAuthor.StatusCode);
        Assert.Equal(0, await _api.WithDbAsync(db => db.ForumPosts.CountAsync()));
    }
}

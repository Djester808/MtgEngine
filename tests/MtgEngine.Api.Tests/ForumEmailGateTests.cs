using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>ForumService and AiExceptionHandler through HTTP, including changes to the account's verified address.</summary>
public sealed class ForumEmailGateTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly EmailVerificationEndpointTests.Mailbox _mail = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public ForumEmailGateTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAccountEmailSender>(_mail)));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
        });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private async Task SignInAsync(string path, object credentials)
    {
        _http.DefaultRequestHeaders.Authorization = null;
        using var response = await _http.PostAsJsonAsync(path, credentials);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var login = await response.Content.ReadFromJsonAsync<AuthTokenResponse>();
        _http.DefaultRequestHeaders.Authorization = new("Bearer", login!.Token);
    }

    private Task LoginAsync(User user) =>
        SignInAsync("/api/auth/login", new { user.Username, password = ApiFactory.Password });

    private async Task<User> UnverifiedAsync()
    {
        var user = await _api.AddUserAsync("reader", verified: false);
        await LoginAsync(user);
        return user;
    }

    private async Task VerifyAsync()
    {
        using var response = await _http.PostAsJsonAsync("/api/account/verify-email", new { code = _mail.Code });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // Content written before the rule, or while the author had a different, verified address.
    private Task<ForumPost> SeedPostAsync(User author, string? comment = null) => _api.WithDbAsync(async db =>
    {
        var id = author.Id.ToString();
        var deck = new Collection(id, "Atraxa", isDeck: true);
        var post = new ForumPost { DeckId = deck.Id, AuthorId = id, AuthorUsername = author.Username };
        if (comment is not null)
            post.Comments.Add(new ForumComment { AuthorId = id, AuthorUsername = author.Username, Content = comment });
        db.Collections.Add(deck);
        db.ForumPosts.Add(post);
        await db.SaveChangesAsync();
        return post;
    });

    private Task<HttpResponseMessage> CommentAsync(Guid postId, string content = "Nice deck") =>
        _http.PostAsJsonAsync($"/api/forum/{postId}/comments", new { content });

    private static async Task AssertVerificationRequiredAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(403, problem.GetProperty("status").GetInt32());
        Assert.Equal("Email not verified", problem.GetProperty("title").GetString());
        Assert.Equal("Verify your email before you post. You can do it in Account & security.", problem.GetProperty("detail").GetString());
        Assert.True(problem.GetProperty("emailVerificationRequired").GetBoolean());
    }

    [Fact]
    public async Task An_unverified_owner_cannot_publish_a_deck()
    {
        var owner = await UnverifiedAsync();
        var deck = new Collection(owner.Id.ToString(), "Atraxa", isDeck: true);
        await _api.WithDbAsync(db =>
        {
            db.Collections.Add(deck);
            return db.SaveChangesAsync();
        });

        using var response = await _http.PostAsJsonAsync("/api/forum", new { deckId = deck.Id });

        await AssertVerificationRequiredAsync(response);
        Assert.False(await _api.WithDbAsync(db => db.ForumPosts.IgnoreQueryFilters().AnyAsync()));
    }

    [Fact]
    public async Task An_unverified_owner_cannot_replace_a_published_description()
    {
        var post = await SeedPostAsync(await UnverifiedAsync());

        using var response = await _http.PostAsJsonAsync("/api/forum", new { post.DeckId, description = "Replacement" });

        await AssertVerificationRequiredAsync(response);
        var stored = await _api.WithDbAsync(db => db.ForumPosts.IgnoreQueryFilters().SingleAsync());
        Assert.Equal(post.Id, stored.Id);
        Assert.Null(stored.Description);
        Assert.Equal(post.UpdatedAt, stored.UpdatedAt);
    }

    [Fact]
    public async Task An_unverified_reader_cannot_comment_on_a_verified_authors_post()
    {
        var post = await SeedPostAsync(await _api.AddUserAsync("author"));
        await UnverifiedAsync();

        using var response = await CommentAsync(post.Id);

        await AssertVerificationRequiredAsync(response);
        Assert.False(await _api.WithDbAsync(db => db.ForumComments.IgnoreQueryFilters().AnyAsync()));
    }

    [Fact]
    public async Task An_unverified_author_cannot_rewrite_an_older_comment()
    {
        var post = await SeedPostAsync(await UnverifiedAsync(), "Original");
        var comment = Assert.Single(post.Comments);

        using var response = await _http.PutAsJsonAsync($"/api/forum/{post.Id}/comments/{comment.Id}", new { content = "Rewritten" });

        await AssertVerificationRequiredAsync(response);
        var stored = await _api.WithDbAsync(db => db.ForumComments.IgnoreQueryFilters().SingleAsync());
        Assert.Equal(comment.Id, stored.Id);
        Assert.Equal("Original", stored.Content);
        Assert.Equal(comment.UpdatedAt, stored.UpdatedAt);
    }

    [Fact]
    public async Task An_unverified_author_can_delete_their_comment_and_post()
    {
        var post = await SeedPostAsync(await UnverifiedAsync(), "Original");
        var path = $"/api/forum/{post.Id}";

        using var comment = await _http.DeleteAsync($"{path}/comments/{Assert.Single(post.Comments).Id}");
        Assert.Equal(HttpStatusCode.NoContent, comment.StatusCode);
        Assert.False(await _api.WithDbAsync(db => db.ForumComments.IgnoreQueryFilters().AnyAsync()));

        using var deleted = await _http.DeleteAsync(path);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(await _api.WithDbAsync(db => db.ForumPosts.IgnoreQueryFilters().AnyAsync()));
    }

    [Fact]
    public async Task An_unverified_reader_can_see_the_feed_and_post()
    {
        var post = await SeedPostAsync(await _api.AddUserAsync("author"));
        await UnverifiedAsync();

        using var feed = await _http.GetAsync("/api/forum");
        Assert.Equal(HttpStatusCode.OK, feed.StatusCode);
        var posts = await feed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(post.Id, Assert.Single(posts.EnumerateArray()).GetProperty("id").GetGuid());

        using var detail = await _http.GetAsync($"/api/forum/{post.Id}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(post.Id, (await detail.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Verification_allows_commenting_with_the_same_registration_token()
    {
        var post = await SeedPostAsync(await _api.AddUserAsync("author"));
        var registration = new
        {
            username = "nissa",
            email = "nissa@example.test",
            password = ApiFactory.Password,
            acceptedTerms = true,
        };
        await SignInAsync("/api/auth/register", registration);
        using var before = await CommentAsync(post.Id);
        await AssertVerificationRequiredAsync(before);

        await VerifyAsync();

        using var after = await CommentAsync(post.Id);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        var stored = await _api.WithDbAsync(db => db.ForumComments.SingleAsync());
        Assert.Equal("nissa", stored.AuthorUsername);
        Assert.Equal("Nice deck", stored.Content);
    }

    [Fact]
    public async Task Changing_a_verified_address_requires_verification_again_after_sign_in()
    {
        var user = await _api.AddUserAsync("reader");
        var post = await SeedPostAsync(user);
        await LoginAsync(user);
        using var before = await CommentAsync(post.Id);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        var change = new
        {
            currentPassword = ApiFactory.Password,
            email = "changed@example.test",
        };
        using var changed = await _http.PutAsJsonAsync("/api/account/email", change);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        await LoginAsync(user);

        using var after = await CommentAsync(post.Id, "Second");
        await AssertVerificationRequiredAsync(after);
        Assert.Equal("Nice deck", await _api.WithDbAsync(db => db.ForumComments.Select(c => c.Content).SingleAsync()));
    }

    [Fact]
    public async Task Only_a_verified_caller_learns_that_the_post_is_missing()
    {
        var id = Guid.NewGuid();
        var verified = await _api.AddUserAsync("member");
        await UnverifiedAsync();
        using var refused = await CommentAsync(id);
        await AssertVerificationRequiredAsync(refused);

        await LoginAsync(verified);
        using var missing = await CommentAsync(id);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var problem = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Forum post not found", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Verification_precedes_deck_and_comment_lookups()
    {
        await UnverifiedAsync();
        using var publish = await _http.PostAsJsonAsync("/api/forum", new { deckId = Guid.NewGuid() });
        await AssertVerificationRequiredAsync(publish);
        var path = $"/api/forum/{Guid.NewGuid()}/comments/{Guid.NewGuid()}";
        using var edit = await _http.PutAsJsonAsync(path, new { content = "Edited" });
        await AssertVerificationRequiredAsync(edit);
    }

    [Fact]
    public async Task Empty_comment_text_fails_validation_before_verification()
    {
        await UnverifiedAsync();
        using var response = await CommentAsync(Guid.NewGuid(), "");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEmpty(problem.GetProperty("errors").GetProperty("Content").EnumerateArray());
    }

    [Fact]
    public async Task A_block_is_disclosed_only_after_verification_and_carries_no_verification_flag()
    {
        var author = await _api.AddUserAsync("author");
        var post = await SeedPostAsync(author);
        var reader = await UnverifiedAsync();
        await _api.WithDbAsync(db =>
        {
            db.UserBlocks.Add(new UserBlock
            {
                BlockerId = author.Id.ToString(),
                BlockedId = reader.Id.ToString(),
                CreatedAt = DateTime.UtcNow,
            });
            return db.SaveChangesAsync();
        });
        using var before = await CommentAsync(post.Id);
        await AssertVerificationRequiredAsync(before);

        using var resend = await _http.PostAsJsonAsync("/api/account/verify-email/resend", new { });
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
        await VerifyAsync();
        using var blocked = await CommentAsync(post.Id);

        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var problem = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("You can't comment on this deck.", problem.GetProperty("detail").GetString());
        Assert.False(problem.TryGetProperty("emailVerificationRequired", out _));
    }
}

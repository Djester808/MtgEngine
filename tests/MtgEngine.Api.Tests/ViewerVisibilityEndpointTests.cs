using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>ContentVisibility across the public reads (#279), with real bearer tokens and SQLite.</summary>
public sealed class ViewerVisibilityEndpointTests : IDisposable
{
    private const string Commander = "00000000-0000-4000-8000-000000000279";
    private const string Block = "/api/safety/blocks/bob";
    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public ViewerVisibilityEndpointTests()
    {
        var cards = new AiFakes.Cards();
        cards.ById[Commander] = new CardDefinition { OracleId = Commander, Name = "Millicent, Restless Revenant" };
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(cards);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private sealed record Member(User User, string Token);

    private async Task<Member> JoinAsync(string username)
    {
        var user = await _api.AddUserAsync(username);
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username, password = ApiFactory.Password });
        var body = await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return new Member(user, body.GetProperty("token").GetString()!);
    }

    private async Task<T> ReadAsync<T>(string path, Member? viewer, bool expectNoStore = false)
    {
        using var request = ApiFactory.Get(path, viewer?.Token);
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        if (expectNoStore)
            Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private async Task ChangeAsync(Member viewer, string path, bool remove = false)
    {
        using var request = new HttpRequestMessage(remove ? HttpMethod.Delete : HttpMethod.Put, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewer.Token);
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<ForumPost> PublishAsync(Member member, int minute)
    {
        var deck = new Collection(member.User.Id.ToString(), $"Deck {minute}", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = Commander,
            UpdatedAt = DateTime.UnixEpoch.AddMinutes(minute),
        };
        var post = new ForumPost
        {
            DeckId = deck.Id,
            AuthorId = deck.UserId,
            AuthorUsername = member.User.Username,
            PublishedAt = deck.UpdatedAt,
        };
        await _api.WithDbAsync(db =>
        {
            db.AddRange(deck, post);
            return db.SaveChangesAsync();
        });
        return post;
    }

    private async Task<Guid> CommentAsync(Member member, ForumPost post, int minute)
    {
        var comment = new ForumComment
        {
            AuthorId = member.User.Id.ToString(),
            AuthorUsername = member.User.Username,
            ForumPostId = post.Id,
            Content = $"Reply {minute}",
            CreatedAt = DateTime.UnixEpoch.AddMinutes(minute),
        };
        await _api.WithDbAsync(db =>
        {
            db.ForumComments.Add(comment);
            return db.SaveChangesAsync();
        });
        return comment.Id;
    }

    [Fact]
    public async Task Commander_decks_fill_the_limit_across_blocks_and_hides_without_changing_popularity()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var newest = await PublishAsync(carol, 4);
        var blocked = await PublishAsync(bob, 3);
        var hidden = await PublishAsync(carol, 2);
        var oldest = await PublishAsync(alice, 1);
        await ChangeAsync(alice, Block);
        await ChangeAsync(alice, $"/api/safety/hidden/Post/{hidden.Id}");

        const string path = $"/api/commanders/{Commander}";
        async Task<IEnumerable<Guid>> Posts(Member? viewer)
        {
            var decks = await ReadAsync<CommanderDeckDto[]>(path + "/decks?limit=2", viewer);
            var feed = await ReadAsync<ForumPostSummaryDto[]>("/api/forum?limit=2", viewer);
            var ids = decks.Select(d => d.ForumPostId).ToArray();
            Assert.Equal(feed.Select(p => p.Id), ids);
            return ids;
        }

        Assert.Equal([newest.Id, oldest.Id], await Posts(alice));
        foreach (var viewer in new Member?[] { bob, carol, null })
        {
            Assert.Equal([newest.Id, blocked.Id], await Posts(viewer));
            var all = await ReadAsync<CommanderDeckDto[]>(path + "/decks", viewer, expectNoStore: true);
            Assert.Equal([newest.Id, blocked.Id, hidden.Id, oldest.Id], all.Select(d => d.ForumPostId));
        }
        foreach (var viewer in new Member?[] { alice, bob, carol, null })
        {
            Assert.Equal(4, (await ReadAsync<CommanderProfileDto>(path, viewer)).DeckCount);
            Assert.Equal(4, Assert.Single(await ReadAsync<CommanderSummaryDto[]>("/api/commanders", viewer)).DeckCount);
        }

        await ChangeAsync(alice, Block, remove: true);
        Assert.Equal([newest.Id, blocked.Id], await Posts(alice));
    }

    [Fact]
    public async Task Only_the_blocker_sees_the_flag_and_empty_profile_tabs_until_unblock()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var deck = await PublishAsync(bob, 1);
        var other = await PublishAsync(alice, 2);
        var reply = await CommentAsync(bob, other, 3);
        await ChangeAsync(alice, Block);

        async Task CheckAsync(Member? viewer, bool blocked, Guid[] comments)
        {
            const string path = "/api/users/bob";
            var body = await ReadAsync<JsonElement>(path, viewer);
            var profile = body.Deserialize<UserProfileDto>(JsonSerializerOptions.Web)!;
            var history = await ReadAsync<UserCommentPageDto>(path + "/comments", viewer);
            Assert.Equal("bob", profile.Username);
            Guid[] posts = blocked ? [] : [deck.Id];
            Assert.Equal(posts, profile.PublishedDecks.Select(p => p.Id));
            Assert.Equal(posts, profile.TopDecks.Select(p => p.Id));
            Assert.Equal(posts.Select(id => (Guid?)id), profile.RecentlyActive.Select(d => d.ForumPostId));
            Assert.Equal(1, profile.Stats.DecksBuilt);
            Assert.Equal(posts.Length, profile.DeckCount);
            Assert.Equal(posts.Length, profile.Stats.DecksPublished);
            Assert.Equal(comments, profile.RecentComments.Select(c => c.CommentId));
            Assert.Equal(comments, history.Items.Select(c => c.CommentId));
            Assert.Equal(comments.Length, history.Total);
            Assert.Equal(comments.Length, profile.CommentCount);
            Assert.Equal(comments.Length, profile.Stats.CommentsPosted);
            Assert.Equal(blocked, body.GetProperty("blockedByViewer").GetBoolean());
        }

        await CheckAsync(alice, true, []);
        await CheckAsync(bob, false, [reply]);
        await CheckAsync(carol, false, []);
        await CheckAsync(null, false, []);
        var reverse = await ReadAsync<JsonElement>("/api/users/alice", bob);
        Assert.False(reverse.GetProperty("blockedByViewer").GetBoolean());
        Assert.Equal(other.Id, Assert.Single(reverse.GetProperty("publishedDecks").EnumerateArray()).GetProperty("id").GetGuid());
        var directory = await ReadAsync<PlayerSummaryDto[]>("/api/users", alice);
        var entry = Assert.Single(directory, p => p.Username == "bob");
        Assert.Equal((1, 0), (entry.DeckCount, entry.CommentCount));

        await ChangeAsync(alice, Block, remove: true);
        await CheckAsync(alice, false, [reply]);
    }

    [Fact]
    public async Task Blocking_removes_only_that_authors_comments_on_the_owners_decks_from_pages_and_counts_until_unblock()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var mine = await PublishAsync(alice, 1);
        var other = await PublishAsync(carol, 2);
        var elsewhere = await CommentAsync(bob, other, 3);
        var removed = await CommentAsync(bob, mine, 4);
        var retained = await CommentAsync(carol, mine, 5);

        async Task CheckAsync(bool blocked)
        {
            Guid[] expected = blocked ? [retained] : [removed, retained];
            foreach (var viewer in new Member?[] { null, carol, alice, bob })
            {
                var page = await ReadAsync<ForumPostDetailDto>($"/api/forum/{mine.Id}", viewer);
                Assert.Equal(expected, page.Comments.Select(c => c.Id));
                var feed = await ReadAsync<ForumPostSummaryDto[]>("/api/forum", viewer);
                var owner = await ReadAsync<UserProfileDto>("/api/users/alice", viewer);
                Assert.Equal(expected.Length, Assert.Single(feed, p => p.Id == mine.Id).CommentCount);
                Assert.Equal(expected.Length, Assert.Single(owner.PublishedDecks).CommentCount);
                Assert.Equal(expected.Length, Assert.Single(owner.TopDecks).CommentCount);
                Assert.Equal(expected.Length, owner.Stats.CommentsReceived);

                Guid[] onOther = blocked && viewer == alice ? [] : [elsewhere];
                var untouched = await ReadAsync<ForumPostDetailDto>($"/api/forum/{other.Id}", viewer);
                Assert.Equal(onOther, untouched.Comments.Select(c => c.Id));
                Assert.Equal(onOther.Length, Assert.Single(feed, p => p.Id == other.Id).CommentCount);
            }
            using var publish = ApiFactory.Post("/api/forum", new { deckId = mine.DeckId }, alice.Token);
            using var response = await _http.SendAsync(publish);
            var summary = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ForumPostSummaryDto>();
            Assert.Equal(expected.Length, summary!.CommentCount);
        }

        await CheckAsync(false);
        await ChangeAsync(alice, Block);
        await CheckAsync(true);
        await ChangeAsync(alice, Block, remove: true);
        await CheckAsync(false);
    }

    [Fact]
    public async Task A_block_keeps_the_authors_history_but_excludes_the_comment_before_public_paging_and_directory_ranking()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var mine = await PublishAsync(alice, 1);
        var other = await PublishAsync(carol, 2);
        var elsewhere = await CommentAsync(bob, other, 3);
        var latest = await CommentAsync(bob, mine, 4);
        Guid[] both = [latest, elsewhere];
        // Equal deck counts. With one public comment each, Alice wins the tie by name.
        var reverse = await PublishAsync(bob, 5);
        await CommentAsync(alice, reverse, 6);

        async Task CheckAsync(bool blocked)
        {
            foreach (var viewer in new Member?[] { null, carol, alice, bob })
            {
                Guid[] expected = !blocked || viewer == bob ? both : viewer == alice ? [] : [elsewhere];
                var profile = await ReadAsync<UserProfileDto>("/api/users/bob", viewer, expectNoStore: true);
                Assert.Equal(expected, profile.RecentComments.Select(c => c.CommentId));
                Assert.Equal(expected.Length, profile.CommentCount);
                Assert.Equal(expected.Length, profile.Stats.CommentsPosted);
                var history = await ReadAsync<UserCommentPageDto>("/api/users/bob/comments?pageSize=1", viewer, expectNoStore: true);
                Assert.Equal(expected.Take(1), history.Items.Select(c => c.CommentId));
                Assert.Equal(expected.Length, history.Total);
                var directory = await ReadAsync<PlayerSummaryDto[]>("/api/users", viewer, expectNoStore: true);
                Assert.Equal(blocked ? 1 : 2, Assert.Single(directory, p => p.Username == "bob").CommentCount);
                Assert.Equal(blocked ? "alice" : "bob", directory[0].Username);
            }
            var me = await ReadAsync<MyProfileDto>("/api/profile/me", bob);
            Assert.Equal(both, me.Profile.RecentComments.Select(c => c.CommentId));
            Assert.Equal(2, me.Profile.Stats.CommentsPosted);
        }

        await CheckAsync(false);
        await ChangeAsync(alice, Block);
        await CheckAsync(true);
        await ChangeAsync(alice, Block, remove: true);
        await CheckAsync(false);
    }

    private async Task<(HttpStatusCode Status, string? Detail)> HideAsync(Member viewer, string kind, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/safety/hidden/{kind}/{id}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewer.Token);
        using var response = await _http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("Post", "You can't hide your own post.")]
    [InlineData("Comment", "You can't hide your own comment.")]
    public async Task Hiding_your_own_content_is_refused_while_someone_elses_is_hidden(string kind, string detail)
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var post = await PublishAsync(alice, 1);
        var id = kind == "Post" ? post.Id : await CommentAsync(alice, post, 2);

        Assert.Equal((HttpStatusCode.BadRequest, detail), await HideAsync(alice, kind, id));
        Assert.Empty(await _api.WithDbAsync(db => db.HiddenContents.ToListAsync()));

        Assert.Equal((HttpStatusCode.NoContent, (string?)null), await HideAsync(bob, kind, id));
        var stored = Assert.Single(await _api.WithDbAsync(db => db.HiddenContents.ToListAsync()));
        Assert.Equal((bob.User.Id.ToString(), id), (stored.UserId, stored.TargetId));
        Assert.Equal((HttpStatusCode.NotFound, "That content was not found."), await HideAsync(alice, kind, Guid.NewGuid()));
    }

    [Fact]
    public async Task The_hidden_list_limit_counts_only_the_rows_it_can_show()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var mine = await PublishAsync(alice, 1);
        var theirs = await PublishAsync(bob, 2);
        ForumComment[] Replies(Member by, ForumPost on, int count) => [.. Enumerable.Range(0, count).Select(i => new ForumComment
        {
            AuthorId = by.User.Id.ToString(),
            AuthorUsername = by.User.Username,
            ForumPostId = on.Id,
            Content = $"Reply {i}",
        })];
        // One more of Bob's than the list serves; 199 of Alice's own plus her post; one a moderator hid.
        var shown = Replies(bob, theirs, 201);
        var own = Replies(alice, mine, 199);
        var moderated = Replies(bob, theirs, 1)[0];
        moderated.HiddenAt = DateTime.UnixEpoch;
        HiddenContent Hide(ContentKind kind, Guid id, int second) =>
            new() { UserId = alice.User.Id.ToString(), Kind = kind, TargetId = id, HiddenAt = DateTime.UnixEpoch.AddSeconds(second) };
        await _api.WithDbAsync(db =>
        {
            db.ForumComments.AddRange([.. shown, .. own, moderated]);
            db.HiddenContents.AddRange(shown.Select((c, i) => Hide(ContentKind.Comment, c.Id, i)));
            // Every row that cannot be listed is newer than every row that can.
            db.HiddenContents.AddRange(own.Select((c, i) => Hide(ContentKind.Comment, c.Id, 1000 + i)));
            db.HiddenContents.Add(Hide(ContentKind.Post, mine.Id, 2000));
            db.HiddenContents.Add(Hide(ContentKind.Comment, moderated.Id, 3000));
            return db.SaveChangesAsync();
        });

        var listed = await ReadAsync<JsonElement>("/api/safety/hidden", alice);

        Assert.Equal(shown.Skip(1).Reverse().Select(c => c.Id), listed.EnumerateArray().Select(h => h.GetProperty("id").GetGuid()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hiding_your_own_post_that_is_gone_from_view_is_not_found(bool deckDeleted)
    {
        var alice = await JoinAsync("alice");
        var post = await PublishAsync(alice, 1);
        await _api.WithDbAsync(db => deckDeleted
            ? db.Collections.Where(c => c.Id == post.DeckId).ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UnixEpoch))
            : db.ForumPosts.Where(p => p.Id == post.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.HiddenAt, DateTime.UnixEpoch)));

        Assert.Equal((HttpStatusCode.NotFound, "That content was not found."), await HideAsync(alice, "Post", post.Id));
        Assert.Empty(await _api.WithDbAsync(db => db.HiddenContents.ToListAsync()));
    }

    [Fact]
    public async Task A_hide_of_your_own_content_stored_earlier_changes_nothing_and_can_still_be_removed()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var post = await PublishAsync(alice, 1);
        var comment = await CommentAsync(alice, post, 2);
        var aliceId = alice.User.Id.ToString();
        await _api.WithDbAsync(db =>
        {
            db.HiddenContents.AddRange(
                new HiddenContent { UserId = aliceId, Kind = ContentKind.Post, TargetId = post.Id },
                new HiddenContent { UserId = aliceId, Kind = ContentKind.Comment, TargetId = comment },
                new HiddenContent { UserId = bob.User.Id.ToString(), Kind = ContentKind.Comment, TargetId = comment });
            return db.SaveChangesAsync();
        });

        var me = await ReadAsync<MyProfileDto>("/api/profile/me", alice);
        Assert.Equal(post.Id, Assert.Single(me.Profile.PublishedDecks).Id);
        Assert.Equal((1, 1), (me.Profile.DeckCount, me.Profile.Stats.DecksPublished));
        Assert.Equal(0, me.PrivateStats.UnpublishedDecks);
        Assert.Equal((1, 1), (me.Profile.CommentCount, me.Profile.Stats.CommentsPosted));
        var history = await ReadAsync<UserCommentPageDto>("/api/users/alice/comments", alice);
        Assert.Equal(comment, Assert.Single(history.Items).CommentId);
        Assert.Equal(1, Assert.Single(await ReadAsync<ForumPostSummaryDto[]>("/api/forum", alice)).CommentCount);
        var page = await ReadAsync<ForumPostDetailDto>($"/api/forum/{post.Id}", alice);
        Assert.Equal(comment, Assert.Single(page.Comments).Id);
        Assert.Empty((await ReadAsync<JsonElement>("/api/safety/hidden", alice)).EnumerateArray());
        // Another member's hide of the same comment still works.
        Assert.Empty((await ReadAsync<ForumPostDetailDto>($"/api/forum/{post.Id}", bob)).Comments);
        var listed = Assert.Single((await ReadAsync<JsonElement>("/api/safety/hidden", bob)).EnumerateArray());
        Assert.Equal(comment, listed.GetProperty("id").GetGuid());

        await ChangeAsync(alice, $"/api/safety/hidden/Post/{post.Id}", remove: true);
        await ChangeAsync(alice, $"/api/safety/hidden/Comment/{comment}", remove: true);
        Assert.Equal(bob.User.Id.ToString(), Assert.Single(await _api.WithDbAsync(db => db.HiddenContents.ToListAsync())).UserId);
    }

    [Fact]
    public async Task Anonymous_forum_pages_and_counts_cannot_be_cached_across_a_block()
    {
        var deck = await PublishAsync(await JoinAsync("alice"), 1);
        await ReadAsync<ForumPostSummaryDto[]>("/api/forum", null, expectNoStore: true);
        await ReadAsync<ForumPostDetailDto>($"/api/forum/{deck.Id}", null, expectNoStore: true);
    }

    [Fact]
    public async Task Profile_deck_rails_skip_hidden_posts_and_rank_by_visible_comments()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var hidden = await PublishAsync(carol, 7);
        var newer = await PublishAsync(carol, 6);
        var older = await PublishAsync(carol, 5);
        var tail = new List<ForumPost>();
        for (var minute = 4; minute >= 1; minute--)
            tail.Add(await PublishAsync(carol, minute));
        await CommentAsync(bob, newer, 8);
        var hiddenReply = await CommentAsync(carol, newer, 9);
        await CommentAsync(alice, older, 10);
        await ChangeAsync(alice, Block);
        await ChangeAsync(alice, $"/api/safety/hidden/Post/{hidden.Id}");
        await ChangeAsync(alice, $"/api/safety/hidden/Comment/{hiddenReply}");

        const string path = "/api/users/carol";
        var body = await ReadAsync<JsonElement>(path, alice);
        var profile = body.Deserialize<UserProfileDto>(JsonSerializerOptions.Web)!;
        Guid[] visible = [newer.Id, older.Id, .. tail.Select(p => p.Id)];
        Assert.Equal(visible, profile.PublishedDecks.Select(p => p.Id));
        Assert.Equal(visible.Select(id => (Guid?)id), profile.RecentlyActive.Select(d => d.ForumPostId));
        Assert.Equal([older.Id, newer.Id, .. tail.Select(p => p.Id)], profile.TopDecks.Select(p => p.Id));
        Assert.Equal([1, 0, 0, 0, 0, 0], profile.TopDecks.Select(p => p.CommentCount));
        Assert.Equal((6, 6, 1), (profile.DeckCount, profile.Stats.DecksPublished, profile.Stats.CommentsReceived));
        Assert.False(body.GetProperty("blockedByViewer").GetBoolean());
        foreach (var viewer in new Member?[] { carol, bob, null })
        {
            var full = await ReadAsync<UserProfileDto>(path, viewer);
            Assert.Equal([hidden.Id, .. visible], full.PublishedDecks.Select(p => p.Id));
            Assert.Equal(2, full.TopDecks[0].CommentCount);
            Assert.Equal(2, full.Stats.CommentsReceived);
        }

        await ChangeAsync(alice, Block, remove: true);
        var restored = await ReadAsync<UserProfileDto>(path, alice);
        Assert.Equal([(newer.Id, 1), (older.Id, 1)], restored.TopDecks.Take(2).Select(p => (p.Id, p.CommentCount)));
    }

    [Fact]
    public async Task History_filters_comments_and_parent_decks_before_the_total_and_both_page_boundaries()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var carol = await JoinAsync("carol");
        var visible = await PublishAsync(alice, 1);
        var blocked = await PublishAsync(bob, 2);
        var hidden = await PublishAsync(carol, 3);
        var oldest = await CommentAsync(bob, visible, 4);
        var first = await CommentAsync(carol, visible, 24);
        var onBlocked = await CommentAsync(carol, blocked, 23);
        var onHidden = await CommentAsync(carol, hidden, 22);
        var hiddenReply = await CommentAsync(carol, visible, 21);
        var kept = new List<Guid> { first };
        for (var minute = 20; minute > 10; minute--)
            kept.Add(await CommentAsync(carol, visible, minute));

        await ChangeAsync(alice, Block);
        await ChangeAsync(alice, $"/api/safety/hidden/Post/{hidden.Id}");
        await ChangeAsync(alice, $"/api/safety/hidden/Comment/{hiddenReply}");

        async Task CheckAsync(Member? viewer, Guid[] expected, Guid firstOnDeck)
        {
            const string path = "/api/users/carol";
            var page = await ReadAsync<UserCommentPageDto>(path + "/comments?page=1&pageSize=2", viewer);
            Assert.Equal(expected.Length, page.Total);
            Assert.Equal(expected.Take(2), page.Items.Select(c => c.CommentId));
            var next = await ReadAsync<UserCommentPageDto>(path + "/comments?page=2&pageSize=2", viewer, expectNoStore: true);
            Assert.Equal(expected.Skip(2).Take(2), next.Items.Select(c => c.CommentId));
            var profile = await ReadAsync<UserProfileDto>(path, viewer);
            Assert.Equal(expected.Length, profile.CommentCount);
            Assert.Equal(expected.Length, profile.Stats.CommentsPosted);
            Assert.Equal(expected.Take(10), profile.RecentComments.Select(c => c.CommentId));

            // The deck itself pages in the opposite direction, oldest first.
            var detail = await ReadAsync<ForumPostDetailDto>($"/api/forum/{visible.Id}?commentLimit=1", viewer);
            Assert.Equal(firstOnDeck, Assert.Single(detail.Comments).Id);
        }

        await CheckAsync(alice, [.. kept], kept[^1]);
        foreach (var viewer in new Member?[] { bob, carol, null })
            await CheckAsync(viewer, [first, onBlocked, onHidden, hiddenReply, .. kept.Skip(1)], kept[^1]);

        await ChangeAsync(alice, Block, remove: true);
        await CheckAsync(alice, [first, onBlocked, .. kept.Skip(1)], oldest);
    }

    [Fact]
    public async Task My_profile_omits_links_to_blocked_decks_but_each_owner_keeps_their_library()
    {
        var alice = await JoinAsync("alice");
        var bob = await JoinAsync("bob");
        var mine = await PublishAsync(alice, 1);
        var theirs = await PublishAsync(bob, 2);
        var reply = await CommentAsync(alice, theirs, 3);
        await ChangeAsync(alice, Block);

        var me = await ReadAsync<MyProfileDto>("/api/profile/me", alice);
        Assert.Empty(me.Profile.RecentComments);
        Assert.Equal(0, me.Profile.CommentCount);
        foreach (var (owner, post) in new[] { (alice, mine), (bob, theirs) })
        {
            var binder = new Collection(owner.User.Id.ToString(), "Binder");
            await _api.WithDbAsync(db =>
            {
                db.Collections.Add(binder);
                return db.SaveChangesAsync();
            });
            var deck = Assert.Single(await ReadAsync<DeckDto[]>("/api/decks", owner));
            Assert.Equal(post.DeckId, deck.Id);
            Assert.True(deck.IsPublished);
            Assert.Equal(binder.Id, Assert.Single(await ReadAsync<CollectionDto[]>("/api/collections", owner)).Id);
        }

        await ChangeAsync(alice, Block, remove: true);
        var restored = await ReadAsync<MyProfileDto>("/api/profile/me", alice);
        Assert.Equal(reply, Assert.Single(restored.Profile.RecentComments).CommentId);
    }
}

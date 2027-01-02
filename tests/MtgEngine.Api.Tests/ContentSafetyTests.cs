using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Security;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// MtgEngine#139 below the pipeline: what a member's hides and blocks take out of their own
/// forum reads, what a report does, and what a moderator's hide, restore and dismiss do to
/// everyone's reads and to the queue. Real services over in-memory SQLite; only the clock
/// and the card catalogue are fakes.
/// </summary>
public sealed class ContentSafetyTests : IDisposable
{
    private const int ReportCap = 3;

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly Clock _clock = new();
    private readonly ForumService _forum;
    private readonly ContentSafetyService _safety;
    private readonly ModerationService _moderation;
    private readonly ProfileService _profiles;

    private readonly User _alice;
    private readonly User _bob;
    private readonly User _carol;
    private readonly User _mod;

    public ContentSafetyTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var cards = new Lookup();
        _forum = new ForumService(_db, cards);
        _safety = new ContentSafetyService(_db, _clock, Options.Create(new ModerationOptions { MaxReportsPerDay = ReportCap }));
        _moderation = new ModerationService(_db, _clock);
        _profiles = new ProfileService(_db, cards, _forum);
        _alice = AddUser("alice");
        _bob = AddUser("bob");
        _carol = AddUser("carol");
        _mod = AddUser("moddy");
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static string Id(User user) => user.Id.ToString();

    private User AddUser(string name)
    {
        var user = new User
        {
            Username = name,
            Email = name + "@example.test",
            EmailVerifiedAt = DateTime.UtcNow,
            PasswordHash = PasswordHasher.Hash("ValidPassword!123"),
        };
        _db.Users.Add(user);
        _db.SaveChanges();
        return user;
    }

    private async Task<Guid> PublishAsync(User author, string deckName = "Deck")
    {
        var deck = new Collection(Id(author), deckName, isDeck: true);
        _db.Collections.Add(deck);
        await _db.SaveChangesAsync();
        _clock.Advance(TimeSpan.FromSeconds(1));
        var post = await _forum.PublishDeckAsync(Id(author), author.Username, new(deck.Id));
        // PublishedAt is the entity's own clock; keep posts strictly ordered for the paging tests.
        await Task.Delay(20);
        return post.Id;
    }

    private async Task<Guid> CommentAsync(Guid postId, User author, string content = "Nice deck")
    {
        var comment = await _forum.AddCommentAsync(postId, Id(author), author.Username, new(content));
        await Task.Delay(20);
        return comment.Id;
    }

    private async Task<Guid[]> ListIdsAsync(User? viewer, int offset = 0, int limit = 50) =>
        [.. (await _forum.GetAllPostsAsync(offset, limit, viewer is null ? null : Id(viewer))).Select(p => p.Id)];

    private async Task<string[]> CommentsOnAsync(Guid postId, User? viewer, int offset = 0, int limit = 50) =>
        [.. (await _forum.GetPostAsync(postId, offset, limit, viewer is null ? null : Id(viewer)))!.Comments.Select(c => c.Content)];

    private Task ReportAsync(User reporter, ContentKind kind, string target, ReportReason reason = ReportReason.Spam, string? note = null) =>
        _safety.ReportAsync(Id(reporter), new ReportContentRequest(kind, target, reason, note), default);

    private Task ActAsync(ModerationActionKind action, ContentKind kind, string target, string? note = null) =>
        _moderation.ActAsync(Id(_mod), new ModerationActionRequest(kind, target, action, note), default);

    // Authentication rejects these ids before HTTP requests reach ForumService.
    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-4000-8000-000000000032")]
    public async Task A_malformed_or_unknown_account_id_cannot_comment_as_a_verified_author(string userId)
    {
        var post = await PublishAsync(_alice);

        await Assert.ThrowsAsync<EmailNotVerifiedException>(
            () => _forum.AddCommentAsync(post, userId, _alice.Username, new("Forged")));
        Assert.False(await _db.ForumComments.IgnoreQueryFilters().AnyAsync());
    }

    // ---- Blocks ------------------------------------------------------------

    [Fact]
    public async Task Blocking_an_author_drops_their_posts_from_the_blockers_list_only()
    {
        var alicePost = await PublishAsync(_alice);
        var carolPost = await PublishAsync(_carol);

        await _safety.BlockAsync(Id(_bob), "alice", default);

        Assert.Equal([carolPost], await ListIdsAsync(_bob));
        Assert.Equal([carolPost, alicePost], await ListIdsAsync(_carol));
        Assert.Equal([carolPost, alicePost], await ListIdsAsync(null));
    }

    [Fact]
    public async Task Blocking_an_author_makes_their_post_page_not_found_for_the_blocker_only()
    {
        var post = await PublishAsync(_alice);

        await _safety.BlockAsync(Id(_bob), "ALICE", default);

        Assert.Null(await _forum.GetPostAsync(post, viewerId: Id(_bob)));
        Assert.NotNull(await _forum.GetPostAsync(post, viewerId: Id(_carol)));
        Assert.NotNull(await _forum.GetPostAsync(post));
    }

    [Fact]
    public async Task Blocking_a_commenter_drops_their_comments_from_the_blockers_post_page_only()
    {
        var post = await PublishAsync(_carol);
        await CommentAsync(post, _alice, "from alice");
        await CommentAsync(post, _carol, "from carol");

        await _safety.BlockAsync(Id(_bob), "alice", default);

        Assert.Equal(["from carol"], await CommentsOnAsync(post, _bob));
        Assert.Equal(["from alice", "from carol"], await CommentsOnAsync(post, null));
    }

    [Fact]
    public async Task A_blocked_member_cannot_comment_on_the_blockers_deck()
    {
        var post = await PublishAsync(_alice);
        await _safety.BlockAsync(Id(_alice), "bob", default);

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => CommentAsync(post, _bob));

        Assert.Equal("You can't comment on this deck.", refused.Message);
        await CommentAsync(post, _carol);
        Assert.Equal(1, await _db.ForumComments.CountAsync());
    }

    [Fact]
    public async Task A_blocked_member_cannot_edit_an_older_comment_on_the_blockers_deck()
    {
        var post = await PublishAsync(_alice);
        var older = await CommentAsync(post, _bob, "before the block");
        await _safety.BlockAsync(Id(_alice), "bob", default);

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(
            () => _forum.UpdateCommentAsync(post, older, Id(_bob), new("after the block")));

        Assert.Equal("You can't comment on this deck.", refused.Message);
        Assert.Equal("before the block", (await _db.ForumComments.SingleAsync(c => c.Id == older)).Content);
    }

    [Fact]
    public async Task An_unblocked_member_can_still_edit_their_comment()
    {
        var post = await PublishAsync(_alice);
        var own = await CommentAsync(post, _bob, "first");
        await _safety.BlockAsync(Id(_alice), "carol", default);

        var edited = await _forum.UpdateCommentAsync(post, own, Id(_bob), new("second"));

        Assert.Equal("second", edited!.Content);
    }

    [Fact]
    public async Task The_list_comment_count_leaves_out_what_the_viewer_hid_or_blocked()
    {
        var post = await PublishAsync(_alice);
        var hidden = await CommentAsync(post, _alice, "hidden");
        await CommentAsync(post, _alice, "kept");
        await CommentAsync(post, _carol, "blocked author");

        await _safety.HideAsync(Id(_bob), ContentKind.Comment, hidden, default);
        await _safety.BlockAsync(Id(_bob), "carol", default);

        var forBob = Assert.Single(await _forum.GetAllPostsAsync(viewerId: Id(_bob)));
        Assert.Equal(1, forBob.CommentCount);
        Assert.Equal((await CommentsOnAsync(post, _bob)).Length, forBob.CommentCount);
        Assert.Equal(3, Assert.Single(await _forum.GetAllPostsAsync()).CommentCount);
    }

    [Fact]
    public async Task Blocking_someone_who_blocked_you_still_lets_you_comment_on_their_deck()
    {
        var post = await PublishAsync(_alice);
        await _safety.BlockAsync(Id(_bob), "alice", default);

        await CommentAsync(post, _bob);

        Assert.Equal(1, await _db.ForumComments.CountAsync());
    }

    [Fact]
    public async Task Blocking_yourself_is_refused()
    {
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => _safety.BlockAsync(Id(_bob), "bob", default));

        Assert.Equal("You can't block yourself.", refused.Message);
        Assert.Empty(await _db.UserBlocks.ToListAsync());
    }

    [Fact]
    public async Task Blocking_an_unknown_member_is_not_found()
    {
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _safety.BlockAsync(Id(_bob), "nobody", default));

        Assert.Equal("That member was not found.", missing.Message);
    }

    [Fact]
    public async Task Blocking_twice_keeps_one_block_with_the_first_time()
    {
        await _safety.BlockAsync(Id(_bob), "alice", default);
        var first = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromHours(1));

        await _safety.BlockAsync(Id(_bob), "alice", default);

        var block = Assert.Single(await _safety.GetBlocksAsync(Id(_bob), default));
        Assert.Equal(("alice", first), (block.Username, block.BlockedAt));
    }

    [Fact]
    public async Task The_block_list_is_newest_first_and_leaves_out_deleted_accounts()
    {
        await _safety.BlockAsync(Id(_bob), "alice", default);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _safety.BlockAsync(Id(_bob), "carol", default);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _safety.BlockAsync(Id(_bob), "moddy", default);
        _mod.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        var blocks = await _safety.GetBlocksAsync(Id(_bob), default);

        Assert.Equal(["carol", "alice"], blocks.Select(b => b.Username));
    }

    [Fact]
    public async Task The_block_list_limit_counts_only_the_accounts_it_can_show()
    {
        // One more live account than the list serves, and every deleted one blocked after them.
        User[] Blocked(string prefix, int count, DateTime? deletedAt) => [.. Enumerable.Range(0, count).Select(i => new User
        {
            Username = $"{prefix}{i:D3}",
            Email = $"{prefix}{i:D3}@example.test",
            PasswordHash = _alice.PasswordHash,
            DeletedAt = deletedAt,
        })];
        var live = Blocked("live", ContentSafetyService.MaxListLength + 1, null);
        var gone = Blocked("gone", 2, DateTime.UnixEpoch);
        _db.Users.AddRange([.. live, .. gone]);
        _db.UserBlocks.AddRange(live.Concat(gone).Select((user, second) =>
            new UserBlock { BlockerId = Id(_bob), BlockedId = Id(user), CreatedAt = DateTime.UnixEpoch.AddSeconds(second) }));
        await _db.SaveChangesAsync();

        var blocks = await _safety.GetBlocksAsync(Id(_bob), default);

        Assert.Equal(Enumerable.Reverse(live).Take(ContentSafetyService.MaxListLength).Select(u => u.Username), blocks.Select(b => b.Username));
    }

    [Fact]
    public async Task Unblocking_shows_the_authors_posts_again_and_repeating_it_is_harmless()
    {
        var post = await PublishAsync(_alice);
        await _safety.BlockAsync(Id(_bob), "alice", default);

        await _safety.UnblockAsync(Id(_bob), "alice", default);
        await _safety.UnblockAsync(Id(_bob), "alice", default);
        await _safety.UnblockAsync(Id(_bob), "nobody", default);

        Assert.Equal([post], await ListIdsAsync(_bob));
    }

    // ---- Hides -------------------------------------------------------------

    [Fact]
    public async Task Hiding_a_post_drops_it_for_that_viewer_only()
    {
        var hidden = await PublishAsync(_alice);
        var kept = await PublishAsync(_alice);

        await _safety.HideAsync(Id(_bob), ContentKind.Post, hidden, default);

        Assert.Equal([kept], await ListIdsAsync(_bob));
        Assert.Null(await _forum.GetPostAsync(hidden, viewerId: Id(_bob)));
        Assert.Equal([kept, hidden], await ListIdsAsync(_carol));
    }

    [Fact]
    public async Task Hiding_a_comment_drops_it_for_that_viewer_only()
    {
        var post = await PublishAsync(_alice);
        var hidden = await CommentAsync(post, _carol, "hidden one");
        await CommentAsync(post, _carol, "kept one");

        await _safety.HideAsync(Id(_bob), ContentKind.Comment, hidden, default);

        Assert.Equal(["kept one"], await CommentsOnAsync(post, _bob));
        Assert.Equal(["hidden one", "kept one"], await CommentsOnAsync(post, _alice));
    }

    [Fact]
    public async Task Hidden_posts_are_left_out_before_the_page_is_cut()
    {
        var posts = new List<Guid>();
        for (var i = 0; i < 5; i++)
            posts.Add(await PublishAsync(_alice, $"Deck {i}"));
        await _safety.HideAsync(Id(_bob), ContentKind.Post, posts[4], default);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, posts[3], default);

        Assert.Equal([posts[2], posts[1], posts[0]], await ListIdsAsync(_bob, 0, 3));
    }

    [Fact]
    public async Task Hidden_comments_are_left_out_before_the_page_is_cut()
    {
        var post = await PublishAsync(_alice);
        var first = await CommentAsync(post, _carol, "c0");
        await CommentAsync(post, _carol, "c1");
        await CommentAsync(post, _carol, "c2");
        await _safety.HideAsync(Id(_bob), ContentKind.Comment, first, default);

        Assert.Equal(["c1", "c2"], await CommentsOnAsync(post, _bob, 0, 2));
    }

    [Fact]
    public async Task Unhiding_a_post_shows_it_again()
    {
        var post = await PublishAsync(_alice);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, post, default);

        await _safety.UnhideAsync(Id(_bob), ContentKind.Post, post, default);
        await _safety.UnhideAsync(Id(_bob), ContentKind.Post, post, default);

        Assert.Equal([post], await ListIdsAsync(_bob));
    }

    [Fact]
    public async Task Hiding_twice_keeps_one_row()
    {
        var post = await PublishAsync(_alice);

        await _safety.HideAsync(Id(_bob), ContentKind.Post, post, default);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, post, default);

        Assert.Single(await _safety.GetHiddenAsync(Id(_bob), default));
    }

    [Fact]
    public async Task Hides_belong_to_the_member_who_made_them()
    {
        var first = await PublishAsync(_alice);
        var second = await PublishAsync(_alice);
        await _safety.HideAsync(Id(_carol), ContentKind.Post, first, default);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, second, default);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, first, default);

        await _safety.UnhideAsync(Id(_bob), ContentKind.Post, first, default);

        Assert.Equal([second], await ListIdsAsync(_carol));
        Assert.Equal([first], await ListIdsAsync(_bob));
    }

    [Fact]
    public async Task Hiding_a_profile_is_refused()
    {
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(
            () => _safety.HideAsync(Id(_bob), ContentKind.Profile, _alice.Id, default));

        Assert.Equal("Only posts and comments can be hidden.", refused.Message);
    }

    [Fact]
    public async Task Hiding_content_that_does_not_exist_is_not_found()
    {
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _safety.HideAsync(Id(_bob), ContentKind.Post, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _safety.HideAsync(Id(_bob), ContentKind.Comment, Guid.NewGuid(), default));
        Assert.Equal("That content was not found.", missing.Message);
        Assert.Empty(await _db.HiddenContents.ToListAsync());
    }

    [Fact]
    public async Task The_hidden_list_describes_each_target_newest_first()
    {
        var post = await PublishAsync(_alice, "Golgari Food");
        var longText = new string('x', 150);
        var comment = await CommentAsync(post, _carol, longText);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, post, default);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _safety.HideAsync(Id(_bob), ContentKind.Comment, comment, default);

        var hidden = await _safety.GetHiddenAsync(Id(_bob), default);

        Assert.Equal(2, hidden.Length);
        Assert.Equal((ContentKind.Comment, comment, post, "carol", new string('x', 140)),
            (hidden[0].Kind, hidden[0].Id, hidden[0].PostId, hidden[0].AuthorUsername, hidden[0].Excerpt));
        Assert.Equal((ContentKind.Post, post, post, "alice", "Golgari Food"),
            (hidden[1].Kind, hidden[1].Id, hidden[1].PostId, hidden[1].AuthorUsername, hidden[1].Excerpt));
    }

    [Fact]
    public async Task An_excerpt_of_exactly_the_limit_is_kept_whole()
    {
        var post = await PublishAsync(_alice);
        var text = new string('y', ContentVisibility.ExcerptLength);
        await _safety.HideAsync(Id(_bob), ContentKind.Comment, await CommentAsync(post, _carol, text), default);

        Assert.Equal(text, Assert.Single(await _safety.GetHiddenAsync(Id(_bob), default)).Excerpt);
    }

    [Fact]
    public async Task The_hidden_list_leaves_out_content_that_is_gone()
    {
        var post = await PublishAsync(_alice);
        await _safety.HideAsync(Id(_bob), ContentKind.Post, post, default);
        await _forum.DeletePostAsync(post, Id(_alice));

        Assert.Empty(await _safety.GetHiddenAsync(Id(_bob), default));
    }

    // ---- Reports -----------------------------------------------------------

    [Fact]
    public async Task Reporting_a_post_files_a_report_and_hides_it_from_the_reporter()
    {
        var post = await PublishAsync(_alice);

        await ReportAsync(_bob, ContentKind.Post, post.ToString().ToUpperInvariant(), ReportReason.Hate, "  slurs in the description  ");

        var report = Assert.Single(await _db.ContentReports.ToListAsync());
        Assert.Equal((Id(_bob), ContentKind.Post, post.ToString(), ReportReason.Hate, "slurs in the description"),
            (report.ReporterId, report.Kind, report.TargetId, report.Reason, report.Note));
        Assert.Empty(await ListIdsAsync(_bob));
        Assert.Equal([post], await ListIdsAsync(_carol));
    }

    [Fact]
    public async Task Reporting_a_comment_hides_it_from_the_reporter()
    {
        var post = await PublishAsync(_alice);
        var comment = await CommentAsync(post, _carol, "rude");

        await ReportAsync(_bob, ContentKind.Comment, comment.ToString());

        Assert.Empty(await CommentsOnAsync(post, _bob));
    }

    [Fact]
    public async Task Reporting_a_profile_stores_the_account_id_and_hides_nothing()
    {
        await ReportAsync(_bob, ContentKind.Profile, "Alice", note: "   ");

        var report = Assert.Single(await _db.ContentReports.ToListAsync());
        Assert.Equal((Id(_alice), (string?)null), (report.TargetId, report.Note));
        Assert.Empty(await _db.HiddenContents.ToListAsync());
    }

    [Fact]
    public async Task Reporting_the_same_target_twice_keeps_the_first_report()
    {
        var post = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString(), ReportReason.Spam);

        await ReportAsync(_bob, ContentKind.Post, post.ToString(), ReportReason.Harassment);

        Assert.Equal([ReportReason.Spam], await _db.ContentReports.Select(r => r.Reason).ToListAsync());
    }

    [Fact]
    public async Task Reporting_your_own_post_is_refused()
    {
        var post = await PublishAsync(_alice);

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => ReportAsync(_alice, ContentKind.Post, post.ToString()));

        Assert.Equal("You can't report your own content.", refused.Message);
        Assert.Empty(await _db.ContentReports.ToListAsync());
    }

    [Fact]
    public async Task Reporting_your_own_profile_is_refused()
    {
        await Assert.ThrowsAsync<InvalidRequestException>(() => ReportAsync(_alice, ContentKind.Profile, "alice"));
    }

    [Theory]
    [InlineData(ContentKind.Post, "not-a-guid")]
    [InlineData(ContentKind.Post, "6f1f7c1e-0000-4000-8000-000000000001")]
    [InlineData(ContentKind.Comment, "6f1f7c1e-0000-4000-8000-000000000001")]
    [InlineData(ContentKind.Profile, "nobody")]
    public async Task Reporting_something_that_does_not_exist_is_not_found(ContentKind kind, string target)
    {
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => ReportAsync(_bob, kind, target));

        Assert.Equal("That content was not found.", missing.Message);
    }

    [Fact]
    public async Task Reporting_a_post_a_moderator_hid_is_not_found()
    {
        var post = await PublishAsync(_alice);
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString());

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => ReportAsync(_bob, ContentKind.Post, post.ToString()));
    }

    [Fact]
    public async Task The_daily_report_limit_allows_the_cap_and_refuses_one_more()
    {
        var posts = new List<Guid>();
        for (var i = 0; i <= ReportCap; i++)
            posts.Add(await PublishAsync(_alice));
        for (var i = 0; i < ReportCap; i++)
            await ReportAsync(_bob, ContentKind.Post, posts[i].ToString());

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => ReportAsync(_bob, ContentKind.Post, posts[ReportCap].ToString()));

        Assert.Equal("You've reached today's report limit.", refused.Message);
        Assert.Equal(ReportCap, await _db.ContentReports.CountAsync());
    }

    [Fact]
    public async Task Reports_older_than_a_day_no_longer_count_towards_the_limit()
    {
        var posts = new List<Guid>();
        for (var i = 0; i <= ReportCap; i++)
            posts.Add(await PublishAsync(_alice));
        for (var i = 0; i < ReportCap; i++)
            await ReportAsync(_bob, ContentKind.Post, posts[i].ToString());

        _clock.Advance(TimeSpan.FromDays(1));
        await ReportAsync(_bob, ContentKind.Post, posts[ReportCap].ToString());

        Assert.Equal(ReportCap + 1, await _db.ContentReports.CountAsync());
    }

    [Fact]
    public async Task Repeating_a_report_at_the_limit_is_still_a_quiet_success()
    {
        var posts = new List<Guid>();
        for (var i = 0; i < ReportCap; i++)
        {
            posts.Add(await PublishAsync(_alice));
            await ReportAsync(_bob, ContentKind.Post, posts[i].ToString());
        }

        await ReportAsync(_bob, ContentKind.Post, posts[0].ToString());

        Assert.Equal(ReportCap, await _db.ContentReports.CountAsync());
    }

    // ---- Moderation --------------------------------------------------------

    [Fact]
    public async Task A_moderator_hidden_post_leaves_every_public_read()
    {
        var post = await PublishAsync(_alice);
        var kept = await PublishAsync(_alice);
        await CommentAsync(post, _carol);

        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString());

        Assert.Equal([kept], await ListIdsAsync(null));
        Assert.Null(await _forum.GetPostAsync(post));
        Assert.Equal([kept], (await _forum.GetPostsByAuthorAsync(Id(_alice))).Select(p => p.Id));
        // The post takes its comments with it, from the commenter's history and counts too.
        Assert.Equal(0, (await _profiles.GetCommentHistoryAsync("carol", 1, 20)).Total);
    }

    [Fact]
    public async Task A_moderator_hidden_comment_leaves_the_post_page_history_and_counts()
    {
        var post = await PublishAsync(_alice);
        var comment = await CommentAsync(post, _carol, "hidden");
        await CommentAsync(post, _carol, "kept");

        await ActAsync(ModerationActionKind.Hide, ContentKind.Comment, comment.ToString());

        Assert.Equal(["kept"], await CommentsOnAsync(post, null));
        var history = await _profiles.GetCommentHistoryAsync("carol", 1, 20);
        Assert.Equal((1, "kept"), (history.Total, Assert.Single(history.Items).Content));
        Assert.Equal(1, Assert.Single(await _forum.GetAllPostsAsync()).CommentCount);
        Assert.Equal(1, (await _profiles.GetPlayersAsync(10)).Single(p => p.Username == "carol").CommentCount);
    }

    [Fact]
    public async Task Restoring_a_hidden_post_brings_it_back()
    {
        var post = await PublishAsync(_alice);
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));

        await ActAsync(ModerationActionKind.Restore, ContentKind.Post, post.ToString());

        Assert.Equal([post], await ListIdsAsync(null));
        Assert.Equal([ModerationActionKind.Hide, ModerationActionKind.Restore],
            await _db.ModerationActions.OrderBy(a => a.CreatedAt).Select(a => a.Action).ToListAsync());
    }

    [Fact]
    public async Task Restoring_a_hidden_comment_brings_it_back()
    {
        var post = await PublishAsync(_alice);
        var comment = await CommentAsync(post, _carol, "back");
        await ActAsync(ModerationActionKind.Hide, ContentKind.Comment, comment.ToString());

        await ActAsync(ModerationActionKind.Restore, ContentKind.Comment, comment.ToString());

        Assert.Equal(["back"], await CommentsOnAsync(post, null));
    }

    [Fact]
    public async Task Hiding_twice_logs_one_action()
    {
        var post = await PublishAsync(_alice);

        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString(), " first ");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString(), "second");

        var action = Assert.Single(await _moderation.GetActionsAsync(0, 50, default));
        Assert.Equal(("moddy", ModerationActionKind.Hide, ContentKind.Post, post.ToString(), "first"),
            (action.ModeratorUsername, action.Action, action.Kind, action.TargetId, action.Note));
    }

    [Fact]
    public async Task Restoring_visible_content_logs_nothing()
    {
        var post = await PublishAsync(_alice);

        await ActAsync(ModerationActionKind.Restore, ContentKind.Post, post.ToString());

        Assert.Empty(await _db.ModerationActions.ToListAsync());
    }

    [Fact]
    public async Task Hiding_resolves_the_targets_open_reports()
    {
        var post = await PublishAsync(_alice);
        var other = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString());
        await ReportAsync(_bob, ContentKind.Post, other.ToString());

        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.ToString());

        // Only the hidden target's reports are settled; the other post stays in the queue.
        Assert.Equal([other.ToString()], (await _moderation.GetQueueAsync(0, 50, default)).Select(q => q.TargetId));
        var resolved = await _db.ContentReports.AsNoTracking().SingleAsync(r => r.TargetId == post.ToString());
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, resolved.ResolvedAt);
    }

    [Fact]
    public async Task Restoring_leaves_reports_open()
    {
        var post = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString());
        await _db.ForumPosts.Where(p => p.Id == post).ExecuteUpdateAsync(s => s.SetProperty(p => p.HiddenAt, DateTime.UtcNow));

        await ActAsync(ModerationActionKind.Restore, ContentKind.Post, post.ToString());

        Assert.Null((await _db.ContentReports.AsNoTracking().SingleAsync()).ResolvedAt);
    }

    [Fact]
    public async Task Dismissing_resolves_reports_and_leaves_the_content_up()
    {
        var post = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString());
        await ReportAsync(_carol, ContentKind.Post, post.ToString());

        await ActAsync(ModerationActionKind.Dismiss, ContentKind.Post, post.ToString());

        Assert.Empty(await _moderation.GetQueueAsync(0, 50, default));
        Assert.Equal([post], await ListIdsAsync(null));
        Assert.Equal(ModerationActionKind.Dismiss, Assert.Single(await _db.ModerationActions.ToListAsync()).Action);
    }

    [Fact]
    public async Task Dismissing_a_profile_report_resolves_it()
    {
        await ReportAsync(_bob, ContentKind.Profile, "alice");

        await ActAsync(ModerationActionKind.Dismiss, ContentKind.Profile, Id(_alice));

        Assert.Empty(await _moderation.GetQueueAsync(0, 50, default));
    }

    [Fact]
    public async Task Dismissing_with_no_open_reports_logs_nothing()
    {
        var post = await PublishAsync(_alice);

        await ActAsync(ModerationActionKind.Dismiss, ContentKind.Post, post.ToString());

        Assert.Empty(await _db.ModerationActions.ToListAsync());
    }

    [Theory]
    [InlineData(ModerationActionKind.Hide)]
    [InlineData(ModerationActionKind.Restore)]
    public async Task A_profile_cannot_be_hidden_or_restored(ModerationActionKind action)
    {
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => ActAsync(action, ContentKind.Profile, Id(_alice)));

        Assert.Equal("Profiles can't be hidden.", refused.Message);
    }

    [Theory]
    [InlineData(ContentKind.Post, "6f1f7c1e-0000-4000-8000-000000000001")]
    [InlineData(ContentKind.Comment, "6f1f7c1e-0000-4000-8000-000000000001")]
    [InlineData(ContentKind.Profile, "6f1f7c1e-0000-4000-8000-000000000001")]
    [InlineData(ContentKind.Post, "nope")]
    public async Task Acting_on_a_missing_target_is_not_found(ContentKind kind, string target)
    {
        var missing = await Assert.ThrowsAsync<ResourceNotFoundException>(() => ActAsync(ModerationActionKind.Dismiss, kind, target));

        Assert.Equal("That content was not found.", missing.Message);
    }

    [Fact]
    public async Task The_queue_groups_reports_by_target_most_reported_first()
    {
        var once = await PublishAsync(_alice, "Once");
        var thrice = await PublishAsync(_alice, "Thrice");
        await ReportAsync(_bob, ContentKind.Post, thrice.ToString(), ReportReason.Spam, "old note");
        var first = _clock.GetUtcNow().UtcDateTime;
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_carol, ContentKind.Post, thrice.ToString(), ReportReason.Hate);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_mod, ContentKind.Post, thrice.ToString(), ReportReason.Hate, "new note");
        var last = _clock.GetUtcNow().UtcDateTime;
        // Reported most recently, but once: it still queues behind the target reported three times.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_bob, ContentKind.Post, once.ToString(), ReportReason.Spam);

        var queue = await _moderation.GetQueueAsync(0, 50, default);

        Assert.Equal([thrice.ToString(), once.ToString()], queue.Select(q => q.TargetId));
        var top = queue[0];
        Assert.Equal((ContentKind.Post, (Guid?)thrice, "alice", "Thrice", false, 3, first, last),
            (top.Kind, top.PostId, top.AuthorUsername, top.Excerpt, top.IsHidden, top.ReportCount, top.FirstReportedAt, top.LastReportedAt));
        Assert.Equal([(ReportReason.Hate, 2), (ReportReason.Spam, 1)], top.Reasons.Select(r => (r.Reason, r.Count)));
        Assert.Equal(["new note", "old note"], top.Notes);
    }

    [Fact]
    public async Task The_queue_shows_the_newest_ten_notes()
    {
        var post = await PublishAsync(_alice);
        for (var i = 0; i <= ModerationService.MaxNotes; i++)
        {
            await ReportAsync(AddUser($"reporter{i}"), ContentKind.Post, post.ToString(), note: $"note {i}");
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var entry = Assert.Single(await _moderation.GetQueueAsync(0, 50, default));

        Assert.Equal(ModerationService.MaxNotes + 1, entry.ReportCount);
        Assert.Equal(Enumerable.Range(1, ModerationService.MaxNotes).Reverse().Select(i => $"note {i}"), entry.Notes);
    }

    [Fact]
    public async Task Equally_reported_targets_queue_most_recently_reported_first()
    {
        var older = await PublishAsync(_alice);
        var newer = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, older.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_bob, ContentKind.Post, newer.ToString());

        var queue = await _moderation.GetQueueAsync(0, 50, default);

        Assert.Equal([newer.ToString(), older.ToString()], queue.Select(q => q.TargetId));
    }

    [Fact]
    public async Task The_queue_pages()
    {
        var posts = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            posts.Add(await PublishAsync(_alice));
            await ReportAsync(_bob, ContentKind.Post, posts[i].ToString());
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        var page = await _moderation.GetQueueAsync(1, 1, default);

        Assert.Equal([posts[1].ToString()], page.Select(q => q.TargetId));
    }

    [Fact]
    public async Task The_queue_describes_comments_and_profiles()
    {
        var post = await PublishAsync(_alice);
        var comment = await CommentAsync(post, _carol, "mean words");
        await CommentAsync(post, _alice, "not reported");
        await ReportAsync(_bob, ContentKind.Comment, comment.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_bob, ContentKind.Profile, "alice");

        var queue = await _moderation.GetQueueAsync(0, 50, default);

        Assert.Equal(
            [(ContentKind.Profile, Id(_alice), (Guid?)null, "alice", "alice", false), (ContentKind.Comment, comment.ToString(), post, "carol", "mean words", false)],
            queue.Select(q => (q.Kind, q.TargetId, q.PostId, q.AuthorUsername, q.Excerpt, q.IsHidden)));
    }

    [Fact]
    public async Task Equally_reported_targets_queue_by_their_latest_report_not_their_first()
    {
        var early = await PublishAsync(_alice);
        var late = await PublishAsync(_alice);
        // "early" is reported first and last; "late" both times in between.
        await ReportAsync(_bob, ContentKind.Post, early.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_bob, ContentKind.Post, late.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_carol, ContentKind.Post, late.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ReportAsync(_carol, ContentKind.Post, early.ToString());

        var queue = await _moderation.GetQueueAsync(0, 50, default);

        Assert.Equal([early.ToString(), late.ToString()], queue.Select(q => q.TargetId));
    }

    [Fact]
    public async Task The_queue_skips_posts_and_comments_on_a_deleted_deck()
    {
        var gonePost = await PublishAsync(_alice, "Gone");
        var goneComment = await CommentAsync(gonePost, _carol, "on a gone deck");
        var livePost = await PublishAsync(_alice, "Live");
        var liveComment = await CommentAsync(livePost, _carol, "on a live deck");
        await ReportAsync(_bob, ContentKind.Post, gonePost.ToString());
        await ReportAsync(_bob, ContentKind.Comment, goneComment.ToString());
        await ReportAsync(_bob, ContentKind.Comment, liveComment.ToString());
        await _db.Collections.Where(c => c.Name == "Gone").ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, DateTime.UtcNow));

        var queue = await _moderation.GetQueueAsync(0, 50, default);

        Assert.Equal([liveComment.ToString()], queue.Select(q => q.TargetId));
    }

    [Fact]
    public async Task The_queue_keeps_a_hidden_target_marked_hidden()
    {
        var post = await PublishAsync(_alice);
        var comment = await CommentAsync(post, _carol, "x");
        await ReportAsync(_bob, ContentKind.Comment, comment.ToString());
        await _db.ForumComments.Where(c => c.Id == comment).ExecuteUpdateAsync(s => s.SetProperty(c => c.HiddenAt, DateTime.UtcNow));

        Assert.True(Assert.Single(await _moderation.GetQueueAsync(0, 50, default)).IsHidden);
    }

    [Fact]
    public async Task The_queue_skips_targets_that_are_gone()
    {
        var post = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString());
        await ReportAsync(_bob, ContentKind.Profile, "carol");
        await _forum.DeletePostAsync(post, Id(_alice));
        _carol.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        Assert.Empty(await _moderation.GetQueueAsync(0, 50, default));
    }

    [Fact]
    public async Task The_queue_never_names_a_reporter()
    {
        var post = await PublishAsync(_alice);
        await ReportAsync(_bob, ContentKind.Post, post.ToString(), ReportReason.Other, "please look");
        await ReportAsync(_carol, ContentKind.Profile, "alice");

        var json = JsonSerializer.Serialize(await _moderation.GetQueueAsync(0, 50, default));

        Assert.Contains("please look", json, StringComparison.Ordinal);
        foreach (var reporter in new[] { _bob, _carol })
        {
            Assert.DoesNotContain(Id(reporter), json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(reporter.Username, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_action_log_is_newest_first_and_pages()
    {
        var a = await PublishAsync(_alice);
        var b = await PublishAsync(_alice);
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, a.ToString());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, b.ToString());

        Assert.Equal([b.ToString(), a.ToString()], (await _moderation.GetActionsAsync(0, 50, default)).Select(x => x.TargetId));
        Assert.Equal([a.ToString()], (await _moderation.GetActionsAsync(1, 1, default)).Select(x => x.TargetId));
    }

    [Fact]
    public async Task Republishing_a_hidden_post_updates_it_and_keeps_it_hidden()
    {
        var deck = new Collection(Id(_alice), "Deck", isDeck: true);
        _db.Collections.Add(deck);
        await _db.SaveChangesAsync();
        var post = await _forum.PublishDeckAsync(Id(_alice), "alice", new(deck.Id, "first"));
        await ActAsync(ModerationActionKind.Hide, ContentKind.Post, post.Id.ToString());

        var again = await _forum.PublishDeckAsync(Id(_alice), "alice", new(deck.Id, "second"));

        var stored = Assert.Single(await _db.ForumPosts.IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal((post.Id, post.Id, "second"), (again.Id, stored.Id, stored.Description));
        Assert.NotNull(stored.HiddenAt);
        Assert.Empty(await ListIdsAsync(null));
    }

    // ---- Account deletion --------------------------------------------------

    [Fact]
    public async Task Deleted_accounts_are_excluded_before_the_player_directory_is_limited()
    {
        Assert.Equal("alice", Assert.Single(await _profiles.GetPlayersAsync(1)).Username);
        _alice.DeletedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync();

        Assert.Equal("bob", Assert.Single(await _profiles.GetPlayersAsync(1)).Username);
    }

    [Fact]
    public async Task A_deleted_account_cannot_be_looked_up_even_by_its_stored_username()
    {
        Assert.Equal("alice", (await _profiles.GetPublicProfileAsync("alice")).Username);
        // Keep the name intact so the rename during deletion cannot mask a missing filter.
        _alice.DeletedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() => _profiles.GetPublicProfileAsync("alice"));
        Assert.Equal("User 'alice' was not found.", error.Message);
    }

    [Fact]
    public async Task Account_deletion_removes_the_authors_posts_and_replies_on_other_decks()
    {
        var alicePost = await PublishAsync(_alice);
        var bobPost = await PublishAsync(_bob);
        await CommentAsync(bobPost, _alice);
        await CommentAsync(bobPost, _carol);
        Assert.Equal("alice", (await _forum.GetPostAsync(alicePost))!.AuthorUsername);
        Assert.Contains((await _forum.GetPostAsync(bobPost))!.Comments, c => c.AuthorUsername == "alice");

        // The forum displays stored author names, so exercise the actual deletion transaction.
        await DeleteAliceAsync();

        Assert.Null(await _forum.GetPostAsync(alicePost));
        var post = Assert.Single(await _forum.GetAllPostsAsync());
        Assert.Equal((bobPost, "bob"), (post.Id, post.AuthorUsername));
        var remaining = await _forum.GetPostAsync(bobPost);
        Assert.Equal("carol", Assert.Single(remaining!.Comments).AuthorUsername);
    }

    private Task DeleteAliceAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Secret"] = new('k', 64) }).Build();
        var accounts = new AccountManagementService(_db, new TokenService(config, new TestHostEnvironment()), new NoMail(), _clock, NullLogger<AccountManagementService>.Instance);
        return accounts.DeleteAsync(_alice.Id, "ValidPassword!123", default);
    }

    [Fact]
    public async Task Deleting_an_account_removes_its_reports_hides_and_blocks_in_every_direction()
    {
        var alicePost = await PublishAsync(_alice);
        var carolPost = await PublishAsync(_carol);
        var aliceComment = await CommentAsync(carolPost, _alice, "alice on carol");
        var bobOnAlice = await CommentAsync(alicePost, _bob, "bob on alice");
        // Filed by alice, about alice's profile, post, comment and a comment on her deck.
        await ReportAsync(_alice, ContentKind.Post, carolPost.ToString());
        await ReportAsync(_bob, ContentKind.Profile, "alice");
        await ReportAsync(_bob, ContentKind.Post, alicePost.ToString());
        await ReportAsync(_carol, ContentKind.Comment, aliceComment.ToString());
        await ReportAsync(_carol, ContentKind.Comment, bobOnAlice.ToString());
        // Hidden by alice, and others' hides of alice's content.
        await _safety.HideAsync(Id(_carol), ContentKind.Comment, aliceComment, default);
        await _safety.BlockAsync(Id(_alice), "bob", default);
        await _safety.BlockAsync(Id(_carol), "alice", default);
        // What must survive: someone else's report, hide and block, and the moderation log.
        var carolComment = await CommentAsync(carolPost, _carol, "carol on carol");
        await ReportAsync(_bob, ContentKind.Comment, carolComment.ToString());
        await ReportAsync(_carol, ContentKind.Profile, "bob");
        await ReportAsync(_mod, ContentKind.Post, carolPost.ToString());
        await _safety.BlockAsync(Id(_bob), "carol", default);
        await ActAsync(ModerationActionKind.Dismiss, ContentKind.Profile, Id(_alice));

        await DeleteAliceAsync();

        Assert.Equal(
            new[] { (Id(_bob), carolComment.ToString()), (Id(_carol), Id(_bob)), (Id(_mod), carolPost.ToString()) }.Order(),
            (await _db.ContentReports.ToListAsync()).Select(r => (r.ReporterId, r.TargetId)).Order());
        Assert.Equal(
            new[] { (Id(_bob), carolComment), (Id(_mod), carolPost) }.Order(),
            (await _db.HiddenContents.ToListAsync()).Select(h => (h.UserId, h.TargetId)).Order());
        Assert.Equal([(Id(_bob), Id(_carol))], (await _db.UserBlocks.ToListAsync()).Select(b => (b.BlockerId, b.BlockedId)));
        Assert.Single(await _db.ModerationActions.ToListAsync());
    }

    private sealed class NoMail : IAccountEmailSender
    {
        public Task SendAsync(string address, string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = oracleId });
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}

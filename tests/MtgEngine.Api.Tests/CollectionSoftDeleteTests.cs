using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Issue #27 below the pipeline: the purge window, the undo window, the reads rename and
/// merge no longer repeat, and the paths that must still reach hidden rows.
/// </summary>
public sealed class CollectionSoftDeleteTests : IDisposable
{
    private const string Owner = "6f1f7c1e-0000-4000-8000-000000000001";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly Clock _clock = new();
    private readonly CountingLookup _lookup = new();
    private readonly CollectionService _collections;
    private readonly CollectionMutationUndoService _undo;

    public CollectionSoftDeleteTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var history = new CardHistoryService(_db);
        _collections = new CollectionService(_db, _lookup, history);
        _undo = new CollectionMutationUndoService(_db, _clock, history);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private Collection Add(string name, DateTime? deletedAt = null, bool published = false)
    {
        var collection = new Collection(Owner, name, isDeck: published) { DeletedAt = deletedAt };
        _db.Collections.Add(collection);
        _db.CollectionCards.Add(new CollectionCard(collection.Id, "oracle-" + name, "printing-" + name, 2));
        if (published)
        {
            var post = new ForumPost { DeckId = collection.Id, AuthorId = Owner, AuthorUsername = "owner" };
            _db.ForumPosts.Add(post);
            _db.ForumComments.Add(new ForumComment { ForumPostId = post.Id, AuthorId = "reader", AuthorUsername = "reader", Content = "Nice" });
        }
        _db.SaveChanges();
        return collection;
    }

    private DeletedCollectionPurge Purge(int days = 30) =>
        new(_db, _clock, Options.Create(new DeletedCollectionOptions { RetentionDays = days }));

    [Fact]
    public async Task PurgeRemovesOnlyWhatWasDeletedAtLeastTheRetentionWindowAgoWithItsCardsAndDiscussion()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var expired = Add("expired", now.AddDays(-31), published: true);
        var boundary = Add("boundary", now.AddDays(-30), published: true);
        var recent = Add("recent", now.AddDays(-29), published: true);
        var live = Add("live", published: true);

        Assert.Equal(2, await Purge().PurgeAsync(default));

        _db.ChangeTracker.Clear();
        var collections = await _db.Collections.IgnoreQueryFilters().Select(c => c.Id).ToArrayAsync();
        Assert.Equal(new[] { recent.Id, live.Id }.Order(), collections.Order());
        Assert.DoesNotContain(expired.Id, collections);
        Assert.DoesNotContain(boundary.Id, collections);
        Assert.Equal(["oracle-live", "oracle-recent"], (await _db.CollectionCards.IgnoreQueryFilters().Select(c => c.OracleId).ToArrayAsync()).Order());
        Assert.Equal(new[] { live.Id, recent.Id }.Order(), (await _db.ForumPosts.IgnoreQueryFilters().Select(p => p.DeckId).ToArrayAsync()).Order());
        Assert.Equal(2, await _db.ForumComments.IgnoreQueryFilters().CountAsync());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(30, true)]
    public void RetentionMustBeAtLeastOneDay(int days, bool valid) =>
        Assert.Equal(valid, new DeletedCollectionOptions { RetentionDays = days }.IsValid());

    [Fact]
    public async Task UndoIsRefusedWhenTheCollectionWasAlreadyBroughtBackAndTouchesNoOtherHiddenCollection()
    {
        var binder = Add("binder");
        var other = Add("other", _clock.GetUtcNow().UtcDateTime.AddDays(-1));
        var change = await _undo.RunWholeCollectionAsync(Owner, binder.Id, null, () => _collections.DeleteCollectionAsync(binder.Id, Owner), default);
        await _db.Collections.IgnoreQueryFilters().Where(c => c.Id == binder.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DeletedAt, (DateTime?)null));

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => _undo.TryUndoAsync(change.Token, Owner, default));

        Assert.Equal("This collection can no longer be restored.", refused.Message);
        _db.ChangeTracker.Clear();
        Assert.NotNull((await _db.Collections.IgnoreQueryFilters().SingleAsync(c => c.Id == other.Id)).DeletedAt);
    }

    [Fact]
    public async Task PurgeFollowsTheConfiguredRetentionWindow()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        Add("week-old", now.AddDays(-7));

        Assert.Equal(0, await Purge(days: 8).PurgeAsync(default));
        Assert.Equal(1, await Purge(days: 7).PurgeAsync(default));
    }

    [Fact]
    public async Task UndoAfterTheWindowIsRefusedAndTheCollectionStaysHidden()
    {
        var binder = Add("binder");
        var change = await _undo.RunWholeCollectionAsync(Owner, binder.Id, null, () => _collections.DeleteCollectionAsync(binder.Id, Owner), default);

        _clock.Advance(TimeSpan.FromSeconds(6));

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => _undo.TryUndoAsync(change.Token, Owner, default));
        Assert.Equal("The undo window has ended.", refused.Message);
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Collections.AnyAsync(c => c.Id == binder.Id));
    }

    [Fact]
    public async Task UndoOfAMergeIsRefusedWhenTheTargetChangedSinceAndNothingIsRestored()
    {
        var source = Add("source");
        var target = Add("target");
        var change = await _undo.RunWholeCollectionAsync(Owner, source.Id, target.Id,
            () => _collections.MergeCollectionsAsync(target.Id, Owner, new(source.Id, DeleteSource: true)), default);
        var moved = await _db.CollectionCards.SingleAsync(c => c.CollectionId == target.Id && c.OracleId == "oracle-source");
        moved.Quantity = 5;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _undo.TryUndoAsync(change.Token, Owner, default));

        _db.ChangeTracker.Clear();
        Assert.False(await _db.Collections.AnyAsync(c => c.Id == source.Id));
        Assert.Equal(5, (await _db.CollectionCards.SingleAsync(c => c.CollectionId == target.Id && c.OracleId == "oracle-source")).Quantity);
    }

    [Fact]
    public async Task MergeWithoutDeleteIsUndoneWithoutTouchingTheSourceRow()
    {
        var source = Add("source");
        var target = Add("target");
        var change = await _undo.RunWholeCollectionAsync(Owner, source.Id, target.Id,
            () => _collections.MergeCollectionsAsync(target.Id, Owner, new(source.Id, DeleteSource: false)), default);

        Assert.True(await _undo.TryUndoAsync(change.Token, Owner, default));

        _db.ChangeTracker.Clear();
        Assert.Equal("oracle-source", (await _db.CollectionCards.SingleAsync(c => c.CollectionId == source.Id)).OracleId);
        Assert.Equal("oracle-target", (await _db.CollectionCards.SingleAsync(c => c.CollectionId == target.Id)).OracleId);
    }

    [Fact]
    public async Task RenameAndMergeAnswerWithoutResolvingAnyCard()
    {
        var source = Add("source");
        var target = Add("target");

        var renamed = await _collections.UpdateCollectionAsync(target.Id, Owner, new UpdateCollectionRequest("Renamed"));
        var merged = await _collections.MergeCollectionsAsync(target.Id, Owner, new(source.Id, DeleteSource: true));

        Assert.Equal(0, _lookup.Calls);
        Assert.Equal((target.Id, "Renamed"), (renamed.Id, renamed.Name));
        Assert.Equal((target.Id, "Renamed"), (merged.Target.Id, merged.Target.Name));
        Assert.Empty(merged.Target.Cards);
    }

    [Fact]
    public async Task DeletingTheAccountAlsoRemovesCollectionsItHadDeleted()
    {
        var user = new User { Username = "leaving", Email = "leaving@example.test", PasswordHash = PasswordHasher.Hash("ValidPassword!123") };
        _db.Users.Add(user);
        var hidden = new Collection(user.Id.ToString(), "Hidden deck", isDeck: true) { DeletedAt = DateTime.UtcNow };
        _db.Collections.Add(hidden);
        _db.CollectionCards.Add(new CollectionCard(hidden.Id, "oracle", "printing", 1));
        var post = new ForumPost { DeckId = hidden.Id, AuthorId = "someone-else", AuthorUsername = "else" };
        _db.ForumPosts.Add(post);
        _db.ForumComments.Add(new ForumComment { ForumPostId = post.Id, AuthorId = "reader", AuthorUsername = "reader", Content = "Hi" });
        await _db.SaveChangesAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Secret"] = new('k', 64) }).Build();

        await new AccountManagementService(_db, new TokenService(config, new TestHostEnvironment()), new NoMail(), _clock, NullLogger<AccountManagementService>.Instance).DeleteAsync(user.Id, "ValidPassword!123", default);

        Assert.Empty(await _db.Collections.IgnoreQueryFilters().ToArrayAsync());
        Assert.Empty(await _db.CollectionCards.IgnoreQueryFilters().ToArrayAsync());
        Assert.Empty(await _db.ForumPosts.IgnoreQueryFilters().ToArrayAsync());
        Assert.Empty(await _db.ForumComments.IgnoreQueryFilters().ToArrayAsync());
    }

    private sealed class NoMail : IAccountEmailSender
    {
        public Task SendAsync(string address, string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CountingLookup : StubScryfallService
    {
        public int Calls { get; private set; }
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            Calls++;
            return Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = "oracle", Name = "Card" });
        }
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Calls++;
            return Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = "Card" });
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}

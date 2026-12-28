using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed partial class CollectionMoveMergeTests
{
    [Fact]
    public async Task PinningUnspecifiedPrintingKeepsAddedEtchedCopiesAndHistory()
    {
        var collection = NewCollection("Inventory");
        _db.CollectionCards.Add(new CollectionCard(collection.Id, "oracle-1", quantity: 2));
        await _db.SaveChangesAsync();
        var result = await _sut.AddCardToCollectionAsync(collection.Id, UserId,
            new("oracle-1", "printing", Quantity: 0, QuantityFoil: 0, QuantityEtched: 3));
        Assert.False(result.Created);
        var row = await _db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal(2, row.Quantity);
        Assert.Equal(3, row.QuantityEtched);
        var history = await new CardHistoryService(_db).GetForCardAsync(UserId, "oracle-1", 10, default);
        Assert.Contains(history, h => h.QuantityEtchedDelta == 3 && h.QuantityEtchedAfter == 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryCollectionDeletionPathHidesPublishedDiscussionWithoutRemovingIt(bool merge)
    {
        var source = NewCollection("Published");
        source.IsDeck = true;
        var target = NewCollection("Target");
        var post = new ForumPost { DeckId = source.Id, AuthorId = UserId };
        _db.ForumPosts.Add(post);
        _db.ForumComments.Add(new ForumComment { ForumPostId = post.Id, AuthorId = UserId, Content = "Comment" });
        await _db.SaveChangesAsync();
        if (merge)
            await _sut.MergeCollectionsAsync(target.Id, UserId, new(source.Id, DeleteSource: true));
        else
            await _sut.DeleteCollectionAsync(source.Id, UserId);
        Assert.Empty(await _db.ForumPosts.ToArrayAsync());
        Assert.Empty(await _db.ForumComments.ToArrayAsync());
        Assert.False(await _db.Collections.AnyAsync(c => c.Id == source.Id));
        // Hidden until Undo or the purge (#27), not gone.
        Assert.Single(await _db.ForumPosts.IgnoreQueryFilters().ToArrayAsync());
        Assert.Single(await _db.ForumComments.IgnoreQueryFilters().ToArrayAsync());
        Assert.NotNull((await _db.Collections.IgnoreQueryFilters().SingleAsync(c => c.Id == source.Id)).DeletedAt);
    }

    [Fact]
    public async Task DeckListSaysWhichDecksDeletingWouldTakeDiscussionWith()
    {
        // The client's delete confirmation reads IsPublished from the list row to warn that
        // the deck's forum post and comments go with it (issue #157).
        // Two published decks, so each row is decided by its own post and not by "every post".
        var published = NewCollection("Published");
        published.IsDeck = true;
        var alsoPublished = NewCollection("Also published");
        alsoPublished.IsDeck = true;
        var draft = NewCollection("Draft");
        draft.IsDeck = true;
        _db.ForumPosts.Add(new ForumPost { DeckId = published.Id, AuthorId = UserId });
        _db.ForumPosts.Add(new ForumPost { DeckId = alsoPublished.Id, AuthorId = UserId });
        await _db.SaveChangesAsync();

        var decks = await _sut.GetUserDecksAsync(UserId);

        Assert.True(Assert.Single(decks, d => d.Id == published.Id).IsPublished);
        Assert.True(Assert.Single(decks, d => d.Id == alsoPublished.Id).IsPublished);
        Assert.False(Assert.Single(decks, d => d.Id == draft.Id).IsPublished);
    }

    [Fact]
    public async Task SwapReplacesOneCopyWithoutRemovingOtherPrintingsOrFinishes()
    {
        var deck = NewCollection("Deck");
        deck.IsDeck = true;
        AddCard(deck, "first", qty: 3, foil: 2, oracleId: "out");
        AddCard(deck, "second", qty: 2, oracleId: "out");
        await _db.SaveChangesAsync();
        Assert.True(await _sut.ReplaceCardCopiesAsync(deck.Id, UserId, "out", new("incoming", Quantity: 1)));
        var rows = await _db.CollectionCards.AsNoTracking().ToArrayAsync();
        Assert.Equal(7, rows.Sum(c => c.Quantity + c.QuantityFoil + c.QuantityEtched));
        Assert.Equal(6, rows.Where(c => c.OracleId == "out").Sum(c => c.Quantity + c.QuantityFoil));
        Assert.Equal(1, Assert.Single(rows, c => c.OracleId == "incoming").Quantity);
    }

    [Fact]
    public async Task SwapFailureRollsBackInsertedCopyAndClearsRolledBackTracking()
    {
        var deck = NewCollection("Deck");
        deck.IsDeck = true;
        AddCard(deck, "out-print", qty: 3, oracleId: "out");
        await _db.SaveChangesAsync();
        // Fails the write that takes copies from the outgoing row, and only once the incoming row is in.
        await _db.Database.ExecuteSqlRawAsync("""
            CREATE TEMP TRIGGER fail_after_insert BEFORE UPDATE ON CollectionCards
            WHEN OLD.OracleId = 'out' AND EXISTS (SELECT 1 FROM CollectionCards WHERE OracleId = 'incoming')
            BEGIN SELECT RAISE(ABORT, 'after insertion'); END;
            """);
        var service = new CollectionService(_db, new Lookup(), new CardHistoryService(_db));
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.ReplaceCardCopiesAsync(deck.Id, UserId, "out", new("incoming", Quantity: 1)));
        Assert.Contains("after insertion", failure.GetBaseException().Message, StringComparison.Ordinal);
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_after_insert");
        await _db.SaveChangesAsync();
        var row = await _db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal("out", row.OracleId);
        Assert.Equal(3, row.Quantity);
    }
}

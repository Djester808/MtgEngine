using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class ForumPostMigrationTests
{
    [Fact]
    public async Task Dropping_stored_colours_preserves_post_comments_and_deck_categories()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261228043131_AddDeckHistory");

        var deck = new Collection("owner", "Published", isDeck: true);
        var category = new DeckCategory { DeckId = deck.Id, Name = "Ramp", NameKey = "RAMP", Position = 2 };
        var card = new CollectionCard(deck.Id, "ring") { CategoryIds = [category.Id] };
        var post = new ForumPost { DeckId = deck.Id, AuthorId = "owner", AuthorUsername = "Owner", Description = "Primer" };
        var comment = new ForumComment { ForumPostId = post.Id, AuthorId = "reader", AuthorUsername = "Reader", Content = "Nice!" };
        db.AddRange(deck, category, card, post, comment);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // No likes table in this schema. Exercise a second cascading dependent with a test-only like.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE ForumPosts SET ColorIdentityJson = '["U"]' WHERE Id = {post.Id};
            CREATE TABLE TestLikes (PostId TEXT REFERENCES ForumPosts(Id) ON DELETE CASCADE, UserId TEXT);
            INSERT INTO TestLikes VALUES ({post.Id}, 'reader');
            """);

        await migrator.MigrateAsync();

        Assert.DoesNotContain("ColorIdentityJson", await db.Database.SqlQueryRaw<string>(
            "SELECT name FROM pragma_table_info('ForumPosts')").ToListAsync());
        Assert.Equal(1, Assert.Single(await db.Database.SqlQueryRaw<int>("PRAGMA foreign_keys").ToListAsync()));
        Assert.Empty(await db.Database.SqlQueryRaw<string>("SELECT \"table\" AS Value FROM pragma_foreign_key_check").ToListAsync());
        var saved = await db.ForumPosts.Include(p => p.Comments).SingleAsync();
        Assert.Equal((post.Id, deck.Id, "Primer"), (saved.Id, saved.DeckId, saved.Description));
        var reply = Assert.Single(saved.Comments);
        Assert.Equal((comment.Id, post.Id, "reader", "Nice!"), (reply.Id, reply.ForumPostId, reply.AuthorId, reply.Content));
        Assert.Equal(post.Id, await db.Database.SqlQueryRaw<Guid>("SELECT PostId AS Value FROM TestLikes WHERE UserId = 'reader'").SingleAsync());
        var group = await db.DeckCategories.SingleAsync();
        Assert.Equal((category.Id, deck.Id, "Ramp", "RAMP", 2), (group.Id, group.DeckId, group.Name, group.NameKey, group.Position));
        Assert.Equal(category.Id, Assert.Single((await db.CollectionCards.SingleAsync(c => c.Id == card.Id)).CategoryIds));
    }
}

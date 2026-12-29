using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class ForumPostMigrationTests
{
    /// <summary>Records each read the service sends, so the test explains the real SQL.</summary>
    private sealed class Reads : DbCommandInterceptor
    {
        public List<(string Sql, SqliteParameter[] Parameters)> Sent { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sent.Add((command.CommandText,
                [.. command.Parameters.Cast<SqliteParameter>().Select(p => new SqliteParameter(p.ParameterName, p.Value))]));
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Comment_history_and_its_count_search_the_author_then_date_index(bool signedIn)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var reads = new Reads();
        await using var db = new MtgEngineDbContext(
            new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).AddInterceptors(reads).Options);
        await db.Database.MigrateAsync();
        var user = new User { Username = "alice", Email = "alice@example.test", PasswordHash = "x" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        reads.Sent.Clear();

        var cards = new AiFakes.Cards();
        var profiles = new ProfileService(db, cards, new ForumService(db, cards));
        await profiles.GetCommentHistoryAsync("alice", 1, 20, signedIn ? user.Id.ToString() : null);

        var history = reads.Sent.Where(r => r.Sql.Contains("\"ForumComments\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, history.Count);
        foreach (var (sql, parameters) in history)
        {
            await using var explain = connection.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
            explain.Parameters.AddRange(parameters);
            var plan = new List<string>();
            await using var reader = await explain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(3));
            Assert.Contains(plan, line => line.Contains("IX_ForumComments_AuthorId_CreatedAt (AuthorId=?)", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Dropping_stored_colours_preserves_post_comments_and_deck_categories()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261228043131_AddDeckHistory");

        var deckId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var categoryId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var cardId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var postId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var commentId = Guid.Parse("55555555-5555-5555-5555-555555555555");

        // Raw SQL names the columns of the schema being upgraded, so later model changes cannot break the seed.
        // No likes table in this schema. A test-only one exercises a second cascading dependent.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Collections (Id, UserId, Name, CreatedAt, UpdatedAt, IsDeck, Tags)
            VALUES ('11111111-1111-1111-1111-111111111111', 'owner', 'Published', '2020-01-01', '2020-01-01', 1, '[]');
            INSERT INTO DeckCategories (Id, DeckId, Name, NameKey, Position)
            VALUES ('22222222-2222-2222-2222-222222222222', '11111111-1111-1111-1111-111111111111', 'Ramp', 'RAMP', 2);
            INSERT INTO CollectionCards (Id, CollectionId, OracleId, Quantity, QuantityFoil, AddedAt, CategoryIds)
            VALUES ('33333333-3333-3333-3333-333333333333', '11111111-1111-1111-1111-111111111111', 'ring', 1, 0, '2020-01-01',
                '["22222222-2222-2222-2222-222222222222"]');
            INSERT INTO ForumPosts (Id, DeckId, AuthorId, AuthorUsername, Description, ColorIdentityJson, PublishedAt, UpdatedAt)
            VALUES ('44444444-4444-4444-4444-444444444444', '11111111-1111-1111-1111-111111111111', 'owner', 'Owner', 'Primer', '["U"]',
                '2020-01-01', '2020-01-01');
            INSERT INTO ForumComments (Id, ForumPostId, AuthorId, AuthorUsername, Content, CreatedAt, UpdatedAt)
            VALUES ('55555555-5555-5555-5555-555555555555', '44444444-4444-4444-4444-444444444444', 'reader', 'Reader', 'Nice!',
                '2020-01-01', '2020-01-01');
            CREATE TABLE TestLikes (PostId TEXT REFERENCES ForumPosts(Id) ON DELETE CASCADE, UserId TEXT);
            INSERT INTO TestLikes VALUES ('44444444-4444-4444-4444-444444444444', 'reader');
            """);

        await migrator.MigrateAsync();

        Assert.DoesNotContain("ColorIdentityJson", await db.Database.SqlQueryRaw<string>(
            "SELECT name FROM pragma_table_info('ForumPosts')").ToListAsync());
        Assert.Equal(1, Assert.Single(await db.Database.SqlQueryRaw<int>("PRAGMA foreign_keys").ToListAsync()));
        Assert.Empty(await db.Database.SqlQueryRaw<string>("SELECT \"table\" AS Value FROM pragma_foreign_key_check").ToListAsync());
        var saved = await db.ForumPosts.Include(p => p.Comments).SingleAsync();
        Assert.Equal((postId, deckId, "Primer"), (saved.Id, saved.DeckId, saved.Description));
        var reply = Assert.Single(saved.Comments);
        Assert.Equal((commentId, postId, "reader", "Nice!"), (reply.Id, reply.ForumPostId, reply.AuthorId, reply.Content));
        Assert.Equal(postId, await db.Database.SqlQueryRaw<Guid>("SELECT PostId AS Value FROM TestLikes WHERE UserId = 'reader'").SingleAsync());
        var group = await db.DeckCategories.SingleAsync();
        Assert.Equal((categoryId, deckId, "Ramp", "RAMP", 2), (group.Id, group.DeckId, group.Name, group.NameKey, group.Position));
        Assert.Equal(categoryId, Assert.Single((await db.CollectionCards.SingleAsync(c => c.Id == cardId)).CategoryIds));
    }
}

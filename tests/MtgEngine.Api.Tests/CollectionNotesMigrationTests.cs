using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Tests;

/// <summary>#121: a card keeps one note. The migration folds every per-finish note into the row note
/// without losing text, and strips the per-finish copies.</summary>
public sealed class CollectionNotesMigrationTests
{
    private const string Previous = "20261214205743_CollectionValueHistory";

    private static async Task<(SqliteConnection Connection, MtgEngineDbContext Db)> SeedAsync(string? notes, string finishJson)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Collections (Id, UserId, Name, CreatedAt, UpdatedAt, IsDeck, Tags)
            VALUES ('11111111-1111-1111-1111-111111111111', 'owner', 'Existing', '2020-01-01', '2020-01-01', 0, '[]');
            INSERT INTO CollectionCards (Id, CollectionId, OracleId, Quantity, QuantityFoil, QuantityEtched, AddedAt, Notes, FinishMetadataJson)
            VALUES ('22222222-2222-2222-2222-222222222222', '11111111-1111-1111-1111-111111111111', 'oracle', 1, 1, 1, '2020-01-01', @notes, @finishes);
            """, new SqliteParameter("@notes", (object?)notes ?? DBNull.Value), new SqliteParameter("@finishes", finishJson));
        await migrator.MigrateAsync();
        return (connection, db);
    }

    [Fact]
    public async Task Distinct_finish_notes_are_appended_to_the_card_note_with_their_finish_and_removed_from_the_finish()
    {
        var (connection, db) = await SeedAsync("shared",
            """{"nonfoil":{"Condition":"NM","Notes":"shared"},"foil":{"Notes":"foil only"},"etched":{"Notes":"etched only","Tags":["t"]}}""");
        await using var _ = connection;
        await using var __ = db;
        var row = await db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal("shared\nFoil: foil only\nEtched: etched only", row.Notes);
        Assert.DoesNotContain("Notes", row.FinishMetadataJson, StringComparison.Ordinal);
        Assert.Contains("\"Condition\":\"NM\"", row.FinishMetadataJson, StringComparison.Ordinal);
        Assert.Contains("\"Tags\":[\"t\"]", row.FinishMetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finish_note_on_a_card_without_a_note_becomes_the_note()
    {
        var (connection, db) = await SeedAsync(null, """{"nonfoil":{"Notes":"regular note"},"foil":{"Notes":"  "}}""");
        await using var _ = connection;
        await using var __ = db;
        var row = await db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal("Nonfoil: regular note", row.Notes);
        Assert.DoesNotContain("Notes", row.FinishMetadataJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bought NM copy at GP", """{"foil":{"Notes":"NM"}}""", "Bought NM copy at GP\nFoil: NM")]
    [InlineData(null, """{"nonfoil":{"Notes":"n"},"foil":{"Notes":"f"},"etched":{"Notes":"e"}}""", "Nonfoil: n\nFoil: f\nEtched: e")]
    [InlineData("card", """{"nonfoil":{"Notes":"x"},"foil":{"Notes":"x"}}""", "card\nNonfoil, Foil: x")]
    [InlineData("card", """{"foil":{"Notes":"x"},"etched":{"Notes":" x "}}""", "card\nFoil, Etched: x")]
    [InlineData("Signed by the artist", """{"etched":{"Notes":"artist"}}""", "Signed by the artist\nEtched: artist")]
    [InlineData(" kept ", """{"nonfoil":{"Notes":"kept"},"foil":{"Notes":"other"}}""", " kept \nFoil: other")]
    public async Task A_finish_note_is_skipped_only_when_it_equals_the_whole_card_note_or_an_earlier_finish_note(string? notes, string finishJson, string expected)
    {
        var (connection, db) = await SeedAsync(notes, finishJson);
        await using var _ = connection;
        await using var __ = db;
        Assert.Equal(expected, (await db.CollectionCards.AsNoTracking().SingleAsync()).Notes);
    }

    [Fact]
    public async Task Rows_without_finish_notes_and_unreadable_metadata_are_left_as_they_were()
    {
        var (connection, db) = await SeedAsync("kept", "not json");
        await using var _ = connection;
        await using var __ = db;
        var row = await db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal("kept", row.Notes);
        Assert.Equal("not json", row.FinishMetadataJson);
    }
}

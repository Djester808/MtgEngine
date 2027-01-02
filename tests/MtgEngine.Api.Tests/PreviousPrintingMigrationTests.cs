using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>The column for the old printing (#772) goes in and out of a table that already holds history.</summary>
public sealed class PreviousPrintingMigrationTests
{
    private const string Before = "20270102175240_CommanderDeckIndex";

    [Fact]
    public async Task Down_and_up_keep_every_history_row()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var at = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        db.CollectionCardEvents.AddRange(
            new CollectionCardEvent { UserId = "owner", CollectionName = "Binder", OracleId = "bolt", ScryfallId = "old", QuantityDelta = 2, QuantityAfter = 2, PriceUsd = 1.25m, CreatedAt = at },
            new CollectionCardEvent { UserId = "owner", CollectionName = "Binder", OracleId = "bolt", ScryfallId = "new", PreviousScryfallId = "old", EventType = CollectionCardEventType.PrintingChanged, QuantityAfter = 2, CreatedAt = at.AddHours(1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync(Before);

        Assert.DoesNotContain("PreviousScryfallId", await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('CollectionCardEvents')").ToListAsync());

        await migrator.MigrateAsync();

        // Going down drops what only the column held; everything else comes back as it was.
        var rows = await db.CollectionCardEvents.AsNoTracking().OrderBy(e => e.CreatedAt).ToListAsync();
        Assert.Equal([
            (CollectionCardEventType.Added, "Binder", "old", null, 2, 2, 1.25m, at),
            (CollectionCardEventType.PrintingChanged, "Binder", "new", null, 0, 2, null, at.AddHours(1)),
        ], rows.Select(e => (e.EventType, e.CollectionName, e.ScryfallId, e.PreviousScryfallId, e.QuantityDelta, e.QuantityAfter, e.PriceUsd, e.CreatedAt)));
        Assert.Contains("IX_CollectionCardEvents_UserId_OracleId_CreatedAt",
            await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_index_list('CollectionCardEvents')").ToListAsync());
    }
}

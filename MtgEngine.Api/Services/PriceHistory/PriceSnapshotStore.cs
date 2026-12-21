using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>
/// Adds daily prices without ever changing a day that is already stored. Two writers use it (the
/// daily recorder and the backfill) and may run at the same time: the unique index decides, the
/// first row stays and the second is dropped, so neither can fail or overwrite the other.
/// </summary>
internal static class PriceSnapshotStore
{
    // Each batch is one statement and so one short write lock; other writers get in between.
    private const int BatchSize = 500;

    /// <returns>How many rows were new.</returns>
    public static async Task<int> InsertMissingAsync(MtgEngineDbContext db, IEnumerable<CardPriceSnapshot> rows, CancellationToken ct)
    {
        var added = 0;
        foreach (var batch in rows.Chunk(BatchSize))
        {
            var sql = new StringBuilder("""
                INSERT INTO "CardPriceSnapshots" ("Id", "ScryfallId", "CapturedAt", "Usd", "UsdFoil", "UsdEtched", "Eur", "EurFoil", "Tix", "Source") VALUES
                """);
            var values = new List<object>();
            foreach (var row in batch)
            {
                sql.Append(values.Count == 0 ? "(" : ",(");
                object?[] columns = [row.Id, row.ScryfallId, row.CapturedAt, row.Usd, row.UsdFoil, row.UsdEtched, row.Eur, row.EurFoil, row.Tix, (int)row.Source];
                for (var i = 0; i < columns.Length; i++)
                {
                    sql.Append(i == 0 ? "" : ",").Append("@p").Append(values.Count);
                    values.Add(new SqliteParameter("@p" + values.Count, columns[i] ?? DBNull.Value));
                }
                sql.Append(')');
            }
            sql.Append(""" ON CONFLICT ("ScryfallId", "CapturedAt") DO NOTHING""");
            added += await db.Database.ExecuteSqlRawAsync(sql.ToString(), values, ct).ConfigureAwait(false);
        }
        return added;
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
    // The store releases the write lock between batches unless the caller owns the transaction.
    // The daily recorder holds it across all batches because the backfill starts valuing
    // collections as soon as it sees any Scryfall row for today.
    private const int BatchSize = 500;

    /// <returns>How many rows were new.</returns>
    public static async Task<int> InsertMissingAsync(MtgEngineDbContext db, IEnumerable<CardPriceSnapshot> rows, CancellationToken ct) =>
        (await InsertMissingWithIdAsync(db, rows, ct).ConfigureAwait(false)).Added;

    /// <returns>How many rows were new and the id of one of them, if any.</returns>
    public static async Task<(int Added, Guid? AddedId)> InsertMissingWithIdAsync(
        MtgEngineDbContext db, IEnumerable<CardPriceSnapshot> rows, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                INSERT INTO "CardPriceSnapshots" ("Id", "ScryfallId", "CapturedAt", "Usd", "UsdFoil", "UsdEtched", "Eur", "EurFoil", "Tix", "Source")
                VALUES (@id, @printing, @day, @usd, @foil, @etched, @eur, @eurFoil, @tix, @source)
                ON CONFLICT ("ScryfallId", "CapturedAt") DO NOTHING
                """;
            foreach (var name in new[] { "@id", "@printing", "@day", "@usd", "@foil", "@etched", "@eur", "@eurFoil", "@tix", "@source" })
                command.Parameters.Add(new SqliteParameter(name, DBNull.Value));

            var added = 0;
            Guid? addedId = null;
            var caller = db.Database.CurrentTransaction;
            foreach (var batch in rows.Chunk(BatchSize))
            {
                await using var transaction = caller is null ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
                command.Transaction = (caller ?? transaction)!.GetDbTransaction();
                foreach (var row in batch)
                {
                    command.Parameters[0].Value = row.Id;
                    command.Parameters[1].Value = row.ScryfallId;
                    command.Parameters[2].Value = row.CapturedAt;
                    command.Parameters[3].Value = (object?)row.Usd ?? DBNull.Value;
                    command.Parameters[4].Value = (object?)row.UsdFoil ?? DBNull.Value;
                    command.Parameters[5].Value = (object?)row.UsdEtched ?? DBNull.Value;
                    command.Parameters[6].Value = (object?)row.Eur ?? DBNull.Value;
                    command.Parameters[7].Value = (object?)row.EurFoil ?? DBNull.Value;
                    command.Parameters[8].Value = (object?)row.Tix ?? DBNull.Value;
                    command.Parameters[9].Value = (int)row.Source;
                    if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
                    {
                        added++;
                        addedId = row.Id;
                    }
                }
                if (transaction is not null)
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            return (added, addedId);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MtgEngine.Api.Data;

internal static class ReadSnapshot
{
    /// <summary>
    /// One consistent view for several reads that takes no write lock. EF's own
    /// <c>BeginTransactionAsync</c> is <c>BEGIN IMMEDIATE</c> on SQLite, which waits for any writer.
    /// </summary>
    public static async Task<IAsyncDisposable> BeginReadSnapshotAsync(this DatabaseFacade database, CancellationToken ct)
    {
        await database.OpenConnectionAsync(ct);
        var transaction = ((SqliteConnection)database.GetDbConnection()).BeginTransaction(deferred: true);
        await database.UseTransactionAsync(transaction, ct);
        return new Scope(database, transaction);
    }

    private sealed class Scope(DatabaseFacade database, SqliteTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await database.UseTransactionAsync(null);
            await transaction.DisposeAsync();
            await database.CloseConnectionAsync();
        }
    }
}

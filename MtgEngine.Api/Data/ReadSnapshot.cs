using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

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
        var enlisted = await database.UseTransactionAsync(transaction, ct);
        return new Scope(database, enlisted!, transaction);
    }

    private sealed class Scope(DatabaseFacade database, IDbContextTransaction enlisted, SqliteTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // UseTransaction opens the connection once more, and only disposing EF's wrapper gives that
            // open back; UseTransaction(null) leaves the connection open for the life of the context.
            await enlisted.DisposeAsync();
            await transaction.DisposeAsync();
            await database.CloseConnectionAsync();
        }
    }
}

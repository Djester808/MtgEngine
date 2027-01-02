using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MtgEngine.Api.Tests;

// Hold the first uncommitted write until the other request reaches BEGIN on its own connection.
internal sealed class WriteOverlap : DbTransactionInterceptor
{
    private readonly TaskCompletionSource<DbConnection> _writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<DbConnection> _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _armed;

    public async Task<HttpResponseMessage[]> RaceAsync(Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        _armed = true;
        var pending = first();
        var writer = await _writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var responses = await Task.WhenAll(pending, second());
        Assert.NotSame(writer, await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        return responses;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (_writing.Task.IsCompleted)
            _waiting.TrySetResult(connection);
        return ValueTask.FromResult(result);
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (_armed && _writing.TrySetResult(transaction.Connection!))
            await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}

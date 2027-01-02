using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit.Abstractions;

namespace MtgEngine.Api.Tests;

/// <summary>Records each read the service sends, so the test explains the real SQL.</summary>
internal sealed class QueryPlanReads(SqliteConnection connection, ITestOutputHelper? output = null) : DbCommandInterceptor
{
    private readonly List<(string Sql, SqliteParameter[] Parameters)> _sent = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        var parameters = command.Parameters.Cast<SqliteParameter>().Select(p => new SqliteParameter(p.ParameterName, p.Value));
        _sent.Add((command.CommandText, [.. parameters]));
        return ValueTask.FromResult(result);
    }

    public void Clear() => _sent.Clear();

    public async Task AssertSearchAsync(Func<string, bool> matches, string expectedSearch, int? expectedCount = null)
    {
        var reads = _sent.Where(r => matches(r.Sql)).ToList();
        Assert.NotEmpty(reads);
        if (expectedCount is int count)
            Assert.Equal(count, reads.Count);

        foreach (var read in reads)
        {
            var plan = await ExplainAsync(read.Sql, read.Parameters);
            Assert.Contains(plan, line => line.Contains(expectedSearch, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Exactly <paramref name="count"/> statements read collections or their cards, and each finds the cards by
    /// their collection: none prepares or walks the rows of every live collection first (#1301).
    /// </summary>
    public async Task AssertOwnCardsAsync(int count)
    {
        var reads = _sent.Where(r => r.Sql.Contains("\"Collections\"", StringComparison.Ordinal)
            || r.Sql.Contains("\"CollectionCards\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(count, reads.Count);

        foreach (var read in reads)
        {
            var plan = await ExplainAsync(read.Sql, read.Parameters);
            Assert.DoesNotContain(plan, line => line.StartsWith("MATERIALIZE", StringComparison.Ordinal)
                || line.Contains("IX_Collections_DeletedAt", StringComparison.Ordinal));
            Assert.Contains(plan, line => line.StartsWith("SEARCH", StringComparison.Ordinal)
                && line.Contains("INDEX IX_CollectionCards_CollectionId", StringComparison.Ordinal)
                && line.Contains("(CollectionId=?", StringComparison.Ordinal));
        }
    }

    private async Task<List<string>> ExplainAsync(string sql, SqliteParameter[] parameters)
    {
        await using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
        explain.Parameters.AddRange(parameters);
        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            plan.Add(reader.GetString(3));
        output?.WriteLine(string.Join(Environment.NewLine, plan));
        return plan;
    }
}

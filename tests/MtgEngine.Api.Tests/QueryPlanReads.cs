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

        foreach (var (sql, parameters) in reads)
        {
            await using var explain = connection.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
            explain.Parameters.AddRange(parameters);
            var plan = new List<string>();
            await using var reader = await explain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(3));
            output?.WriteLine(string.Join(Environment.NewLine, plan));
            Assert.Contains(plan, line => line.Contains(expectedSearch, StringComparison.Ordinal));
        }
    }
}

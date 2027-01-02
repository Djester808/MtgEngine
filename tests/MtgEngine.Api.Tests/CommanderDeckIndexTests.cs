using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using Xunit.Abstractions;

namespace MtgEngine.Api.Tests;

public sealed class CommanderDeckIndexTests(ITestOutputHelper output)
{
    private const string OracleId = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData(null)]
    [InlineData("22222222-2222-2222-2222-222222222222")]
    public Task Published_decks_search_by_commander_for_each_viewer(string? viewerId) =>
        AssertCommanderSearchAsync(service => service.GetCommanderDecksAsync(OracleId, viewerId: viewerId));

    [Fact]
    public Task Publication_history_searches_by_commander() =>
        AssertCommanderSearchAsync(service => service.GetCommanderHistoryAsync(OracleId));

    private async Task AssertCommanderSearchAsync(Func<CommanderStatsService, Task> query)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var reads = new QueryPlanReads(connection, output);
        await using var db = new MtgEngineDbContext(
            new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).AddInterceptors(reads).Options);
        await db.Database.MigrateAsync();
        reads.Clear();

        // No posts means no follow-up tally by deck ID, which also selects CommanderOracleId.
        await query(new CommanderStatsService(db, new AiFakes.Cards()));

        await reads.AssertSearchAsync(
            sql => sql.Contains("\"Collections\"", StringComparison.Ordinal)
                && sql.Contains("\"CommanderOracleId\"", StringComparison.Ordinal),
            "IX_Collections_CommanderOracleId (CommanderOracleId=?)");
    }
}

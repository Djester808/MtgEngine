using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Data;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Two requests filing at once, both through <c>POST /api/matches</c>.
/// </summary>
/// <remarks>
/// The second request is run to completion at a chosen moment inside the first, so each race
/// window is hit every time instead of when the scheduler happens to allow it.
/// </remarks>
public sealed class MatchFilingRaceTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly Rival _rival = new();
    private readonly WebApplicationFactory<Program> _raced;
    private readonly HttpClient _http;

    public MatchFilingRaceTests()
    {
        _raced = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.ConfigureDbContext<MtgEngineDbContext>(o => o.AddInterceptors(_rival.OnCommand, _rival.OnTransaction))));
        _http = _raced.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    private sealed record TokenBody(string Token);

    private sealed record Filed(Guid MatchId, string[] AttributedUsernames);

    private async Task<string> SignInAsync(string path, string username)
    {
        await _api.AddUserAsync(username);
        var response = await _http.SendAsync(ApiFactory.Post(path, new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private Task<string> SeatAsync(string username) => SignInAsync("/api/auth/seat-token", username);

    private Task<HttpResponseMessage> FileAsync(Guid id, string? seatToken, string? bearer = null, int life = 12) =>
        _http.SendAsync(ApiFactory.Post("/api/matches", new
        {
            startingLife = 40,
            clientMatchId = id,
            seats = new[]
            {
                new { seat = 0, displayName = "A", token = seatToken, won = true, finalLife = life },
                new { seat = 1, displayName = "B", token = (string?)null, won = false, finalLife = 0 },
            },
        }, bearer));

    private static async Task<Filed> FiledAsync(HttpResponseMessage? response)
    {
        Assert.NotNull(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Filed>())!;
    }

    private static async Task<string?> DetailAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("detail").GetString();
    }

    private Task<int> StoredAsync() => _api.WithDbAsync(db => db.LifeMatches.CountAsync());

    /// <summary>
    /// The rival's filing lands either once ours has read its sign-ins, or between our check of
    /// the game id and that read, when ours finds them already spent.
    /// </summary>
    [Theory]
    [InlineData(Moment.BeforeTheTransaction)]
    [InlineData(Moment.BeforeReadingSeatSignIns)]
    public async Task The_same_signed_in_game_filed_twice_at_once_is_stored_once_and_both_get_it(Moment moment)
    {
        var seat = await SeatAsync("jace");
        var id = Guid.NewGuid();
        HttpResponseMessage? rival = null;
        _rival.At(moment, async () => rival = await FileAsync(id, seat));

        var ours = await FiledAsync(await FileAsync(id, seat));

        Assert.Equal((await FiledAsync(rival)).MatchId, ours.MatchId);
        Assert.Equal(["jace"], ours.AttributedUsernames);
        Assert.Equal(1, await StoredAsync());
    }

    [Fact]
    public async Task The_same_all_guest_game_filed_twice_at_once_is_stored_once_and_both_get_it()
    {
        var owner = await SignInAsync("/api/auth/login", "owner");
        var id = Guid.NewGuid();
        HttpResponseMessage? rival = null;
        _rival.At(Moment.BeforeTheTransaction, async () => rival = await FileAsync(id, null, owner));

        var ours = await FiledAsync(await FileAsync(id, null, owner));

        Assert.Equal((await FiledAsync(rival)).MatchId, ours.MatchId);
        Assert.Equal(1, await StoredAsync());
    }

    [Fact]
    public async Task An_id_taken_by_another_account_mid_filing_is_a_conflict_that_does_not_hand_over_their_game()
    {
        var owner = await SignInAsync("/api/auth/login", "owner");
        var other = await SignInAsync("/api/auth/login", "other");
        var id = Guid.NewGuid();
        HttpResponseMessage? rival = null;
        _rival.At(Moment.BeforeTheTransaction, async () => rival = await FileAsync(id, null, other));

        var ours = await FileAsync(id, null, owner);

        var theirs = await FiledAsync(rival);
        Assert.Equal(HttpStatusCode.Conflict, ours.StatusCode);
        Assert.Equal("This game id was already used for a different game. Start a new game to file it.", await DetailAsync(ours));
        Assert.DoesNotContain(theirs.MatchId.ToString(), await ours.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await StoredAsync());
    }

    [Theory]
    [InlineData(Moment.BeforeTheTransaction, HttpStatusCode.Conflict, "This game was already recorded with these sign-ins.")]
    [InlineData(Moment.BeforeReadingSeatSignIns, HttpStatusCode.BadRequest, "The sign-in for seat 1 is no longer valid. Have that player sign in again.")]
    public async Task A_sign_in_spent_by_another_game_mid_filing_never_counts_twice(Moment moment, HttpStatusCode status, string detail)
    {
        var seat = await SeatAsync("jace");
        HttpResponseMessage? rival = null;
        _rival.At(moment, async () => rival = await FileAsync(Guid.NewGuid(), seat));

        var ours = await FileAsync(Guid.NewGuid(), seat);

        await FiledAsync(rival);
        Assert.Equal(status, ours.StatusCode);
        Assert.Equal(detail, await DetailAsync(ours));
        Assert.Equal(1, await StoredAsync());
    }

    public enum Moment
    {
        BeforeReadingSeatSignIns,
        BeforeTheTransaction,
    }

    /// <summary>Runs one competing request, once, at the chosen moment of the next filing.</summary>
    private sealed class Rival
    {
        private (Moment Moment, Func<Task> Request)? _next;

        public Rival() => (OnCommand, OnTransaction) = (new Commands(this), new Transactions(this));

        public IInterceptor OnCommand { get; }

        public IInterceptor OnTransaction { get; }

        public void At(Moment moment, Func<Task> request) => _next = (moment, request);

        private async Task ReachAsync(Moment moment)
        {
            if (_next is not { } next || next.Moment != moment)
                return;
            _next = null;
            await next.Request();
        }

        private sealed class Commands(Rival rival) : DbCommandInterceptor
        {
            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("FROM \"LifeSeatTokens\"", StringComparison.Ordinal))
                    await rival.ReachAsync(Moment.BeforeReadingSeatSignIns);
                return result;
            }
        }

        private sealed class Transactions(Rival rival) : DbTransactionInterceptor
        {
            public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
                DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
            {
                await rival.ReachAsync(Moment.BeforeTheTransaction);
                return result;
            }
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _raced.Dispose();
        _api.Dispose();
    }
}

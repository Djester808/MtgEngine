using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Recording games from the life counter.
/// </summary>
/// <remarks>
/// The tests that matter here are the attribution ones. A life counter runs on one shared
/// device, so the request naming who sat where is a claim by whoever holds the phone — and if
/// that claim were believed, anyone could write losses onto a stranger's record. Every case
/// below that ends in "guest" or an exception is that rule being enforced.
/// </remarks>
public sealed class LifeMatchServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly MtgEngineDbContext _db;
    private readonly TokenService _tokens;
    private readonly SeatTokenService _seats;
    private readonly AccountManagementService _accounts;
    private readonly Clock _clock = new();
    private readonly RaceInterceptor _race = new();
    private readonly IConfiguration _config;
    private readonly List<MtgEngineDbContext> _competitors = [];
    private readonly LifeMatchService _sut;

    private readonly User _nissa;
    private readonly User _jace;

    public LifeMatchServiceTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).AddInterceptors(_race).Options;
        _db = new MtgEngineDbContext(options);
        _db.Database.EnsureCreated();

        _nissa = AddUser("Nissa");
        _jace = AddUser("Jace");
        _db.SaveChanges();

        var config = _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = "life-counter-tests-signing-key-long-enough-for-hmac-sha256",
            })
            .Build();

        _tokens = new TokenService(config, new TestHostEnvironment());
        _seats = new SeatTokenService(_db, _tokens, _clock, config);
        _accounts = new AccountManagementService(_db, _tokens, new NoMail(), _clock, NullLogger<AccountManagementService>.Instance);
        _sut = new LifeMatchService(_db, _seats, _accounts, _clock);
    }

    private const string Password = "ValidPassword!123";

    /// <summary>A seat sign-in exactly as the endpoint mints one, at the fake clock's now.</summary>
    private async Task<string> SignIn(User user) => (await _seats.IssueAsync(user, CancellationToken.None)).Token;

    private User AddUser(string username)
    {
        var user = new User { Username = username, Email = $"{username}@example.com", PasswordHash = PasswordHasher.Hash(Password) };
        _db.Users.Add(user);
        return user;
    }

    private static RecordMatchSeatRequest Seat(
        int seat,
        string name,
        string? token = null,
        bool won = false,
        string? reason = null,
        int finalLife = 0) =>
        new()
        {
            Seat = seat,
            DisplayName = name,
            Token = token,
            Won = won,
            LossReason = reason,
            FinalLife = finalLife,
        };

    private Task<MatchRecordedDto> Record(params RecordMatchSeatRequest[] seats) =>
        _sut.RecordAsync(
            _nissa.Id,
            new RecordMatchRequest { StartingLife = 40, Seats = seats },
            CancellationToken.None);

    // ---- Attribution -------------------------------------------------------------------

    [Fact]
    public async Task Seat_with_a_valid_token_is_tied_to_that_account()
    {
        await Record(
            Seat(0, "Nissa", await SignIn(_nissa), won: true, finalLife: 12),
            Seat(1, "Jace", await SignIn(_jace), reason: "LifeTotal", finalLife: -3));

        var seats = await _db.LifeMatchSeats.OrderBy(s => s.Seat).ToListAsync();

        Assert.Equal(_nissa.Id, seats[0].UserId);
        Assert.Equal(_jace.Id, seats[1].UserId);
        Assert.True(seats[0].Won);
        Assert.Equal(MatchLossReason.LifeTotal, seats[1].LossReason);
    }

    [Fact]
    public async Task Seat_without_a_token_is_a_guest_and_lands_on_nobody_record()
    {
        var result = await Record(
            Seat(0, "Nissa", await SignIn(_nissa), won: true),
            Seat(1, "Someone from the shop"));

        var guest = await _db.LifeMatchSeats.SingleAsync(s => s.Seat == 1);

        Assert.Null(guest.UserId);
        Assert.Equal("Someone from the shop", guest.DisplayName);
        Assert.Equal(["Nissa"], result.AttributedUsernames);
    }

    [Fact]
    public async Task A_seat_cannot_be_claimed_for_an_account_without_that_account_token()
    {
        // The request names Jace in seat 1 and supplies nothing to back it up. The row must
        // record the name and no user id — otherwise every account's record is writable by
        // anyone who knows their display name.
        await Record(Seat(0, "Nissa", await SignIn(_nissa), won: true), Seat(1, "Jace"));

        Assert.Empty(await _db.LifeMatchSeats.Where(s => s.UserId == _jace.Id).ToListAsync());
    }

    [Fact]
    public async Task A_token_signed_with_another_key_is_refused()
    {
        var forged = new TokenService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:Secret"] = "a-different-key-entirely-but-also-long-enough-to-sign",
                })
                .Build(), new TestHostEnvironment())
            .GenerateSeat(_jace, new LifeSeatToken { UserId = _jace.Id, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1) });

        var nissa = await SignIn(_nissa);
        var ex = await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", nissa, won: true), Seat(1, "Jace", forged)));

        Assert.Contains("seat 2", ex.Message);
        Assert.Equal(1, ex.Seat);
        Assert.Empty(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task A_token_whose_account_is_gone_is_reported_rather_than_downgraded_to_a_guest()
    {
        // A JWT stays cryptographically valid after the account behind it is deleted, so
        // signature checking alone would happily write a seat against a user id nothing can
        // read back. Failing loudly is also the general rule here: a player who watched
        // themselves sign in and then win must not find the game silently filed under nobody.
        var orphaned = await SignIn(_jace);

        _db.Users.Remove(_jace);
        await _db.SaveChangesAsync();

        var nissa = await SignIn(_nissa);
        var ex = await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", nissa, won: true), Seat(1, "Jace", orphaned)));

        Assert.Equal(1, ex.Seat);
    }

    [Fact]
    public async Task An_unsigned_token_is_not_taken_on_its_own_word()
    {
        // "alg": "none" with the same NameIdentifier claim. Nothing in the app produces one;
        // the check exists because a validator that did not pin the algorithm would accept it.
        const string unsigned =
            "eyJhbGciOiJub25lIiwidHlwIjoiSldUIn0."
            + "eyJodHRwOi8vc2NoZW1hcy54bWxzb2FwLm9yZy93cy8yMDA1LzA1L2lkZW50aXR5L2NsYWltcy9uYW1laWRlbnRpZmllciI6ImIxN2ZmYzJkLTAwMDAtNDAwMC04MDAwLTAwMDAwMDAwMDAwMSJ9.";

        Assert.Null(await _seats.ReadAsync(unsigned, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-jwt")]
    public async Task Junk_is_not_a_sign_in(string? token)
    {
        Assert.Null(await _seats.ReadAsync(token, CancellationToken.None));
    }

    [Fact]
    public async Task One_account_cannot_hold_two_seats()
    {
        var token = await SignIn(_nissa);

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Record(Seat(0, "Nissa", token, won: true), Seat(1, "Nissa again", token)));
    }

    // ---- Shape of a game ----------------------------------------------------------------

    [Fact]
    public async Task Two_winners_is_refused()
    {
        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", won: true)));
    }

    [Fact]
    public async Task An_all_zero_game_id_is_refused_rather_than_shared_by_every_client()
    {
        var request = new RecordMatchRequest
        {
            ClientMatchId = Guid.Empty,
            StartingLife = 40,
            Seats = [Seat(0, "Nissa", won: true), Seat(1, "Jace")],
        };

        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            _sut.RecordAsync(_nissa.Id, request, CancellationToken.None));
        Assert.Empty(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_seat_numbers_are_refused()
    {
        await Assert.ThrowsAsync<InvalidRequestException>(() =>
            Record(Seat(0, "Nissa", won: true), Seat(0, "Jace")));
    }

    [Fact]
    public async Task Eight_seats_are_stored()
    {
        var seats = Enumerable.Range(0, 8)
            .Select(i => Seat(i, $"Player {i + 1}", won: i == 0))
            .ToArray();

        await Record(seats);

        Assert.Equal(8, await _db.LifeMatchSeats.CountAsync());
    }

    [Fact]
    public async Task An_unknown_loss_reason_becomes_unspecified_rather_than_a_nameless_value()
    {
        await Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", reason: "42"));

        var loser = await _db.LifeMatchSeats.SingleAsync(s => s.Seat == 1);
        Assert.Equal(MatchLossReason.Unspecified, loser.LossReason);
    }

    [Theory]
    [InlineData("Poison", MatchLossReason.Poison)]
    [InlineData("commanderdamage", MatchLossReason.CommanderDamage)]
    [InlineData("Conceded", MatchLossReason.Conceded)]
    [InlineData("EmptyLibrary", MatchLossReason.EmptyLibrary)]
    public async Task Every_loss_reason_the_counter_can_report_round_trips(string sent, MatchLossReason stored)
    {
        await Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", reason: sent));

        var loser = await _db.LifeMatchSeats.SingleAsync(s => s.Seat == 1);
        Assert.Equal(stored, loser.LossReason);
    }

    [Fact]
    public async Task A_start_time_from_the_future_is_replaced_with_now()
    {
        var now = _clock.GetUtcNow().UtcDateTime;

        await _sut.RecordAsync(
            _nissa.Id,
            new RecordMatchRequest
            {
                StartingLife = 40,
                StartedAt = DateTime.UtcNow.AddYears(3),
                Seats = [Seat(0, "Nissa", won: true), Seat(1, "Jace")],
            },
            CancellationToken.None);

        var match = await _db.LifeMatches.SingleAsync();
        Assert.Equal(now, match.StartedAt);
    }

    // ---- Reading a record ----------------------------------------------------------------

    [Fact]
    public async Task A_record_counts_only_the_seats_that_belong_to_the_player()
    {
        // A seat sign-in is spent by the game it files, so each game signs its players in again.
        await Record(Seat(0, "Nissa", await SignIn(_nissa), won: true), Seat(1, "Jace", await SignIn(_jace)));
        await Record(Seat(0, "Nissa", await SignIn(_nissa)), Seat(1, "Jace", await SignIn(_jace), won: true));
        await Record(Seat(0, "Nissa", await SignIn(_nissa)), Seat(1, "Jace", await SignIn(_jace), won: true));
        // A game Nissa was not in at all.
        await Record(Seat(0, "Jace", await SignIn(_jace), won: true), Seat(1, "A guest"));

        var record = await _sut.GetRecordAsync(_nissa.Id, CancellationToken.None);

        Assert.Equal(3, record.Played);
        Assert.Equal(1, record.Wins);
        Assert.Equal(2, record.Losses);
        Assert.Equal(0.333, record.WinRate);
    }

    [Fact]
    public async Task An_empty_record_does_not_divide_by_zero()
    {
        var record = await _sut.GetRecordAsync(_nissa.Id, CancellationToken.None);

        Assert.Equal(0, record.Played);
        Assert.Equal(0, record.WinRate);
        Assert.Empty(record.Recent);
    }

    [Fact]
    public async Task Recent_games_carry_the_other_seats_names()
    {
        await Record(
            Seat(0, "Nissa", await SignIn(_nissa), reason: "CommanderDamage", finalLife: 8),
            Seat(1, "Jace", won: true),
            Seat(2, "Chandra"));

        var recent = Assert.Single((await _sut.GetRecordAsync(_nissa.Id, CancellationToken.None)).Recent);

        Assert.Equal(3, recent.SeatCount);
        Assert.False(recent.Won);
        Assert.Equal("CommanderDamage", recent.LossReason);
        Assert.Equal(8, recent.FinalLife);
        Assert.Equal(["Jace", "Chandra"], recent.Opponents);
    }

    [Fact]
    public async Task Played_counts_every_game_even_past_the_recent_page()
    {
        for (var i = 0; i < LifeMatchLimits.RecentMatches + 5; i++)
            await Record(Seat(0, "Nissa", await SignIn(_nissa), won: true), Seat(1, "A guest"));

        var record = await _sut.GetRecordAsync(_nissa.Id, CancellationToken.None);

        Assert.Equal(LifeMatchLimits.RecentMatches + 5, record.Played);
        Assert.Equal(LifeMatchLimits.RecentMatches, record.Recent.Length);
    }

    // ---- Seat token lifetime and spending ---------------------------------------------------

    [Theory]
    [InlineData(16)] // past an access token's fifteen minutes: the game that used to fail
    [InlineData(11 * 60 + 59)]
    public async Task A_seat_sign_in_files_up_to_twelve_hours_later(int minutes)
    {
        var jace = await SignIn(_jace);
        _clock.Advance(TimeSpan.FromMinutes(minutes));

        var result = await Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", jace));

        Assert.Equal(["Jace"], result.AttributedUsernames);
    }

    [Theory]
    [InlineData(12 * 60)] // the ceiling itself is already out
    [InlineData(12 * 60 + 1)] // no skew widens it
    public async Task A_seat_sign_in_at_twelve_hours_is_refused_by_seat(int minutes)
    {
        var jace = await SignIn(_jace);
        _clock.Advance(TimeSpan.FromMinutes(minutes));

        var ex = await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", jace)));

        Assert.Equal(1, ex.Seat);
        Assert.Equal("The sign-in for seat 2 is no longer valid. Have that player sign in again.", ex.Message);
        Assert.Empty(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task Filing_spends_the_seat_sign_ins_in_the_same_commit()
    {
        var jace = await SignIn(_jace);
        await Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", jace));

        Assert.All(await _db.LifeSeatTokens.AsNoTracking().ToListAsync(), t => Assert.NotNull(t.RevokedAt));
        var ex = await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", jace)));
        Assert.Equal(1, ex.Seat);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task A_refused_seat_spends_nothing()
    {
        // Seat 1 is fine, seat 2 is junk: the request fails as a whole and seat 1 can still
        // file once seat 2 signs in again.
        var nissa = await SignIn(_nissa);
        await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", nissa, won: true), Seat(1, "Jace", "junk")));

        await Record(Seat(0, "Nissa", nissa, won: true), Seat(1, "Jace", await SignIn(_jace)));
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task An_app_access_token_is_not_a_seat_proof()
    {
        var access = _tokens.Generate(_jace, Guid.NewGuid());

        Assert.Null(await _seats.ReadAsync(access, CancellationToken.None));
    }

    [Fact]
    public async Task A_seat_that_signed_out_cannot_be_filed()
    {
        var jace = await SignIn(_jace);
        await _sut.SignOutSeatAsync(jace, CancellationToken.None);

        await Assert.ThrowsAsync<SeatSignInException>(() =>
            Record(Seat(0, "Nissa", won: true), Seat(1, "Jace", jace)));
    }

    [Fact]
    public async Task A_password_change_withdraws_seat_sign_ins_with_every_other_session()
    {
        var jace = await SignIn(_jace);
        _jace.TokenVersion++;
        await _db.SaveChangesAsync();

        Assert.Null(await _seats.ReadAsync(jace, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_the_account_removes_its_seat_sign_ins()
    {
        var jace = await SignIn(_jace);

        await _accounts.DeleteAsync(_jace.Id, Password, CancellationToken.None);

        Assert.False(await _db.LifeSeatTokens.AnyAsync(t => t.UserId == _jace.Id));
        Assert.Null(await _seats.ReadAsync(jace, CancellationToken.None));
    }

    [Fact]
    public async Task Seat_sign_in_opens_no_session_and_carries_the_record()
    {
        await Record(Seat(0, "Jace", await SignIn(_jace), won: true), Seat(1, "A guest"));

        var signIn = await _sut.SignInSeatAsync(new SeatTokenRequest("JACE@example.com", Password), CancellationToken.None);

        Assert.Equal("Jace", signIn.Username);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime + SeatTokenService.MaxLifetime, signIn.ExpiresAt);
        Assert.Equal(1, signIn.Record.Wins);
        Assert.Empty(await _db.AccountSessions.ToListAsync());
        Assert.NotNull(await _seats.ReadAsync(signIn.Token, CancellationToken.None));
    }

    [Fact]
    public async Task Seat_sign_in_with_a_wrong_password_mints_nothing()
    {
        await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            _sut.SignInSeatAsync(new SeatTokenRequest("Jace", "wrong"), CancellationToken.None));
        Assert.Empty(await _db.LifeSeatTokens.ToListAsync());
    }

    [Fact]
    public async Task With_no_app_session_the_first_signed_in_seat_files_the_game()
    {
        await _sut.RecordAsync(
            null,
            new RecordMatchRequest { Seats = [Seat(0, "A guest"), Seat(1, "Jace", await SignIn(_jace), won: true)] },
            CancellationToken.None);

        Assert.Equal(_jace.Id, (await _db.LifeMatches.SingleAsync()).RecordedByUserId);
    }

    [Fact]
    public async Task With_no_app_session_and_nobody_seated_there_is_no_one_to_file_it()
    {
        await Assert.ThrowsAsync<AccountAuthenticationException>(() => _sut.RecordAsync(
            null,
            new RecordMatchRequest { Seats = [Seat(0, "A", won: true), Seat(1, "B")] },
            CancellationToken.None));
    }

    [Fact]
    public async Task Expired_seat_sign_ins_are_pruned()
    {
        await SignIn(_jace);
        await CacheCleanupWorker.PruneAccountsAsync(_db, _clock.GetUtcNow().UtcDateTime + SeatTokenService.MaxLifetime, CancellationToken.None);
        Assert.Empty(await _db.LifeSeatTokens.ToListAsync());
    }

    [Fact]
    public async Task Filing_the_same_game_twice_returns_the_first_and_stores_one()
    {
        // A retry after a dropped response: the sign-ins are already spent, and the answer
        // must be the game that was filed, not a sign-in error that sends players back.
        var request = new RecordMatchRequest
        {
            ClientMatchId = Guid.NewGuid(),
            Seats = [Seat(0, "Nissa", await SignIn(_nissa), won: true), Seat(1, "Jace", await SignIn(_jace))],
        };

        var first = await _sut.RecordAsync(_nissa.Id, request, CancellationToken.None);
        var again = await _sut.RecordAsync(_nissa.Id, request, CancellationToken.None);

        Assert.Equal(first.MatchId, again.MatchId);
        Assert.Equal(["Nissa", "Jace"], again.AttributedUsernames);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    // ---- A game id sent again ----------------------------------------------------------------
    //
    // The id is what makes a retry safe, so it must not also be a way to read a filed game or
    // to overwrite one: the filed game goes back only to whoever filed it, and only when the
    // request is that same game.

    private const string ReusedId = "This game id was already used for a different game. Start a new game to file it.";

    private static RecordMatchRequest Game(Guid id, string? nissa = null, string? jace = null, int nissaLife = 12) => new()
    {
        ClientMatchId = id,
        Seats = [Seat(0, "Nissa", nissa, won: true, finalLife: nissaLife), Seat(1, "Jace", jace, reason: "LifeTotal")],
    };

    [Fact]
    public async Task A_filed_game_id_sent_by_nobody_is_refused_rather_than_handed_back()
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(null, Game(id, jace: await SignIn(_jace)), CancellationToken.None);

        await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            _sut.RecordAsync(null, Game(id), CancellationToken.None));
    }

    [Fact]
    public async Task A_filed_game_id_sent_by_another_account_is_a_conflict()
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(_nissa.Id, Game(id), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(_jace.Id, Game(id), CancellationToken.None));

        Assert.Equal(ReusedId, ex.Message);
    }

    [Fact]
    public async Task A_different_game_sent_with_a_used_id_is_a_conflict_not_silently_dropped()
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(_nissa.Id, Game(id, nissaLife: 12), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(_nissa.Id, Game(id, nissaLife: 5), CancellationToken.None));

        Assert.Equal(ReusedId, ex.Message);
        Assert.Equal(12, (await _db.LifeMatchSeats.AsNoTracking().SingleAsync(s => s.Seat == 0)).FinalLife);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    // Each field of a filed game that a resend must repeat exactly; changing any one of them
    // makes it a different game, which the used id must refuse rather than hand back.
    [Theory]
    [InlineData("starting life")]
    [InlineData("seat count")]
    [InlineData("display name")]
    [InlineData("who won")]
    [InlineData("loss reason")]
    public async Task A_resend_that_differs_in_one_field_is_a_conflict(string field)
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(_nissa.Id, Game(id), CancellationToken.None);
        var nissa = Seat(0, "Nissa", won: true, finalLife: 12);
        var jace = Seat(1, "Jace", reason: "LifeTotal");
        var changed = field switch
        {
            "starting life" => Game(id) with { StartingLife = 20 },
            "seat count" => Game(id) with { Seats = [nissa, jace, Seat(2, "Liliana", reason: "LifeTotal")] },
            "display name" => Game(id) with { Seats = [nissa, Seat(1, "Jace B.", reason: "LifeTotal")] },
            "who won" => Game(id) with { Seats = [Seat(0, "Nissa", finalLife: 12), jace] },
            "loss reason" => Game(id) with { Seats = [nissa, Seat(1, "Jace", reason: "Poison")] },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(_nissa.Id, changed, CancellationToken.None));

        Assert.Equal(ReusedId, ex.Message);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task A_resend_of_the_same_game_as_typed_returns_the_first()
    {
        // The counter sends names as typed and may send a reason for the winner; the stored
        // game has the name trimmed and no reason for a winner. A retry must still match it.
        var asTyped = new RecordMatchRequest
        {
            ClientMatchId = Guid.NewGuid(),
            Seats = [Seat(0, " Nissa ", won: true, reason: "Poison", finalLife: 12), Seat(1, "Jace", reason: "LifeTotal")],
        };

        var first = await _sut.RecordAsync(_nissa.Id, asTyped, CancellationToken.None);
        var again = await _sut.RecordAsync(_nissa.Id, asTyped, CancellationToken.None);

        Assert.Equal(first.MatchId, again.MatchId);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task A_used_id_with_a_seat_newly_signed_in_is_a_different_game_and_spends_nothing()
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(_nissa.Id, Game(id), CancellationToken.None);
        var jace = await SignIn(_jace);

        await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(_nissa.Id, Game(id, jace: jace), CancellationToken.None));

        Assert.NotNull(await _seats.ReadAsync(jace, CancellationToken.None));
    }

    [Fact]
    public async Task An_anonymous_retry_with_the_spent_seat_sign_ins_returns_the_first()
    {
        // The table with no app session: the only proof of who filed it is the seat sign-in
        // that filing spent, and a retry after a lost response carries exactly that.
        var request = Game(Guid.NewGuid(), jace: await SignIn(_jace));

        var first = await _sut.RecordAsync(null, request, CancellationToken.None);
        var again = await _sut.RecordAsync(null, request, CancellationToken.None);

        Assert.Equal(first.MatchId, again.MatchId);
        Assert.Equal(["Jace"], again.AttributedUsernames);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task An_anonymous_resend_by_the_same_player_on_a_new_sign_in_gets_their_game_and_spends_nothing()
    {
        // The filer is an account, not one token: the same player signing in again and resending
        // the same game reads back their own game, and the new sign-in stays live for the next one.
        var id = Guid.NewGuid();
        var first = await _sut.RecordAsync(null, Game(id, jace: await SignIn(_jace)), CancellationToken.None);
        var later = await SignIn(_jace);

        var again = await _sut.RecordAsync(null, Game(id, jace: later), CancellationToken.None);

        Assert.Equal(first.MatchId, again.MatchId);
        Assert.NotNull(await _seats.ReadAsync(later, CancellationToken.None));
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task An_anonymous_resend_signed_in_as_a_different_player_is_a_conflict()
    {
        var id = Guid.NewGuid();
        await _sut.RecordAsync(null, Game(id, jace: await SignIn(_jace)), CancellationToken.None);
        var nissa = await SignIn(_nissa);

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(null, Game(id, nissa: nissa), CancellationToken.None));

        Assert.Equal(ReusedId, ex.Message);
    }

    [Fact]
    public async Task A_seat_token_from_a_changed_password_does_not_identify_the_filer()
    {
        var id = Guid.NewGuid();
        var jace = await SignIn(_jace);
        await _sut.RecordAsync(null, Game(id, jace: jace), CancellationToken.None);
        _jace.TokenVersion++;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            _sut.RecordAsync(null, Game(id, jace: jace), CancellationToken.None));
    }

    // ---- Two filings at once -----------------------------------------------------------------
    //
    // The race interceptor runs a competing request to completion at the moment this one
    // opens its transaction: after it has checked the id and read its sign-ins, before it
    // spends or saves anything. That is the window the two race branches exist for.

    [Fact]
    public async Task The_same_game_racing_for_the_same_sign_ins_is_stored_once_and_both_get_it()
    {
        var request = Game(Guid.NewGuid(), nissa: await SignIn(_nissa));
        MatchRecordedDto? competitor = null;
        _race.Next = async () => competitor = await Competitor().RecordAsync(null, request, CancellationToken.None);

        var ours = await _sut.RecordAsync(null, request, CancellationToken.None);

        Assert.NotNull(competitor);
        Assert.Equal(competitor.MatchId, ours.MatchId);
        Assert.Equal(["Nissa"], ours.AttributedUsernames);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task Sign_ins_spent_first_by_a_different_game_are_a_conflict_and_file_nothing()
    {
        var nissa = await SignIn(_nissa);
        var ours = Guid.NewGuid();
        _race.Next = () => Competitor().RecordAsync(null, Game(Guid.NewGuid(), nissa: nissa), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(null, Game(ours, nissa: nissa), CancellationToken.None));

        Assert.Equal("This game was already recorded with these sign-ins.", ex.Message);
        Assert.False(await _db.LifeMatches.AnyAsync(m => m.ClientMatchId == ours));
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task The_same_all_guest_game_filed_twice_at_once_is_stored_once()
    {
        var request = Game(Guid.NewGuid());
        MatchRecordedDto? competitor = null;
        _race.Next = async () => competitor = await Competitor().RecordAsync(_nissa.Id, request, CancellationToken.None);

        var ours = await _sut.RecordAsync(_nissa.Id, request, CancellationToken.None);

        Assert.NotNull(competitor);
        Assert.Equal(competitor.MatchId, ours.MatchId);
        Assert.Single(await _db.LifeMatches.ToListAsync());
    }

    [Fact]
    public async Task A_different_game_racing_in_on_the_same_id_is_a_conflict()
    {
        var id = Guid.NewGuid();
        _race.Next = () => Competitor().RecordAsync(_nissa.Id, Game(id, nissaLife: 5), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidResourceStateException>(() =>
            _sut.RecordAsync(_nissa.Id, Game(id, nissaLife: 12), CancellationToken.None));

        Assert.Equal(ReusedId, ex.Message);
        Assert.Equal(5, (await _db.LifeMatchSeats.AsNoTracking().SingleAsync(s => s.Seat == 0)).FinalLife);
    }

    [Theory]
    [InlineData("00:20:00", 20)]
    [InlineData(null, 12 * 60)]
    public void Seat_lifetime_can_be_shortened_in_configuration(string? setting, int minutes)
    {
        var service = new SeatTokenService(_db, _tokens, _clock, Config(setting));
        Assert.Equal(TimeSpan.FromMinutes(minutes), service.Lifetime);
    }

    [Theory]
    [InlineData("12:00:01")]
    [InlineData("00:00:00")]
    [InlineData("soon")]
    public void Seat_lifetime_cannot_be_configured_past_twelve_hours_or_to_nonsense(string setting)
    {
        Assert.Throws<ConfigurationException>(() => new SeatTokenService(_db, _tokens, _clock, Config(setting)));
    }

    private static IConfiguration Config(string? lifetime) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [SeatTokenService.LifetimeSetting] = lifetime })
        .Build();

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class NoMail : IAccountEmailSender
    {
        public Task SendAsync(string address, string subject, string body, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>A second request on the same database, as a concurrent filing would be.</summary>
    private LifeMatchService Competitor()
    {
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);
        _competitors.Add(db);
        return new LifeMatchService(
            db,
            new SeatTokenService(db, _tokens, _clock, _config),
            new AccountManagementService(db, _tokens, new NoMail(), _clock, NullLogger<AccountManagementService>.Instance),
            _clock);
    }

    /// <summary>Runs <see cref="Next"/> once, just before the service's next transaction opens.</summary>
    private sealed class RaceInterceptor : DbTransactionInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Next is { } race)
            {
                Next = null;
                await race();
            }
            return result;
        }
    }

    public void Dispose()
    {
        foreach (var db in _competitors)
            db.Dispose();
        _db.Dispose();
        _conn.Dispose();
    }
}

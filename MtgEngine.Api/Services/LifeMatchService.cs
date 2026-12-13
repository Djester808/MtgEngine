using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public interface ILifeMatchService
{
    /// <param name="callerId">
    /// The device's own signed-in account, or null when nobody is signed in to the app — then
    /// the game is filed on its seat sign-ins alone.
    /// </param>
    Task<MatchRecordedDto> RecordAsync(Guid? callerId, RecordMatchRequest request, CancellationToken ct);

    Task<PlayerRecordDto> GetRecordAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Signs a player in at one seat: checks the password, mints a seat token, and returns the
    /// player's record with it so the seat can show it without the token reading anything.
    /// </summary>
    Task<SeatTokenResponse> SignInSeatAsync(SeatTokenRequest request, CancellationToken ct);

    /// <summary>The seat signing out. Unreadable tokens are ignored.</summary>
    Task SignOutSeatAsync(string? token, CancellationToken ct);
}

/// <summary>
/// Stores finished games from the life counter, and reads back one player's record.
/// </summary>
/// <remarks>
/// The trust model is the whole design. Nothing refereed these games, so the record is only
/// as good as the rule that a seat is tied to an account **only** by a token that account's
/// own player produced by signing in on the counter. That confines a fabricated match to the
/// fabricator's own numbers: a player who never signs in on somebody else's device cannot
/// have a loss written against them, whatever the device claims.
/// </remarks>
public sealed class LifeMatchService : ILifeMatchService
{
    private readonly MtgEngineDbContext _db;
    private readonly ISeatTokenService _seatTokens;
    private readonly AccountManagementService _accounts;
    private readonly TimeProvider _clock;

    /// <summary>
    /// How far back a client-supplied start time is believed.
    /// </summary>
    /// <remarks>
    /// The counter runs at a table and submits when it can, so a slightly old
    /// <c>StartedAt</c> is normal — but it comes off a device clock, and an unbounded one lets
    /// a game be filed under any date at all.
    /// </remarks>
    private static readonly TimeSpan MaxBacklog = TimeSpan.FromDays(2);

    public LifeMatchService(
        MtgEngineDbContext db,
        ISeatTokenService seatTokens,
        AccountManagementService accounts,
        TimeProvider clock)
    {
        _db = db;
        _seatTokens = seatTokens;
        _accounts = accounts;
        _clock = clock;
    }

    public async Task<SeatTokenResponse> SignInSeatAsync(SeatTokenRequest request, CancellationToken ct)
    {
        var user = await _accounts.VerifyCredentialsAsync(request.Username, request.Password, ct).ConfigureAwait(false);
        var (token, expiresAt) = await _seatTokens.IssueAsync(user, ct).ConfigureAwait(false);
        var record = await GetRecordAsync(user.Id, ct).ConfigureAwait(false);
        return new SeatTokenResponse(token, user.Username, expiresAt, record);
    }

    public Task SignOutSeatAsync(string? token, CancellationToken ct) => _seatTokens.RevokeAsync(token, ct);

    public async Task<MatchRecordedDto> RecordAsync(Guid? callerId, RecordMatchRequest request, CancellationToken ct)
    {
        var seats = request.Seats;

        if (seats.Select(s => s.Seat).Distinct().Count() != seats.Length)
            throw new InvalidRequestException("Two players were given the same seat.");

        // A game ends when one player is left (CR 104.2a) or when everyone loses at once
        // (CR 104.4b covers the draw). Two winners is neither, and this counter has no
        // concept of teams, so it is a client bug rather than a table that happened.
        if (seats.Count(s => s.Won) > 1)
            throw new InvalidRequestException("A game cannot have more than one winner.");

        // An all-zero id would make every client that sends it the same game.
        if (request.ClientMatchId == Guid.Empty)
            throw new InvalidRequestException("The game id is missing.");

        // Idempotent before anything else: a retry after a lost response carries sign-ins the
        // first attempt already spent, and must get the filed game back, not a sign-in error.
        if (await FindFiledAsync(request.ClientMatchId, ct).ConfigureAwait(false) is { } filed)
            return filed;

        var attribution = await ResolveSeatOwnersAsync(seats, ct).ConfigureAwait(false);

        // A stream of records needs an owner: the device's own account when it has one, else
        // the first player who signed in at a seat. A table with neither is nobody's game.
        var recordedBy = callerId
            ?? (attribution.Count > 0
                ? attribution.MinBy(kv => kv.Key).Value.UserId
                : throw new AccountAuthenticationException("Sign in, or sign a player in at a seat, to record a game."));

        var now = _clock.GetUtcNow().UtcDateTime;
        var startedAt = request.StartedAt is { } claimed
            && claimed <= now
            && claimed >= now - MaxBacklog
                ? claimed
                : now;

        var match = new LifeMatch
        {
            ClientMatchId = request.ClientMatchId,
            RecordedByUserId = recordedBy,
            StartedAt = startedAt,
            RecordedAt = now,
            StartingLife = request.StartingLife,
            Seats = seats
                .Select(s => new LifeMatchSeat
                {
                    Seat = s.Seat,
                    UserId = attribution.TryGetValue(s.Seat, out var owner) ? owner.UserId : null,
                    DisplayName = s.DisplayName.Trim(),
                    Won = s.Won,
                    LossReason = s.Won ? MatchLossReason.Unspecified : ParseReason(s.LossReason),
                    FinalLife = s.FinalLife,
                })
                .ToList(),
        };

        // The game and the spending of its sign-ins commit together. A seat token lives until
        // its game is filed: a second filing with the same sign-ins is refused, and a crash
        // between the two would otherwise leave a filed game with live tokens or the reverse.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var tokenIds = attribution.Values.Select(o => o.TokenId).ToList();
        if (tokenIds.Count > 0
            && await _seatTokens.SpendAsync(tokenIds, ct).ConfigureAwait(false) != tokenIds.Count)
        {
            // Another request spent one of them first — usually the same game sent twice at
            // once, which the id resolves; anything else is a genuine conflict.
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            return await FindFiledAsync(request.ClientMatchId, ct).ConfigureAwait(false)
                ?? throw new InvalidResourceStateException("This game was already recorded with these sign-ins.");
        }

        _db.LifeMatches.Add(match);
        try
        {
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (request.ClientMatchId is not null)
        {
            // The same all-guest game filed twice at once: the unique id caught it.
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            _db.ChangeTracker.Clear();
            return await FindFiledAsync(request.ClientMatchId, ct).ConfigureAwait(false)
                ?? throw new InvalidResourceStateException("This game could not be recorded. Try again.");
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return new MatchRecordedDto(
            match.Id,
            attribution.OrderBy(kv => kv.Key).Select(kv => kv.Value.Username).ToArray());
    }

    public async Task<PlayerRecordDto> GetRecordAsync(Guid userId, CancellationToken ct)
    {
        var recent = await _db.LifeMatchSeats
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.Match!.RecordedAt)
            .Select(s => new
            {
                s.MatchId,
                s.Match!.RecordedAt,
                s.Won,
                s.LossReason,
                s.FinalLife,
                // Projected in the same query rather than fetched per row: a 20-game history
                // was otherwise 21 round trips for a list of names.
                Others = s.Match.Seats
                    .Where(o => o.Id != s.Id)
                    .OrderBy(o => o.Seat)
                    .Select(o => o.DisplayName)
                    .ToList(),
            })
            .Take(LifeMatchLimits.RecentMatches)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Counted over every row, not over the page above — a record that only reflected the
        // last twenty games would silently reset itself as someone kept playing.
        var played = await _db.LifeMatchSeats
            .AsNoTracking()
            .CountAsync(s => s.UserId == userId, ct)
            .ConfigureAwait(false);

        var wins = await _db.LifeMatchSeats
            .AsNoTracking()
            .CountAsync(s => s.UserId == userId && s.Won, ct)
            .ConfigureAwait(false);

        return new PlayerRecordDto(
            played,
            wins,
            played - wins,
            played == 0 ? 0 : Math.Round((double)wins / played, 3),
            recent
                .Select(m => new MatchSummaryDto(
                    m.MatchId,
                    m.RecordedAt,
                    m.Others.Count + 1,
                    m.Won,
                    m.LossReason.ToString(),
                    m.FinalLife,
                    [.. m.Others]))
                .ToArray());
    }

    /// <summary>The game already filed under this counter id, as filing it returned, or null.</summary>
    private async Task<MatchRecordedDto?> FindFiledAsync(Guid? clientMatchId, CancellationToken ct)
    {
        if (clientMatchId is not { } id)
            return null;

        var filed = await _db.LifeMatches
            .AsNoTracking()
            .Where(m => m.ClientMatchId == id)
            .Select(m => new
            {
                m.Id,
                Usernames = m.Seats
                    .Where(s => s.UserId != null)
                    .OrderBy(s => s.Seat)
                    .Select(s => _db.Users.Where(u => u.Id == s.UserId).Select(u => u.Username).FirstOrDefault() ?? string.Empty)
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return filed is null ? null : new MatchRecordedDto(filed.Id, [.. filed.Usernames]);
    }

    /// <summary>
    /// Turns each seat's token into the account it belongs to, refusing the whole request
    /// rather than quietly dropping one.
    /// </summary>
    /// <remarks>
    /// Silently downgrading an unreadable token to "guest" would be the worse failure: the
    /// player watches themselves sign in, wins, and finds nothing on their record with nothing
    /// having reported a problem. A seat sign-in past its twelve hours, one already spent on
    /// an earlier game, one the seat signed out of, or an app access token sent in its place
    /// are the cases; the client's answer is to have that seat sign in again, which is why
    /// the refusal names the seat. An account deleted since its seat signed in lands here too:
    /// deletion removes its seat-token rows and bumps its token version.
    /// </remarks>
    private async Task<Dictionary<int, SeatProof>> ResolveSeatOwnersAsync(
        RecordMatchSeatRequest[] seats,
        CancellationToken ct)
    {
        var byUser = new HashSet<Guid>();
        var owners = new Dictionary<int, SeatProof>();

        foreach (var seat in seats)
        {
            if (string.IsNullOrWhiteSpace(seat.Token))
                continue;

            var proof = await _seatTokens.ReadAsync(seat.Token, ct).ConfigureAwait(false)
                ?? throw new SeatSignInException(
                    seat.Seat,
                    $"The sign-in for seat {seat.Seat + 1} is no longer valid. Have that player sign in again.");

            if (!byUser.Add(proof.UserId))
                throw new InvalidRequestException("One account cannot hold two seats in the same game.");

            owners[seat.Seat] = proof;
        }

        return owners;
    }

    /// <summary>
    /// A reason name off the wire, or <see cref="MatchLossReason.Unspecified"/>.
    /// </summary>
    /// <remarks>
    /// Case-insensitive but checked against the defined members: <c>Enum.TryParse</c> accepts
    /// "7" for a value no member has, which would store a reason the enum cannot name back.
    /// </remarks>
    private static MatchLossReason ParseReason(string? name) =>
        Enum.TryParse<MatchLossReason>(name, ignoreCase: true, out var reason)
        && Enum.IsDefined(reason)
            ? reason
            : MatchLossReason.Unspecified;
}

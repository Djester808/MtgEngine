using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed partial class AccountManagementService
{
    private async Task<AccountSignIn> StartAsync(User user, string device, CancellationToken ct)
    {
        var refresh = NewRefresh();
        var session = NewSession(user.Id, refresh, device, Guid.NewGuid(), Now.AddDays(30));
        db.AccountSessions.Add(session);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Response(user, session, refresh);
    }

    private AccountSession NewSession(Guid userId, string refresh, string device, Guid family, DateTime expires) => new()
    {
        UserId = userId,
        FamilyId = family,
        RefreshHash = Hash(refresh),
        DeviceLabel = device[..Math.Min(device.Length, 160)],
        CreatedAt = Now,
        LastUsedAt = Now,
        ExpiresAt = expires,
    };

    private AccountSignIn Response(User user, AccountSession session, string refresh) =>
        new(new AuthTokenResponse(tokens.Generate(user, session.FamilyId), user.Username), refresh, session.ExpiresAt);

    // Include spent rows: they still identify the owner for logout/reset and detect replay on refresh.
    private async Task<AccountSession?> FindSessionAsync(string? refresh, CancellationToken ct)
    {
        if (refresh is not { Length: >= 64 and <= 128 })
            return null;
        var hash = Hash(refresh);
        return await db.AccountSessions.AsNoTracking().FirstOrDefaultAsync(s => s.RefreshHash == hash, ct).ConfigureAwait(false);
    }

    public async Task<AccountSignIn> RefreshAsync(string? refresh, Guid? expectedAccountId, CancellationToken ct)
    {
        var session = await FindSessionAsync(refresh, ct).ConfigureAwait(false);
        if (session is null || session.ExpiresAt <= Now)
            throw new AccountAuthenticationException("Sign in again to continue.");
        // Before the replay check: a tab of another account that sends a cookie just renewed
        // elsewhere must not end that account's sign-in.
        if (expectedAccountId.HasValue && expectedAccountId.Value != session.UserId)
            throw new InvalidResourceStateException("Another account is signed in in this browser.");
        if (session.RevokedAt.HasValue)
        {
            await RevokeAsync(session.UserId, session.FamilyId, ct).ConfigureAwait(false);
            throw new AccountAuthenticationException("That session was reused. Sign in again.");
        }
        var user = await LoadAsync(session.UserId, ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var spent = await db.AccountSessions.Where(s => s.Id == session.Id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, Now), ct).ConfigureAwait(false);
        if (spent == 0)
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            await RevokeAsync(session.UserId, session.FamilyId, ct).ConfigureAwait(false);
            throw new AccountAuthenticationException("That session was reused. Sign in again.");
        }
        var nextRefresh = NewRefresh();
        var next = NewSession(user.Id, nextRefresh, session.DeviceLabel, session.FamilyId, session.ExpiresAt);
        db.AccountSessions.Add(next);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Response(user, next, nextRefresh);
    }

    public async Task<AccountSessionDetails[]> SessionsAsync(Guid id, Guid? current, CancellationToken ct) =>
        await db.AccountSessions.AsNoTracking().Where(s => s.UserId == id && s.RevokedAt == null && s.ExpiresAt > Now)
            .OrderByDescending(s => s.LastUsedAt)
            .Select(s => new AccountSessionDetails(s.FamilyId, s.DeviceLabel, s.CreatedAt, s.LastUsedAt, s.ExpiresAt, s.FamilyId == current))
            .ToArrayAsync(ct).ConfigureAwait(false);

    public Task<int> RevokeAsync(Guid id, Guid family, CancellationToken ct) => db.AccountSessions
        .Where(s => s.UserId == id && s.FamilyId == family && s.RevokedAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, Now), ct);

    /// <summary>Ends the tab's sign-in. Returns true when the browser should delete its cookie.</summary>
    public async Task<bool> SignOutAsync(string? refresh, string? bearer, CancellationToken ct)
    {
        var token = await tokens.ReadForLogoutAsync(bearer).ConfigureAwait(false);
        var cookie = await FindSessionAsync(refresh, ct).ConfigureAwait(false);
        if (token is { } tab)
        {
            await RevokeAsync(tab.UserId, tab.FamilyId, ct).ConfigureAwait(false);
            if (cookie is null || cookie.UserId != tab.UserId)
                return false;
            if (cookie.FamilyId == tab.FamilyId)
                return true;
        }

        // With no readable bearer the cookie alone still signs out an older client.
        if (cookie is not null)
            await RevokeAsync(cookie.UserId, cookie.FamilyId, ct).ConfigureAwait(false);
        return refresh is not null;
    }

    public async Task RevokeAllAsync(Guid id, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        user.TokenVersion++;
        await db.AccountSessions.Where(s => s.UserId == id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, Now), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (transaction is not null)
            await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}

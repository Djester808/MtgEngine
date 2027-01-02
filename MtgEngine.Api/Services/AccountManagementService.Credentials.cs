using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

public sealed partial class AccountManagementService
{
    private static readonly TimeSpan CodeCooldown = TimeSpan.FromMinutes(1);

    /// <summary>How long a request waits for its turn behind another send.</summary>
    private static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(3);

    /// <summary>One send at a time per account and purpose, so two presses cannot both mail a code.</summary>
    private static readonly ConcurrentDictionary<(Guid User, string Purpose), SemaphoreSlim> CodeLocks = new();

    /// <summary>
    /// Sends a fresh code unless one went out within <see cref="CodeCooldown"/>; true when it sent.
    /// A code is stored only once its mail went out: a failed send starts no wait and leaves an
    /// older code valid.
    /// </summary>
    /// <exception cref="MailDeliveryException">The mail could not be sent, or another send took too long; nothing was stored.</exception>
    private async Task<bool> IssueCodeAsync(User user, string purpose, CancellationToken ct)
    {
        var gate = CodeLocks.GetOrAdd((user.Id, purpose), _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TurnWait, ct).ConfigureAwait(false))
        {
            var failure = new MailDeliveryException("another send is still running");
            logger.LogWarning("{Failure} Account {UserId}, {Purpose}.", failure.Message, user.Id, purpose);
            throw failure;
        }
        try
        {
            var recent = await db.AccountCodes.AnyAsync(c => c.UserId == user.Id && c.Purpose == purpose && c.CreatedAt > Now - CodeCooldown, ct).ConfigureAwait(false);
            if (recent)
                return false;
            var address = user.Email;
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            // From here on a caller who goes away stops nothing: the mail may be out already, and
            // it has to be counted. The sender has its own time limit.
            await email.SendAsync(address, purpose == "verify" ? "Verify your Compleat email" : "Reset your Compleat password",
                $"Your Compleat code is {code}. It expires in 10 minutes. If you did not request this, ignore this message.", CancellationToken.None).ConfigureAwait(false);
            return await StoreCodeAsync(user.Id, address, purpose, code).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    /// <summary>Makes a mailed code the only valid one; false when the address changed while the mail was sent.</summary>
    private async Task<bool> StoreCodeAsync(Guid id, string address, string purpose, string code)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        // A code mailed to the old address must never confirm the new one.
        if (!await db.Users.AnyAsync(u => u.Id == id && u.Email == address, CancellationToken.None).ConfigureAwait(false))
            return false;
        await db.AccountCodes.Where(c => c.UserId == id && c.Purpose == purpose && c.UsedAt == null)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.UsedAt, Now), CancellationToken.None).ConfigureAwait(false);
        db.AccountCodes.Add(new AccountCode
        {
            UserId = id,
            Purpose = purpose,
            Hash = Hash($"{id}:{purpose}:{code}"),
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(10),
        });
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Sends a code for something that already happened or must not tell who has an account. A mail
    /// that fails is not the caller's error then: it is logged already, and the next request tries again.
    /// </summary>
    private async Task TryIssueCodeAsync(User user, string purpose, CancellationToken ct)
    {
        try
        { await IssueCodeAsync(user, purpose, ct).ConfigureAwait(false); }
        catch (MailDeliveryException) { }
    }

    private async Task<bool> RedeemCodeAsync(Guid id, string purpose, string code, CancellationToken ct)
    {
        var live = await db.AccountCodes.AsNoTracking().Where(c => c.UserId == id && c.Purpose == purpose && c.UsedAt == null && c.ExpiresAt > Now && c.Attempts < 5)
            .OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (live is null)
            return false;
        var correct = CryptographicOperations.FixedTimeEquals(Convert.FromHexString(live.Hash), Convert.FromHexString(Hash($"{id}:{purpose}:{code}")));
        var changed = await db.AccountCodes.Where(c => c.Id == live.Id && c.UsedAt == null && c.Attempts == live.Attempts)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.Attempts, live.Attempts + 1)
                .SetProperty(x => x.UsedAt, correct || live.Attempts >= 4 ? Now : (DateTime?)null), ct).ConfigureAwait(false);
        return correct && changed == 1;
    }

    public async Task<EmailVerificationResend> ResendAsync(Guid id, CancellationToken ct)
    {
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        if (user.EmailVerifiedAt.HasValue)
            return new(false, 0);
        var sent = await IssueCodeAsync(user, "verify", ct).ConfigureAwait(false);
        var last = await db.AccountCodes.Where(c => c.UserId == id && c.Purpose == "verify")
            .MaxAsync(c => (DateTime?)c.CreatedAt, ct).ConfigureAwait(false);
        var wait = last is { } at ? at + CodeCooldown - Now : TimeSpan.Zero;
        return new(sent, Math.Max(0, (int)Math.Ceiling(wait.TotalSeconds)));
    }

    public async Task VerifyAsync(Guid id, string code, CancellationToken ct)
    {
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        if (user.EmailVerifiedAt.HasValue)
            return;
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var valid = await RedeemCodeAsync(id, "verify", code, ct).ConfigureAwait(false);
        if (valid)
        { user.EmailVerifiedAt = Now; await db.SaveChangesAsync(ct).ConfigureAwait(false); }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (!valid)
            throw new InvalidRequestException("That code is incorrect or expired. Request a new code.");
    }

    public async Task ForgotAsync(string address, CancellationToken ct)
    {
        var normalized = NormalizeEmail(address);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == normalized, ct).ConfigureAwait(false);
        if (user is not null)
            await TryIssueCodeAsync(user, "reset", ct).ConfigureAwait(false);
    }

    /// <summary>Resets the password and reports whether the browser holds this account's cookie.</summary>
    public async Task<bool> ResetAsync(ResetAccountPasswordRequest request, string? refresh, CancellationToken ct)
    {
        var normalized = NormalizeEmail(request.Email);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == normalized, ct).ConfigureAwait(false);
        if (user is null)
            throw new InvalidRequestException("That code is incorrect or expired. Request a new code.");
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var valid = await RedeemCodeAsync(user.Id, "reset", request.Code, ct).ConfigureAwait(false);
        // mutation-gate equivalent `true`: a valid code assigns it again, an invalid one throws before the return.
        var clearCookie = false;
        if (valid)
        {
            var cookie = await FindSessionAsync(refresh, ct).ConfigureAwait(false);
            clearCookie = cookie?.UserId == user.Id;
            user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
            await RevokeAllAsync(user.Id, ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        if (!valid)
            throw new InvalidRequestException("That code is incorrect or expired. Request a new code.");
        return clearCookie;
    }

    public async Task ChangePasswordAsync(Guid id, ChangeAccountPasswordRequest request, CancellationToken ct)
    {
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        if (!PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash))
            throw new InvalidRequestException("Current password is incorrect.");
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        await RevokeAllAsync(id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task ChangeEmailAsync(Guid id, ChangeAccountEmailRequest request, CancellationToken ct)
    {
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        if (!PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash))
            throw new InvalidRequestException("Current password is incorrect.");
        var address = NormalizeEmail(request.Email);
        if (await db.Users.AnyAsync(u => u.Id != id && u.Email == address, ct).ConfigureAwait(false))
            throw new InvalidResourceStateException("That email address is already in use.");
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        user.Email = address;
        user.EmailVerifiedAt = null;
        await db.AccountCodes.Where(c => c.UserId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await RevokeAllAsync(id, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        await TryIssueCodeAsync(user, "verify", ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, string password, CancellationToken ct)
    {
        var user = await LoadAsync(id, ct).ConfigureAwait(false);
        if (!PasswordHasher.Verify(password, user.PasswordHash))
            throw new InvalidRequestException("Current password is incorrect.");
        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var owner = id.ToString();
        // Unfiltered: collections the owner deleted are only hidden until the purge, and they go too (#27).
        var collections = db.Collections.IgnoreQueryFilters().Where(c => c.UserId == owner).Select(c => c.Id);
        var posts = db.ForumPosts.IgnoreQueryFilters().Where(p => p.AuthorId == owner || collections.Contains(p.DeckId)).Select(p => p.Id);
        await DeleteSafetyRowsAsync(owner, posts, ct).ConfigureAwait(false);
        await db.ForumComments.IgnoreQueryFilters().Where(c => c.AuthorId == owner || posts.Contains(c.ForumPostId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.ForumPosts.IgnoreQueryFilters().Where(p => p.AuthorId == owner || collections.Contains(p.DeckId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CollectionCards.IgnoreQueryFilters().Where(c => collections.Contains(c.CollectionId)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.StorageLocations.Where(l => l.UserId == owner).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Collections.IgnoreQueryFilters().Where(c => c.UserId == owner).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.DeckFolders.Where(f => f.UserId == owner).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.UserAvatars.Where(a => a.UserId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.AccountCodes.Where(c => c.UserId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CollectionUndos.Where(u => u.UserId == owner).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.CollectionCardEvents.Where(e => e.UserId == owner).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        user.Email = $"{id:N}@deleted.invalid";
        user.Username = $"deleted_{id:N}";
        user.PasswordHash = "DELETED";
        user.DisplayName = null;
        user.Tagline = null;
        user.Bio = null;
        user.FavoriteCommanderOracleId = null;
        user.FavoriteFormat = null;
        user.PreferencesJson = null;
        user.AvatarUpdatedAt = null;
        user.DeletedAt = Now;
        user.TokenVersion++;
        await db.AccountSessions.Where(s => s.UserId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.LifeSeatTokens.Where(s => s.UserId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The report, hide and block rows that name the account or its forum contributions
    /// (MtgEngine#139), in every direction. Runs before the posts and comments go, while their
    /// ids can still be read. The moderation log stays: it is the record of what was decided.
    /// </summary>
    private async Task DeleteSafetyRowsAsync(string owner, IQueryable<Guid> posts, CancellationToken ct)
    {
        var postIds = await posts.ToListAsync(ct).ConfigureAwait(false);
        var commentIds = await db.ForumComments.IgnoreQueryFilters()
            .Where(c => c.AuthorId == owner || postIds.Contains(c.ForumPostId))
            .Select(c => c.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var postTargets = postIds.Select(id => id.ToString()).ToList();
        var commentTargets = commentIds.Select(id => id.ToString()).ToList();

        await db.ContentReports.Where(r => r.ReporterId == owner
                || (r.Kind == ContentKind.Profile && r.TargetId == owner)
                || (r.Kind == ContentKind.Post && postTargets.Contains(r.TargetId))
                || (r.Kind == ContentKind.Comment && commentTargets.Contains(r.TargetId)))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.HiddenContents.Where(h => h.UserId == owner
                || (h.Kind == ContentKind.Post && postIds.Contains(h.TargetId))
                || (h.Kind == ContentKind.Comment && commentIds.Contains(h.TargetId)))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.UserBlocks.Where(b => b.BlockerId == owner || b.BlockedId == owner)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}

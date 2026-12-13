namespace MtgEngine.Domain.Models;

/// <summary>
/// One player's sign-in at one life-counter seat: the server half of a seat token.
/// </summary>
/// <remarks>
/// A seat token proves exactly one thing — that this player agreed to have the game at this
/// table counted on their record — so it is not an account session: it carries no refresh,
/// sets no cookie, and every other endpoint refuses it. This row exists so the proof can be
/// spent. <see cref="Id"/> is the token's <c>jti</c>; filing a game stamps
/// <see cref="RevokedAt"/>, and so does the seat signing out.
/// </remarks>
public sealed class LifeSeatToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

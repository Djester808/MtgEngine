using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[ApiController, Route("api/auth"), EnableRateLimiting(RateLimitPolicies.Auth)]
public sealed class AuthController(AccountManagementService accounts, ILifeMatchService matches) : ControllerBase
{
    private const string CookieName = "compleat_refresh";
    [AllowAnonymous, HttpPost("register")]
    public async Task<ActionResult<AuthTokenResponse>> Register(RegisterRequest request, CancellationToken ct)
    {
        var result = await accounts.RegisterAsync(request, Device(), ct).ConfigureAwait(false);
        SetRefresh(Response, result);
        return Ok(result.Response);
    }
    [AllowAnonymous, HttpPost("login")]
    public async Task<ActionResult<AuthTokenResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        var result = await accounts.LoginAsync(request, Device(), ct).ConfigureAwait(false);
        SetRefresh(Response, result, request.RememberMe);
        return Ok(result.Response);
    }
    /// <summary>Signs a player in at one life-counter seat.</summary>
    /// <remarks>
    /// Sets no cookie and opens no session: the device belongs to somebody else, and its own
    /// refresh cookie must survive every seat at the table signing in. The token can file one
    /// game and nothing else (see <c>LIFE_COUNTER_FEATURE.md</c>).
    /// Rate-limited apart from login (<see cref="RateLimitPolicies.SeatAuth"/>), so a table of
    /// seat sign-ins cannot lock the device's owner out of their own.
    /// </remarks>
    [AllowAnonymous, HttpPost("seat-token"), EnableRateLimiting(RateLimitPolicies.SeatAuth)]
    public async Task<ActionResult<SeatTokenResponse>> SeatToken(SeatTokenRequest request, CancellationToken ct) =>
        Ok(await matches.SignInSeatAsync(request, ct).ConfigureAwait(false));
    /// <summary>A seat signing out. Holding the token is the authority; always 204.</summary>
    [AllowAnonymous, HttpPost("seat-token/revoke"), EnableRateLimiting(RateLimitPolicies.SeatAuth)]
    public async Task<IActionResult> RevokeSeatToken(RevokeSeatTokenRequest request, CancellationToken ct)
    {
        await matches.SignOutSeatAsync(request.Token, ct).ConfigureAwait(false);
        return NoContent();
    }
    [AllowAnonymous, HttpPost("refresh")]
    public async Task<ActionResult<AuthTokenResponse>> Refresh(RefreshSessionRequest request, CancellationToken ct)
    {
        var cookie = Request.Cookies[CookieName];
        // A refused cookie is left alone: this answer can arrive after another account has signed
        // in, and a deletion would take that account's new cookie. A dead one only fails again.
        var result = await accounts.RefreshAsync(cookie, request.ExpectedAccountId, ct).ConfigureAwait(false);
        SetRefresh(Response, result, request.RememberMe);
        return Ok(result.Response);
    }
    [AllowAnonymous, HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var bearer = AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header)
            && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter : null;
        if (await accounts.SignOutAsync(Request.Cookies[CookieName], bearer, ct).ConfigureAwait(false))
            ClearRefresh(Response);
        return NoContent();
    }
    [AllowAnonymous, HttpPost("password/forgot")]
    public async Task<IActionResult> Forgot(ForgotAccountPasswordRequest request, CancellationToken ct)
    {
        await accounts.ForgotAsync(request.Email, ct).ConfigureAwait(false);
        return NoContent();
    }
    [AllowAnonymous, HttpPost("password/reset")]
    public async Task<IActionResult> Reset(ResetAccountPasswordRequest request, CancellationToken ct)
    {
        if (await accounts.ResetAsync(request, Request.Cookies[CookieName], ct).ConfigureAwait(false))
            ClearRefresh(Response);
        return NoContent();
    }
    private string Device() => Request.Headers.UserAgent.ToString();
    private static void SetRefresh(HttpResponse response, AccountSignIn result, bool rememberMe = true) => response.Cookies.Append(CookieName, result.RefreshToken,
        new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/api/auth", Expires = rememberMe ? result.RefreshExpiresAt : null });
    private static void ClearRefresh(HttpResponse response) => response.Cookies.Delete(CookieName,
        new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/api/auth" });
}

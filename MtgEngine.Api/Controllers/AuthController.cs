using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[ApiController, Route("api/auth"), EnableRateLimiting(RateLimitPolicies.Auth)]
public sealed class AuthController(AccountManagementService accounts) : ControllerBase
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

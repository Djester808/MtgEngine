using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Two tabs share the browser's cookie jar but keep their own access tokens. The second
/// client can replay a saved cookie or send a bearer alone, without disturbing the jar.
/// </summary>
public sealed class AccountCookieEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly Mailbox _mail = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _browser;
    private readonly HttpClient _bare;

    public AccountCookieEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAccountEmailSender>(_mail)));
        var origin = new Uri("https://localhost");
        _browser = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = origin, HandleCookies = true });
        _bare = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = origin, HandleCookies = false });
    }

    private sealed record SignIn(string Token, string Cookie, Guid Id);

    private async Task<SignIn> RegisterAsync(string username)
    {
        var response = await _browser.PostAsJsonAsync("/api/auth/register", new
        {
            username,
            email = $"{username}@example.test",
            password = ApiFactory.Password,
            acceptedTerms = true,
        });
        return await ReadSignInAsync(response);
    }

    private async Task<SignIn> LoginAsync(string username)
    {
        var response = await _browser.PostAsJsonAsync("/api/auth/login", new { username, password = ApiFactory.Password });
        return await ReadSignInAsync(response);
    }

    private async Task<SignIn> ReadSignInAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = ApiFactory.RefreshCookie(response);
        Assert.NotNull(cookie);
        var token = (await response.Content.ReadFromJsonAsync<AuthTokenResponse>())!.Token;
        var account = await _browser.SendAsync(ApiFactory.Get("/api/account", token));
        Assert.Equal(HttpStatusCode.OK, account.StatusCode);
        return new(token, cookie, (await account.Content.ReadFromJsonAsync<AccountDetails>())!.Id);
    }

    private async Task AssertRefreshAsync(string username, object body)
    {
        var response = await _browser.PostAsJsonAsync("/api/auth/refresh", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var signedIn = (await response.Content.ReadFromJsonAsync<AuthTokenResponse>())!;
        Assert.Equal(username, signedIn.Username);
        var account = await _browser.SendAsync(ApiFactory.Get("/api/account", signedIn.Token));
        Assert.Equal(HttpStatusCode.OK, account.StatusCode);
        Assert.Equal(username, (await account.Content.ReadFromJsonAsync<AccountDetails>())!.Username);
    }

    private static void AssertDeleted(HttpResponseMessage response)
    {
        Assert.Equal("compleat_refresh=", ApiFactory.RefreshCookie(response));
        var header = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("path=/api/auth", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=Thu, 01 Jan 1970", header, StringComparison.OrdinalIgnoreCase);
    }

    private async Task AssertEndedAsync(SignIn signIn)
    {
        var account = await _bare.SendAsync(ApiFactory.Get("/api/account", signIn.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, account.StatusCode);
        var refresh = await _bare.SendAsync(ApiFactory.Post("/api/auth/refresh", new { }, cookie: signIn.Cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        // A refused refresh writes no cookie: its answer can arrive after another sign-in.
        Assert.Null(ApiFactory.RefreshCookie(refresh));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_ends_only_Anns_sign_in_when_Bob_owns_the_cookie(bool expired)
    {
        var ann = await RegisterAsync("ann");
        await RegisterAsync("bob");
        var token = expired ? ExpiredToken(ann) : ann.Token;

        var logout = await _browser.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, token));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(logout));
        await AssertRefreshAsync("bob", new { });
        await AssertEndedAsync(ann);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_deletes_Anns_own_cookie_and_ends_both_of_her_named_sign_ins(bool secondSignIn)
    {
        var ann = await RegisterAsync("ann");
        var other = secondSignIn ? await LoginAsync("ann") : null;

        var logout = await _browser.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, ann.Token));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertDeleted(logout);
        await AssertEndedAsync(ann);
        if (other is not null)
            await AssertEndedAsync(other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_readable_bearer_logout_uses_the_cookie(bool forged)
    {
        var ann = await RegisterAsync("ann");
        var bob = await RegisterAsync("bob");
        var bearer = forged ? ExpiredToken(ann, key: 'x') : null;

        var logout = await _browser.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, bearer));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        AssertDeleted(logout);
        Assert.Equal(HttpStatusCode.OK, (await _bare.SendAsync(ApiFactory.Get("/api/account", ann.Token))).StatusCode);
        await AssertEndedAsync(bob);
    }

    [Fact]
    public async Task Expired_access_can_only_end_its_own_sign_in_even_without_a_cookie()
    {
        var ann = await RegisterAsync("ann");
        var expired = ExpiredToken(ann);
        await LoginAsync("ann");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _bare.SendAsync(ApiFactory.Get("/api/account", expired))).StatusCode);

        var logout = await _bare.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, expired));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        await AssertEndedAsync(ann);
        Assert.Null(ApiFactory.RefreshCookie(logout));
        await AssertRefreshAsync("ann", new { });
    }

    [Theory]
    [InlineData('x', TokenService.AccessAudience, null)]
    [InlineData('k', TokenService.SeatAudience, null)]
    [InlineData('k', TokenService.AccessAudience, "foreign")]
    public async Task Invalid_bearer_alone_neither_ends_a_session_nor_deletes_a_cookie(char key, string audience, string? issuer)
    {
        var ann = await RegisterAsync("ann");
        var invalid = ExpiredToken(ann, key, audience, issuer);

        var logout = await _bare.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, invalid));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _bare.SendAsync(ApiFactory.Get("/api/account", ann.Token))).StatusCode);
        await AssertRefreshAsync("ann", new { });
        Assert.Null(ApiFactory.RefreshCookie(logout));
    }

    [Fact]
    public async Task A_bearer_that_is_not_valid_yet_ends_nothing()
    {
        var ann = await RegisterAsync("ann");
        var early = ExpiredToken(ann, startsInMinutes: 15);

        var logout = await _bare.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, early));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(logout));
        await AssertRefreshAsync("ann", new { });
    }

    // Keep the login's real account and family claims. Only the clock and the specified
    // validation input differ. ApiFactory signs with 64 'k' characters.
    private static string ExpiredToken(SignIn signIn, char key = 'k', string audience = TokenService.AccessAudience, string? issuer = null, int startsInMinutes = -30)
    {
        var handler = new JwtSecurityTokenHandler();
        var claims = handler.ReadJwtToken(signIn.Token).Claims.Where(c => c.Type is "nameid" or "session" or "ver" or "unique_name");
        var now = DateTime.UtcNow;
        return handler.WriteToken(new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: now.AddMinutes(startsInMinutes),
            expires: now.AddMinutes(startsInMinutes + 15),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string(key, 64))), SecurityAlgorithms.HmacSha256)));
    }

    [Fact]
    public async Task A_mismatched_refresh_leaves_the_same_cookie_usable_with_and_without_the_expected_id()
    {
        var ann = await RegisterAsync("ann");
        var bob = await RegisterAsync("bob");

        var conflict = await _browser.PostAsJsonAsync("/api/auth/refresh", new { expectedAccountId = ann.Id });

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("Another account is signed in in this browser.", (await conflict.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        Assert.Null(ApiFactory.RefreshCookie(conflict));
        await AssertRefreshAsync("bob", new { rememberMe = true });
        await AssertRefreshAsync("bob", new { expectedAccountId = bob.Id });
    }

    [Fact]
    public async Task A_malformed_expected_id_is_rejected_without_consuming_the_cookie()
    {
        await RegisterAsync("bob");

        var response = await _browser.PostAsJsonAsync("/api/auth/refresh", new { expectedAccountId = "not-a-guid" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(response));
        await AssertRefreshAsync("bob", new { });
    }

    // Ann's tab sends the cookie Bob's tab has just renewed. That is a wrong account, not a theft.
    [Fact]
    public async Task Another_accounts_tab_sending_a_just_renewed_cookie_does_not_end_that_sign_in()
    {
        var ann = await RegisterAsync("ann");
        var bob = await RegisterAsync("bob");
        await AssertRefreshAsync("bob", new { });

        var late = await _bare.SendAsync(ApiFactory.Post("/api/auth/refresh", new { expectedAccountId = ann.Id }, cookie: bob.Cookie));

        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("Another account is signed in in this browser.", (await late.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        Assert.Null(ApiFactory.RefreshCookie(late));
        await AssertRefreshAsync("bob", new { });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replay_without_an_id_or_with_the_owners_id_ends_the_family(bool named)
    {
        var bob = await RegisterAsync("bob");
        await AssertRefreshAsync("bob", new { });
        object body = named ? new { expectedAccountId = bob.Id } : new { };

        var replay = await _bare.SendAsync(ApiFactory.Post("/api/auth/refresh", body, cookie: bob.Cookie));

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("That session was reused. Sign in again.", (await replay.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        Assert.Null(ApiFactory.RefreshCookie(replay));
        var next = await _browser.PostAsJsonAsync("/api/auth/refresh", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, next.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(next));
    }

    [Fact]
    public async Task A_refused_refresh_leaves_the_cookie_alone()
    {
        var response = await _bare.SendAsync(ApiFactory.Post("/api/auth/refresh", new { }, cookie: "compleat_refresh=invalid"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Sign in again to continue.", (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail);
        Assert.Null(ApiFactory.RefreshCookie(response));
    }

    [Theory]
    [InlineData("username")]
    [InlineData("password")]
    [InlineData("email")]
    [InlineData("sign-out-all")]
    [InlineData("delete")]
    public async Task Account_changes_end_Anns_session_without_touching_Bobs_cookie(string action)
    {
        var ann = await RegisterAsync("ann");
        await RegisterAsync("bob");
        using var request = AccountChange(action, ann.Token);

        var response = await _browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(response));
        await AssertRefreshAsync("bob", new { });
        await AssertEndedAsync(ann);
    }

    // The client follows each of these with a logout that still carries the old access token.
    [Theory]
    [InlineData("username", true)]
    [InlineData("password", true)]
    [InlineData("email", true)]
    [InlineData("sign-out-all", true)]
    [InlineData("username", false)]
    [InlineData("password", false)]
    [InlineData("email", false)]
    [InlineData("sign-out-all", false)]
    public async Task Logout_after_an_account_change_deletes_only_that_accounts_dead_cookie(string action, bool ownCookie)
    {
        var ann = await RegisterAsync("ann");
        if (!ownCookie)
            await RegisterAsync("bob");
        using var request = AccountChange(action, ann.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await _browser.SendAsync(request)).StatusCode);

        var logout = await _browser.SendAsync(ApiFactory.Post("/api/auth/logout", new { }, ann.Token));

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        if (ownCookie)
            AssertDeleted(logout);
        else
        {
            Assert.Null(ApiFactory.RefreshCookie(logout));
            await AssertRefreshAsync("bob", new { });
        }
    }

    private static HttpRequestMessage AccountChange(string action, string token)
    {
        const string currentPassword = ApiFactory.Password;
        var request = action switch
        {
            "username" => ApiFactory.Post("/api/account/username", new { username = "annie", currentPassword }, token),
            "password" => ApiFactory.Post("/api/account/password", new { currentPassword, newPassword = "NewPassword!123" }, token),
            "email" => ApiFactory.Post("/api/account/email", new { currentPassword, email = "new@example.test" }, token),
            "sign-out-all" => ApiFactory.Post("/api/account/sign-out-all", new { }, token),
            "delete" => ApiFactory.Post("/api/account", new { password = currentPassword }, token),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        request.Method = action switch
        {
            "delete" => HttpMethod.Delete,
            "sign-out-all" => HttpMethod.Post,
            _ => HttpMethod.Put,
        };
        return request;
    }

    [Fact]
    public async Task Keeping_the_same_username_preserves_the_callers_refresh_cookie()
    {
        var ann = await RegisterAsync("ann");
        using var request = ApiFactory.Post("/api/account/username", new { username = "ann", currentPassword = ApiFactory.Password }, ann.Token);
        request.Method = HttpMethod.Put;

        var response = await _browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(ApiFactory.RefreshCookie(response));
        await AssertRefreshAsync("ann", new { });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Password_reset_deletes_only_the_reset_accounts_cookie(bool ownCookie)
    {
        var ann = await RegisterAsync("ann");
        if (!ownCookie)
            await RegisterAsync("bob");
        const string email = "ann@example.test";
        var forgot = await _browser.PostAsJsonAsync("/api/auth/password/forgot", new { email });
        Assert.Equal(HttpStatusCode.NoContent, forgot.StatusCode);

        var reset = await _browser.PostAsJsonAsync("/api/auth/password/reset", new { email, code = _mail.Code, newPassword = "NewPassword!123" });

        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        if (ownCookie)
            AssertDeleted(reset);
        else
        {
            Assert.Null(ApiFactory.RefreshCookie(reset));
            await AssertRefreshAsync("bob", new { });
        }
        await AssertEndedAsync(ann);
    }

    private sealed class Mailbox : IAccountEmailSender
    {
        public string Code { get; private set; } = "";

        public Task SendAsync(string address, string subject, string body, CancellationToken ct)
        {
            Code = Regex.Match(body, "[0-9]{6}", RegexOptions.None, TimeSpan.FromSeconds(1)).Value;
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        _browser.Dispose();
        _bare.Dispose();
        _host.Dispose();
        _api.Dispose();
    }
}

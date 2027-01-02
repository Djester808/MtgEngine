using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Email verification through the real pipeline: registration sends a code, resend reports
/// its cooldown, a wrong code is a safe 400 and the right one flips the account's status.
/// </summary>
/// <remarks>
/// The mail sender is replaced by a captured mailbox, so no message leaves the test.
/// </remarks>
public sealed class EmailVerificationEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly Mailbox _mail = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public EmailVerificationEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IAccountEmailSender>(_mail)));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    private sealed record TokenBody(string Token, string Username);
    private sealed record ResendBody(bool Sent, int RetryAfterSeconds);
    private sealed record AccountBody(string Email, bool EmailVerified);

    private async Task<string> RegisterAsync()
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/register", new
        {
            username = "Nissa",
            email = "nissa@example.test",
            password = ApiFactory.Password,
            acceptedTerms = true,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<AccountBody> AccountAsync(string token) =>
        (await (await _http.SendAsync(ApiFactory.Get("/api/account", token))).Content.ReadFromJsonAsync<AccountBody>())!;

    [Fact]
    public async Task Registration_sends_a_code_and_resend_inside_the_cooldown_reports_the_wait()
    {
        var token = await RegisterAsync();
        Assert.Equal(["nissa@example.test"], _mail.Addresses);
        Assert.False((await AccountAsync(token)).EmailVerified);

        var response = await _http.SendAsync(ApiFactory.Post("/api/account/verify-email/resend", new { }, token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<ResendBody>())!;
        Assert.False(body.Sent);
        Assert.InRange(body.RetryAfterSeconds, 1, 60);
        Assert.Single(_mail.Addresses);
    }

    [Fact]
    public async Task A_wrong_code_is_a_safe_400_and_the_right_code_verifies_the_account()
    {
        var token = await RegisterAsync();
        var wrong = _mail.Code == "000000" ? "111111" : "000000";

        var refused = await _http.SendAsync(ApiFactory.Post("/api/account/verify-email", new { code = wrong }, token));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using (var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()))
            Assert.Equal("That code is incorrect or expired. Request a new code.", problem.RootElement.GetProperty("detail").GetString());
        Assert.False((await AccountAsync(token)).EmailVerified);

        var accepted = await _http.SendAsync(ApiFactory.Post("/api/account/verify-email", new { code = _mail.Code }, token));

        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.True((await AccountAsync(token)).EmailVerified);
    }

    [Fact]
    public async Task Resend_needs_a_signed_in_account()
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/account/verify-email/resend", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_mail.Addresses);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    internal sealed class Mailbox : IAccountEmailSender
    {
        private readonly List<string> _addresses = [];
        public IReadOnlyList<string> Addresses => _addresses;
        public string Code { get; private set; } = "";

        public Task SendAsync(string address, string subject, string body, CancellationToken ct)
        {
            _addresses.Add(address);
            Code = Regex.Match(body, "[0-9]{6}", RegexOptions.None, TimeSpan.FromSeconds(1)).Value;
            return Task.CompletedTask;
        }
    }
}

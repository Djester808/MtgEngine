using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Signing a player in at a life-counter seat, through the real pipeline.
/// </summary>
/// <remarks>
/// The device is shared and usually signed in as its owner. A seat sign-in must therefore
/// leave the owner's session exactly as it was — no cookie, no session row — and must hand
/// back something that can file a game and nothing else. These are pipeline claims (which
/// cookies a response sets, which tokens an endpoint refuses), so they are tested over HTTP.
/// </remarks>
public sealed class SeatTokenEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public SeatTokenEndpointTests() => _http = _api.Client();

    private sealed record TokenBody(string Token, string Username);

    private async Task<string> SeatTokenAsync(string username)
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<(string Token, string Cookie)> OwnerLoginAsync(string username)
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = ApiFactory.RefreshCookie(response);
        Assert.NotNull(cookie);
        return ((await response.Content.ReadFromJsonAsync<TokenBody>())!.Token, cookie);
    }

    private static object Game(params (string Name, string? Token, bool Won)[] seats) => Game(null, seats);

    private static object Game(Guid? clientMatchId, params (string Name, string? Token, bool Won)[] seats) => new
    {
        startingLife = 40,
        clientMatchId,
        seats = seats.Select((s, i) => new { seat = i, displayName = s.Name, token = s.Token, won = s.Won, finalLife = s.Won ? 12 : 0 }).ToArray(),
    };

    private static async Task<string?> DetailAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("detail", out var detail) ? detail.GetString() : null;
    }

    [Fact]
    public async Task Login_sets_the_refresh_cookie_which_is_why_a_seat_must_not_use_it()
    {
        // The path the counter used to take. Kept as a test because it is the reason the
        // seat endpoint exists: this cookie is the device's session, and overwriting it
        // made the owner's next silent refresh sign the app in as the seat's player.
        await _api.AddUserAsync("Owner");
        var (_, cookie) = await OwnerLoginAsync("owner");
        Assert.StartsWith("compleat_refresh=", cookie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_owner_can_log_in_while_the_seat_service_cannot_start()
    {
        await _api.AddUserAsync("Owner");
        using var broken = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddScoped<ILifeMatchService>(_ => throw new ConfigurationException("no seat service"))));
        using var http = broken.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

        var seat = await http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "owner", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, seat.StatusCode);

        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "owner", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task Seat_token_response_sets_no_cookie_and_creates_no_session()
    {
        var jace = await _api.AddUserAsync("Jace");

        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "jace", password = ApiFactory.Password }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal(0, await _api.WithDbAsync(db => db.AccountSessions.CountAsync(s => s.UserId == jace.Id)));
        var body = (await response.Content.ReadFromJsonAsync<TokenBody>())!;
        Assert.Equal("jace", body.Username);
        Assert.False(string.IsNullOrEmpty(body.Token));
    }

    [Fact]
    public async Task Seat_token_with_a_wrong_password_is_401_and_mints_nothing()
    {
        // The status alone also passes when the endpoint is missing or behind [Authorize]
        // (deny-by-default answers 401 too), so the claim is the service's own refusal: its
        // ProblemDetails, and no seat sign-in row written.
        await _api.AddUserAsync("Jace");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "jace", password = "wrong-password" }));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Invalid credentials.", await DetailAsync(response));
        Assert.Equal(0, await _api.WithDbAsync(db => db.LifeSeatTokens.CountAsync()));
    }

    [Theory]
    [InlineData("/api/collections")]
    [InlineData("/api/matches/me")]
    [InlineData("/api/account")]
    public async Task Seat_token_cannot_call_anything_but_filing(string path)
    {
        await _api.AddUserAsync("Jace");
        var seat = await SeatTokenAsync("jace");

        var response = await _http.SendAsync(ApiFactory.Get(path, seat));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Two_seat_sign_ins_leave_the_owner_cookie_and_session_unchanged()
    {
        var owner = await _api.AddUserAsync("Owner");
        await _api.AddUserAsync("Jace");
        await _api.AddUserAsync("Nissa");
        var (_, cookie) = await OwnerLoginAsync("owner");

        await SeatTokenAsync("jace");
        await SeatTokenAsync("nissa");

        // The owner's silent refresh, with the cookie the browser still holds.
        var refresh = await _http.SendAsync(ApiFactory.Post("/api/auth/refresh", new { rememberMe = true }, cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        Assert.Equal("owner", (await refresh.Content.ReadFromJsonAsync<TokenBody>())!.Username);

        var sessions = await _api.WithDbAsync(db => db.AccountSessions.Select(s => s.UserId).Distinct().ToListAsync());
        Assert.Equal([owner.Id], sessions);
    }

    [Fact]
    public async Task Filing_with_seat_tokens_works_and_spends_them()
    {
        await _api.AddUserAsync("Owner");
        await _api.AddUserAsync("Jace");
        await _api.AddUserAsync("Nissa");
        var (owner, _) = await OwnerLoginAsync("owner");
        var jace = await SeatTokenAsync("jace");
        var nissa = await SeatTokenAsync("nissa");

        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Jace", jace, true), ("Nissa", nissa, false)), owner));
        Assert.Equal(HttpStatusCode.OK, filed.StatusCode);

        // Filed once, the sign-ins are spent: the same tokens cannot file a second game.
        var again = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Jace", jace, true), ("Nissa", nissa, false)), owner));
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Contains("seat 1", await DetailAsync(again), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_table_with_no_app_session_files_on_its_seat_tokens_alone()
    {
        await _api.AddUserAsync("Jace");
        var jace = await SeatTokenAsync("jace");

        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Jace", jace, true), ("A guest", null, false))));

        Assert.Equal(HttpStatusCode.OK, filed.StatusCode);
    }

    [Fact]
    public async Task A_table_with_nobody_signed_in_anywhere_cannot_file()
    {
        // As above: the 401 must be the service finding nobody to file it, not the bearer
        // middleware refusing an anonymous request before the service ever ran.
        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("A", null, true), ("B", null, false))));
        Assert.Equal(HttpStatusCode.Unauthorized, filed.StatusCode);
        Assert.Equal(NobodyToFileIt, await DetailAsync(filed));
        Assert.Equal(0, await _api.WithDbAsync(db => db.LifeMatches.CountAsync()));
        Assert.Equal(0, await _api.WithDbAsync(db => db.LifeSeatTokens.CountAsync()));
    }

    private const string NobodyToFileIt = "Sign in, or sign a player in at a seat, to record a game.";

    [Fact]
    public async Task A_filed_game_id_sent_with_no_sign_in_is_401_and_reveals_nothing()
    {
        await _api.AddUserAsync("Jace");
        var id = Guid.NewGuid();
        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(id, ("Jace", await SeatTokenAsync("jace"), true), ("B", null, false))));
        Assert.Equal(HttpStatusCode.OK, filed.StatusCode);

        var probe = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(id, ("A", null, true), ("B", null, false))));

        Assert.Equal(HttpStatusCode.Unauthorized, probe.StatusCode);
        Assert.Equal(NobodyToFileIt, await DetailAsync(probe));
        var body = await probe.Content.ReadAsStringAsync();
        Assert.DoesNotContain("jace", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain((await _api.WithDbAsync(db => db.LifeMatches.SingleAsync())).Id.ToString(), body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_different_game_sent_with_a_used_id_is_409_and_the_first_is_kept()
    {
        await _api.AddUserAsync("Owner");
        var (owner, _) = await OwnerLoginAsync("owner");
        var id = Guid.NewGuid();
        var first = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(id, ("A", null, true), ("B", null, false)), owner));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(id, ("A", null, false), ("B", null, true)), owner));

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("This game id was already used for a different game. Start a new game to file it.", await DetailAsync(second));
        Assert.True(await _api.WithDbAsync(db => db.LifeMatchSeats.AnyAsync(s => s.DisplayName == "A" && s.Won)));
    }

    [Fact]
    public async Task An_app_access_token_is_not_a_seat_proof()
    {
        await _api.AddUserAsync("Owner");
        var (owner, _) = await OwnerLoginAsync("owner");

        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Owner", owner, true), ("A guest", null, false)), owner));

        Assert.Equal(HttpStatusCode.BadRequest, filed.StatusCode);
        Assert.Contains("seat 1", await DetailAsync(filed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_revoked_seat_token_is_refused_by_seat()
    {
        await _api.AddUserAsync("Jace");
        await _api.AddUserAsync("Nissa");
        var jace = await SeatTokenAsync("jace");
        var nissa = await SeatTokenAsync("nissa");

        var revoked = await _http.SendAsync(ApiFactory.Post("/api/auth/seat-token/revoke", new { token = nissa }));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Jace", jace, true), ("Nissa", nissa, false))));
        Assert.Equal(HttpStatusCode.BadRequest, filed.StatusCode);
        Assert.Contains("seat 2", await DetailAsync(filed), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_expired_owner_token_is_a_401_so_the_client_refreshes_rather_than_filing_anonymously()
    {
        await _api.AddUserAsync("Jace");
        var jace = await SeatTokenAsync("jace");

        var filed = await _http.SendAsync(ApiFactory.Post("/api/matches", Game(("Jace", jace, true), ("B", null, false)), "not.a.valid-token"));

        Assert.Equal(HttpStatusCode.Unauthorized, filed.StatusCode);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }
}

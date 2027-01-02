using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.RateLimiting;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Each rate-limit policy, through the real pipeline with a low configured limit.
/// </summary>
/// <remarks>
/// Limits use a one-hour window, so nothing replenishes mid-test and the <c>Retry-After</c>
/// a rejection carries is close to an hour: that is how these tests tell a wait read from the
/// limiter from a made-up one. Most requests are deliberately bad input (a 400, 401 or 404):
/// the limiter runs before the action, so a refused request still spends a permit, which is
/// what stops a caller probing an endpoint for free.
/// </remarks>
public sealed class RateLimitingTests
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private static ApiFactory Limited(string section, int permits, params (string Key, string Value)[] more) =>
        new([
            ($"RateLimiting:{section}:PermitLimit", permits.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ($"RateLimiting:{section}:Window", "01:00:00"),
            .. more,
        ]);

    private static async Task AssertTooManyRequestsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);

        var retryAfter = response.Headers.RetryAfter?.Delta;
        Assert.NotNull(retryAfter);
        Assert.InRange(retryAfter.Value, Window - TimeSpan.FromMinutes(5), Window);

        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(429, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Too many requests", body.RootElement.GetProperty("title").GetString());
        Assert.Equal(
            $"Too many requests. Try again in {(int)retryAfter.Value.TotalSeconds} seconds.",
            body.RootElement.GetProperty("detail").GetString());
    }

    private static async Task<string> SignInAsync(ApiFactory api, HttpClient http, string username)
    {
        await api.AddUserAsync(username);
        var response = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private static HttpRequestMessage Send(HttpMethod method, string path, string bearer, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private static HttpRequestMessage BadLogin(string username = "nobody") =>
        ApiFactory.Post("/api/auth/login", new { username, password = "wrong-password" });

    private static HttpRequestMessage BadSeatSignIn() =>
        ApiFactory.Post("/api/auth/seat-token", new { username = "nobody", password = "wrong-password" });

    [Fact]
    public async Task Auth_rejects_the_login_after_the_limit()
    {
        using var api = Limited("Auth", 2);
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadLogin())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadLogin())).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(BadLogin()));
    }

    [Fact]
    public async Task Seat_auth_rejects_the_seat_sign_in_after_the_limit()
    {
        using var api = Limited("SeatAuth", 2);
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadSeatSignIn())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(ApiFactory.Post("/api/auth/seat-token/revoke", new { token = "not-a-token" }))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(BadSeatSignIn()));
    }

    [Fact]
    public async Task Filing_a_game_anonymously_spends_seat_auth()
    {
        using var api = Limited("SeatAuth", 2);
        using var http = api.Client();
        var game = new
        {
            startingLife = 40,
            seats = new[]
            {
                new { seat = 0, displayName = "A", token = (string?)null, won = true, finalLife = 12 },
                new { seat = 1, displayName = "B", token = (string?)null, won = false, finalLife = 0 },
            },
        };

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadSeatSignIn())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(ApiFactory.Post("/api/matches", game))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(ApiFactory.Post("/api/matches", game)));
    }

    [Fact]
    public async Task Exhausting_seat_sign_ins_leaves_the_owner_able_to_log_in()
    {
        using var api = Limited("SeatAuth", 2);
        using var http = api.Client();
        await http.SendAsync(BadSeatSignIn());
        await http.SendAsync(BadSeatSignIn());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(BadSeatSignIn())).StatusCode);

        await SignInAsync(api, http, "Owner");
    }

    [Fact]
    public async Task Exhausting_logins_leaves_seat_sign_in_open()
    {
        using var api = Limited("Auth", 2);
        using var http = api.Client();
        await http.SendAsync(BadLogin());
        await http.SendAsync(BadLogin());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(BadLogin())).StatusCode);

        await api.AddUserAsync("Jace");
        var seat = await http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "jace", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, seat.StatusCode);
    }

    private static HttpRequestMessage SeatSignIn(string username, string password, string peer)
    {
        var request = ApiFactory.Post("/api/auth/seat-token", new { username, password });
        request.Headers.Add("X-Test-Peer", peer);
        return request;
    }

    [Fact]
    public async Task One_name_past_its_seat_limit_is_refused_from_every_address_even_with_the_right_password()
    {
        using var limited = Limited("SeatUsername", 2);
        using var api = limited.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, PeerFromHeader>()));
        using var http = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        await limited.AddUserAsync("Jace");
        await limited.AddUserAsync("Nissa");

        // The name is counted as the password check reads it: trimmed, in any case.
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(SeatSignIn("jace", "wrong-password", "203.0.113.1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(SeatSignIn(" JACE ", "wrong-password", "203.0.113.2"))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(SeatSignIn("Jace", ApiFactory.Password, "203.0.113.3")));
        Assert.Equal(0, await limited.WithDbAsync(db => db.LifeSeatTokens.CountAsync()));

        // Another player at the same table, and the same player's own login, are untouched.
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(SeatSignIn("nissa", ApiFactory.Password, "203.0.113.3"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }))).StatusCode);
    }

    [Fact]
    public async Task A_name_with_no_account_is_limited_like_one_that_has()
    {
        using var api = Limited("SeatUsername", 1);
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadSeatSignIn())).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(BadSeatSignIn()));
    }

    [Fact]
    public async Task A_seat_sign_in_refused_as_invalid_does_not_use_up_the_names_budget()
    {
        using var api = Limited("SeatUsername", 1);
        using var http = api.Client();
        await api.AddUserAsync("Jace");

        var invalid = await http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "jace", password = "" }));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var seat = await http.SendAsync(ApiFactory.Post("/api/auth/seat-token", new { username = "jace", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, seat.StatusCode);
    }

    [Fact]
    public async Task With_the_shipped_limits_the_11th_seat_sign_in_for_one_name_in_a_minute_is_rejected()
    {
        using var api = new ApiFactory();
        using var http = api.Client();

        for (var attempt = 0; attempt < 10; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadSeatSignIn())).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(BadSeatSignIn())).StatusCode);
    }

    [Fact]
    public async Task Ai_rejects_the_request_after_the_bucket_is_empty()
    {
        using var api = Limited("Ai", 2, ("RateLimiting:Ai:TokensPerWindow", "1"));
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        // An empty image is refused by the action before any model call, so no AI is spent.
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Send(HttpMethod.Post, "/api/vision/identify-card", token, new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Send(HttpMethod.Post, "/api/vision/identify-card", token, new { }))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(Send(HttpMethod.Post, "/api/vision/identify-card", token, new { })));
    }

    // No commander is named, so each browse is a 400 from validation after the limiter has
    // counted it: no card lookup, no network and no model call.
    private static HttpRequestMessage Browse(string token, string rank, int offset) =>
        Send(HttpMethod.Get, $"/api/cards/candidates?commanderOracleId=&rank={rank}&offset={offset}", token);

    [Fact]
    public async Task Relevance_paging_past_the_ai_burst_is_not_limited()
    {
        using var api = Limited("Ai", 2, ("RateLimiting:Ai:TokensPerWindow", "1"));
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        for (var page = 0; page < 6; page++)
            Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Browse(token, "relevance", page * 30))).StatusCode);

        // ...and those pages left the synergy bucket untouched.
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Browse(token, "synergy", 0))).StatusCode);
    }

    [Fact]
    public async Task Synergy_browsing_past_the_ai_limit_is_rejected()
    {
        using var api = Limited("Ai", 2, ("RateLimiting:Ai:TokensPerWindow", "1"));
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Browse(token, "synergy", 0))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Browse(token, "Synergy", 30))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(Browse(token, "SYNERGY", 60)));
    }

    [Fact]
    public async Task With_the_shipped_limits_the_21st_synergy_browse_in_a_minute_is_rejected()
    {
        using var api = new ApiFactory();
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        for (var page = 0; page < 20; page++)
            Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Browse(token, "synergy", page * 30))).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Browse(token, "synergy", 600))).StatusCode);
    }

    [Fact]
    public async Task Relevance_browsing_has_its_own_limit()
    {
        using var api = Limited("CollectionQuery", 2);
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        await http.SendAsync(Browse(token, "relevance", 0));
        await http.SendAsync(Browse(token, "relevance", 30));

        await AssertTooManyRequestsAsync(await http.SendAsync(Browse(token, "relevance", 60)));
    }

    [Fact]
    public async Task Public_read_rejects_the_anonymous_read_after_the_limit()
    {
        using var api = Limited("PublicRead", 2);
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(ApiFactory.Get("/api/users/nobody"))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(ApiFactory.Get("/api/rules/meta")));
    }

    [Fact]
    public async Task Csp_reports_have_their_own_limit_and_do_not_drain_public_read()
    {
        using var api = Limited("CspReport", 2, ("RateLimiting:PublicRead:PermitLimit", "1"), ("RateLimiting:PublicRead:Window", "01:00:00"));
        using var http = api.Client();
        HttpRequestMessage Report() => new(HttpMethod.Post, "/api/csp-reports")
        {
            Content = new StringContent("""{"csp-report":{"effective-directive":"img-src"}}""", System.Text.Encoding.UTF8, "application/csp-report"),
        };

        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(Report())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(Report())).StatusCode);
        await AssertTooManyRequestsAsync(await http.SendAsync(Report()));

        // Three reports spent, and the one anonymous read the bucket holds is still there.
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
    }

    [Fact]
    public async Task Import_rejects_the_import_after_the_limit()
    {
        using var api = Limited("Import", 2);
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", token, new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", token, new { }))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", token, new { })));
    }

    [Fact]
    public async Task A_file_import_counts_against_the_same_limit()
    {
        using var api = Limited("Import", 1);
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");

        using var first = Send(HttpMethod.Post, "/api/decks/import/file", token);
        first.Content = new MultipartFormDataContent { { new StringContent("x"), "other" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(first)).StatusCode);

        using var second = Send(HttpMethod.Post, "/api/decks/import/file", token);
        second.Content = new MultipartFormDataContent { { new StringContent("x"), "other" } };
        await AssertTooManyRequestsAsync(await http.SendAsync(second));
    }

    [Fact]
    public async Task A_user_who_spent_their_imports_does_not_spend_another_users()
    {
        using var api = Limited("Import", 1);
        using var http = api.Client();
        var jace = await SignInAsync(api, http, "Jace");
        var nissa = await SignInAsync(api, http, "Nissa");

        await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", jace, new { }));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", jace, new { }))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Send(HttpMethod.Post, "/api/decks/import", nissa, new { }))).StatusCode);
    }

    // A request each per-user policy counts and the action then refuses without touching the
    // model or the store, keyed by the policy it should land in.
    private static HttpRequestMessage PerUserRequest(string policy, string token) => policy switch
    {
        "ai" => Send(HttpMethod.Post, "/api/vision/identify-card", token, new { }),
        "forum-write" => Send(HttpMethod.Delete, $"/api/forum/{Guid.Empty}/comments/{Guid.Empty}", token),
        "collection-query" => Send(HttpMethod.Post, $"/api/collections/{Guid.Empty}/query", token, new { }),
        "candidate-browse:relevance" => Browse(token, "relevance", 0),
        "candidate-browse:synergy" => Browse(token, "synergy", 0),
        _ => throw new ArgumentOutOfRangeException(nameof(policy)),
    };

    // Every test request comes from the same address, so only a second signed-in user can tell
    // a per-user partition from a per-IP one.
    [Theory]
    [InlineData("Ai", "ai")]
    [InlineData("ForumWrite", "forum-write")]
    [InlineData("CollectionQuery", "collection-query")]
    [InlineData("CollectionQuery", "candidate-browse:relevance")]
    [InlineData("Ai", "candidate-browse:synergy")]
    public async Task One_user_past_a_per_user_limit_leaves_another_user_untouched(string section, string policy)
    {
        using var api = Limited(section, 1, ("RateLimiting:" + section + ":TokensPerWindow", "1"));
        using var http = api.Client();
        var jace = await SignInAsync(api, http, "Jace");
        var nissa = await SignInAsync(api, http, "Nissa");

        await http.SendAsync(PerUserRequest(policy, jace));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(PerUserRequest(policy, jace))).StatusCode);

        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await http.SendAsync(PerUserRequest(policy, nissa))).StatusCode);
    }

    // The test server has no peer address, so this gives each request the one its header names,
    // ahead of the rate limiter.
    private sealed class PeerFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, rest) =>
            {
                if (ctx.Request.Headers.TryGetValue("X-Test-Peer", out var peer))
                    ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                return rest(ctx);
            });
            next(app);
        };
    }

    [Fact]
    public async Task One_address_past_an_ip_limit_leaves_another_address_untouched()
    {
        using var limited = Limited("PublicRead", 1);
        using var api = limited.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, PeerFromHeader>()));
        using var http = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        static HttpRequestMessage From(string peer)
        {
            var request = ApiFactory.Get("/api/rules/meta");
            request.Headers.Add("X-Test-Peer", peer);
            return request;
        }

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(From("203.0.113.1"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(From("203.0.113.1"))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(From("203.0.113.2"))).StatusCode);
    }

    [Fact]
    public async Task Forum_write_rejects_the_write_after_the_limit()
    {
        using var api = Limited("ForumWrite", 2);
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");
        var path = $"/api/forum/{Guid.NewGuid()}/comments/{Guid.NewGuid()}";

        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Send(HttpMethod.Delete, path, token))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Send(HttpMethod.Delete, path, token))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(Send(HttpMethod.Delete, path, token)));
    }

    [Fact]
    public async Task Collection_query_and_export_share_one_limit()
    {
        using var api = Limited("CollectionQuery", 2);
        using var http = api.Client();
        var token = await SignInAsync(api, http, "Jace");
        var collection = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Send(HttpMethod.Post, $"/api/collections/{collection}/query", token, new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Send(HttpMethod.Get, $"/api/collections/{collection}/export", token))).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(Send(HttpMethod.Post, $"/api/collections/{collection}/query", token, new { })));
    }

    [Fact]
    public async Task The_global_limit_counts_every_request_from_one_address()
    {
        using var api = Limited("Global", 3);
        using var http = api.Client();

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(ApiFactory.Get("/api/users/nobody"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(BadLogin())).StatusCode);

        await AssertTooManyRequestsAsync(await http.SendAsync(ApiFactory.Get("/api/rules/meta")));
    }

    [Theory]
    [InlineData("RateLimiting:Import:PermitLimit", "0")]
    [InlineData("RateLimiting:Auth:Window", "00:00:00")]
    [InlineData("RateLimiting:SeatUsername:PermitLimit", "0")]
    [InlineData("RateLimiting:Ai:TokensPerWindow", "0")]
    [InlineData("RateLimiting:CollectionQuery:TokensPerWindow", "0")]
    public void A_limit_of_zero_stops_startup(string key, string value)
    {
        using var api = new ApiFactory((key, value));
        var error = Assert.ThrowsAny<Exception>(() => api.Client());
        Assert.Contains("Every RateLimiting limit needs a PermitLimit, Window and TokensPerWindow above zero.", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_policy_name_has_its_own_limit()
    {
        var limits = new RateLimitingOptions();
        var policies = typeof(RateLimitPolicies).GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

        var own = policies.Where(p => p != RateLimitPolicies.CandidateBrowse).ToArray();

        Assert.Equal(own.Length, own.Select(limits.For).Distinct().Count());
        Assert.DoesNotContain(limits.Global, policies.Select(limits.For));
        // A synergy browse waits like an AI call: its window is the AI one.
        Assert.Same(limits.Ai, limits.For(RateLimitPolicies.CandidateBrowse));
    }

    private sealed class RejectedLease(TimeSpan? retryAfter) : RateLimitLease
    {
        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => retryAfter is null ? [] : [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = retryAfter;
            return retryAfter is not null && metadataName == MetadataName.RetryAfter.Name;
        }
    }

    /// <summary>The rejection written for a lease directly, for waits no real limiter produces.</summary>
    private static async Task<(string RetryAfter, string? Detail)> RejectAsync(TimeSpan? leaseWait, string? policy)
    {
        using var services = new ServiceCollection().AddOptions().AddProblemDetails().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = new MemoryStream();
        http.SetEndpoint(new Endpoint(null, policy is null
            ? EndpointMetadataCollection.Empty
            : new EndpointMetadataCollection(new EnableRateLimitingAttribute(policy)), "test"));
        var limits = new RateLimitingOptions
        {
            Global = new() { PermitLimit = 1, Window = TimeSpan.FromSeconds(45) },
            Import = new() { PermitLimit = 1, Window = TimeSpan.FromSeconds(90) },
        };

        await RateLimitingServiceCollectionExtensions.WriteRejectionAsync(
            new OnRejectedContext { HttpContext = http, Lease = new RejectedLease(leaseWait) }, limits);

        Assert.Equal(StatusCodes.Status429TooManyRequests, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(http.Response.Body);
        return (http.Response.Headers.RetryAfter.ToString(), body.RootElement.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData(RateLimitPolicies.Import, "90")]
    [InlineData(null, "45")]
    public async Task Without_a_wait_from_the_limiter_retry_after_is_the_policy_window(string? policy, string expected)
    {
        var (retryAfter, detail) = await RejectAsync(null, policy);

        Assert.Equal(expected, retryAfter);
        Assert.Equal($"Too many requests. Try again in {expected} seconds.", detail);
    }

    [Fact]
    public async Task A_wait_under_a_second_is_one_second_not_zero()
    {
        var (retryAfter, detail) = await RejectAsync(TimeSpan.FromMilliseconds(200), RateLimitPolicies.Import);

        Assert.Equal("1", retryAfter);
        Assert.Equal("Too many requests. Try again in 1 second.", detail);
    }
}

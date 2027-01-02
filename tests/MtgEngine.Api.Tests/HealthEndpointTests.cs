using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Health;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>/health/live</c> and <c>/health/ready</c> through the real pipeline (#62). The test host has no
/// background workers, so its card data is always still loading.
/// </summary>
public sealed class HealthEndpointTests : IDisposable
{
    private const string Live = """{"status":"healthy"}""";

    // The bulk folder has no record of a refresh.
    private readonly string _dir = Directory.CreateTempSubdirectory("mtg-health-").FullName;
    private readonly ApiFactory _api;

    public HealthEndpointTests() => _api = new ApiFactory(
        ("BulkData:Directory", _dir),
        ("RateLimiting:Global:PermitLimit", "1"),
        ("RateLimiting:Global:Window", "01:00:00"));

    public void Dispose()
    {
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static async Task AssertAnswerAsync(HttpClient http, string path, HttpStatusCode status, string body)
    {
        var response = await http.SendAsync(ApiFactory.Get(path));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private HttpClient With(Func<HealthCheckResult> check) =>
        _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddHealthChecks().AddCheck("extra", check)))
            .CreateClient(new() { BaseAddress = new Uri("https://localhost") });

    [Fact]
    public async Task Both_answer_without_a_sign_in_and_outside_every_rate_limit()
    {
        using var http = _api.Client();

        for (var i = 0; i < 5; i++)
        {
            await AssertAnswerAsync(http, "/health/live", HttpStatusCode.OK, Live);
            await AssertAnswerAsync(http, "/health/ready", HttpStatusCode.OK,
                """{"status":"degraded","checks":{"database":{"status":"healthy"},"cards":{"status":"degraded","detail":"Card data is still loading.","lastRefreshedAt":null},"rules":{"status":"healthy"}}}""");
        }

        // The one request an hour that the global limit allows is still there.
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(ApiFactory.Get("/api/rules/meta"))).StatusCode);
    }

    [Fact]
    public async Task The_last_refresh_is_given_in_utc()
    {
        File.WriteAllText(Path.Combine(_dir, "last-refresh"), "2026-12-14T02:30:00.0000000+02:00");

        var body = await _api.Client().GetStringAsync(new Uri("/health/ready", UriKind.Relative));

        Assert.Contains("\"lastRefreshedAt\":\"2026-12-14T00:30:00Z\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_that_throws_is_a_503_that_does_not_say_why()
    {
        using var http = With(() => throw new InvalidOperationException("Data Source=/srv/secret.db"));

        var response = await http.SendAsync(ApiFactory.Get("/health/ready"));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.StartsWith("""{"status":"unhealthy","checks":{""", body, StringComparison.Ordinal);
        Assert.EndsWith(""","extra":{"status":"unhealthy"}}}""", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unhealthy_check_leaves_live_alone()
    {
        using var http = With(() => HealthCheckResult.Unhealthy("Broken."));

        await AssertAnswerAsync(http, "/health/live", HttpStatusCode.OK, Live);
        var ready = await http.SendAsync(ApiFactory.Get("/health/ready"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.EndsWith(""","extra":{"status":"unhealthy","detail":"Broken."}}}""", await ready.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void Each_check_has_five_seconds_and_only_the_cards_cannot_fail_the_server() =>
        Assert.Equal(
            [
                ("database", TimeSpan.FromSeconds(5), HealthStatus.Unhealthy),
                ("cards", TimeSpan.FromSeconds(5), HealthStatus.Degraded),
                ("rules", TimeSpan.FromSeconds(5), HealthStatus.Unhealthy),
            ],
            _api.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
                .Select(check => (check.Name, check.Timeout, check.FailureStatus)));

    [Fact]
    public void A_damaged_rules_document_stops_the_app()
    {
        using var api = new ApiFactory { KeptWorker = typeof(RulesStartup) };
        using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.Replace(ServiceDescriptor.Singleton<IComprehensiveRules>(_ => throw new InvalidDataException("Line 7 is not a rule.")))));

        var error = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Equal("Line 7 is not a rule.", Assert.IsType<InvalidDataException>(error.GetBaseException()).Message);
    }
}

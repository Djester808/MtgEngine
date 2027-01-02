using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using MtgEngine.Api.Security;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Cross-origin access through the real pipeline: the client's origin may call the API with
/// credentials, any other origin gets no grant, and the grant is decided ahead of
/// authentication so a preflight never needs a token.
/// </summary>
/// <remarks>
/// <c>http://localhost:4200</c> is the dev client's origin. The test host is not Development, so it
/// is granted only because these settings list it.
/// </remarks>
public sealed class CorsTests : IDisposable
{
    private const string Client = "http://localhost:4200";
    private const string Elsewhere = "https://evil.example";

    private readonly ApiFactory _api = new(("Cors:AllowedOrigins:0", Client));

    public void Dispose() => _api.Dispose();

    private static HttpRequestMessage Preflight(string path, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        return request;
    }

    private static HttpRequestMessage From(string origin, string path)
    {
        var request = ApiFactory.Get(path);
        request.Headers.Add("Origin", origin);
        return request;
    }

    [Fact]
    public async Task A_preflight_from_the_client_is_granted_without_a_token()
    {
        // /api/collections requires a signed-in user; the preflight carries no token.
        var response = await _api.Client().SendAsync(Preflight("/api/collections", Client));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Client, SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin"));
        Assert.Equal("true", SecurityHeadersTests.Single(response, "Access-Control-Allow-Credentials"));
        var headers = SecurityHeadersTests.Single(response, "Access-Control-Allow-Headers") ?? "";
        Assert.Contains("authorization", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("POST", SecurityHeadersTests.Single(response, "Access-Control-Allow-Methods") ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_preflight_from_another_origin_gets_no_grant()
    {
        var response = await _api.Client().SendAsync(Preflight("/api/collections", Elsewhere));

        Assert.Null(SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin"));
        Assert.Null(SecurityHeadersTests.Single(response, "Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task A_response_to_the_client_names_its_origin()
    {
        var response = await _api.Client().SendAsync(From(Client, "/api/rules/meta"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Client, SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_refusal_is_still_readable_by_the_client()
    {
        // Without the grant the browser hides the 401, and the client cannot tell
        // "sign in again" from a network failure.
        var response = await _api.Client().SendAsync(From(Client, "/api/collections"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(Client, SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_response_to_another_origin_carries_no_grant()
    {
        var response = await _api.Client().SendAsync(From(Elsewhere, "/api/rules/meta"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin"));
    }

    // ---- Cors:AllowedOrigins (#61) ---------------------------

    /// <summary>The origin granted to <paramref name="origin"/> by a host in this environment with these origins listed.</summary>
    private static async Task<string?> GrantAsync(string environment, string origin, params string[] listed)
    {
        using var api = new ApiFactory([.. listed.Select((value, i) => ($"Cors:AllowedOrigins:{i}", value))]);
        using var host = api.WithWebHostBuilder(b => b.UseEnvironment(environment));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var response = await http.SendAsync(From(origin, "/api/rules/meta"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return SecurityHeadersTests.Single(response, "Access-Control-Allow-Origin");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task Only_the_listed_origin_is_granted(string environment)
    {
        const string app = "https://app.example.test";

        Assert.Equal(app, await GrantAsync(environment, app, app));
        Assert.Null(await GrantAsync(environment, Client, app));
    }

    [Theory]
    [InlineData("Development", Client)]
    [InlineData("Production", null)]
    public async Task With_no_origin_listed_only_development_grants_the_dev_client(string environment, string? granted) =>
        Assert.Equal(granted, await GrantAsync(environment, Client));

    private static string[] Origins(params (string Key, string Value)[] settings) =>
        CorsOrigins.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
            .Build(), isDevelopment: false);

    [Theory]
    [InlineData("https://app.example.com", "https://app.example.com")]
    [InlineData("https://app.example.com:8443", "https://app.example.com:8443")]
    [InlineData("http://localhost:4200", "http://localhost:4200")]
    [InlineData("http://127.0.0.1:4200", "http://127.0.0.1:4200")]
    [InlineData("http://[::1]:4200", "http://[::1]:4200")]
    // A browser sends the origin in lower case and without the scheme's own port.
    [InlineData("HTTPS://App.Example.com:443", "https://app.example.com")]
    public void A_full_origin_is_taken_as_a_browser_sends_it(string value, string origin) =>
        Assert.Equal([origin], Origins(("Cors:AllowedOrigins:0", value)));

    [Fact]
    public void Blank_entries_are_skipped_and_one_value_without_an_index_counts()
    {
        Assert.Equal(["https://a.example", "https://b.example"],
            Origins(("Cors:AllowedOrigins:0", "https://a.example"), ("Cors:AllowedOrigins:1", " "), ("Cors:AllowedOrigins:2", "https://b.example")));
        Assert.Equal(["https://a.example"], Origins(("Cors:AllowedOrigins", "https://a.example")));
        Assert.Empty(Origins(("Cors:AllowedOrigins", ""), ("Cors:AllowedOrigins:0", "")));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("app.example.com")]
    [InlineData("https:app.example.com")]
    [InlineData("https:\\\\app.example.com")]
    [InlineData("https://app.example.com/")]
    [InlineData("https://app.example.com/app")]
    [InlineData("https://app.example.com?x=1")]
    [InlineData("https://app.example.com#x")]
    [InlineData("https://user@app.example.com")]
    [InlineData("https://app.example.com ")]
    [InlineData("http://app.example.com")]
    [InlineData("ftp://localhost")]
    [InlineData("https://a.example,https://b.example")]
    public void Anything_but_a_full_origin_is_refused(string value)
    {
        var error = Assert.Throws<ConfigurationException>(() => Origins(("Cors:AllowedOrigins:0", value)));

        Assert.Equal("Cors:AllowedOrigins must list full origins such as https://app.example.com, without a path, '*' or plain http.", error.Message);
    }
}

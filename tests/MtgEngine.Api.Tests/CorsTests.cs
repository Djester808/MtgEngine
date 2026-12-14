using System.Net;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Cross-origin access through the real pipeline: the client's origin may call the API with
/// credentials, any other origin gets no grant, and the grant is decided ahead of
/// authentication so a preflight never needs a token.
/// </summary>
/// <remarks>
/// <c>http://localhost:4200</c> is the dev client's origin, the one the <c>AngularDev</c>
/// policy in <c>Program.cs</c> allows.
/// </remarks>
public sealed class CorsTests : IDisposable
{
    private const string Client = "http://localhost:4200";
    private const string Elsewhere = "https://evil.example";

    private readonly ApiFactory _api = new();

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
}

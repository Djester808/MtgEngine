using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
namespace MtgEngine.Api.Tests;

/// <summary>
/// Every 404 the API answers is one problem document, whoever writes it: a service throwing
/// <see cref="ResourceNotFoundException"/>, a controller returning the framework's
/// <c>NotFound()</c>, or a path no route matches (#256). The client shows <c>detail</c> when
/// there is one and the title when there is not, so two shapes meant two different messages
/// for the same failure.
/// </summary>
public sealed class NotFoundProblemTests : IDisposable
{
    /// <summary>The detail of a 404 whose writer did not say what was missing.</summary>
    private const string Unnamed = "The requested resource was not found.";

    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;
    private string? _token;

    public NotFoundProblemTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private async Task<string> TokenAsync()
    {
        if (_token is not null)
            return _token;
        await _api.AddUserAsync("Missing");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Missing", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return _token = (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<HttpResponseMessage> SendAsync(string method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
        return await _http.SendAsync(request);
    }

    /// <summary>The 404 document, after checking every field the one shape carries.</summary>
    private static async Task<JsonElement> NotFoundAsync(HttpResponseMessage response, string path)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"Expected 404, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(text).RootElement.Clone();
        Assert.Equal(404, problem.GetProperty("status").GetInt32());
        Assert.Equal("Not found", problem.GetProperty("title").GetString());
        Assert.Equal("https://tools.ietf.org/html/rfc9110#section-15.5.5", problem.GetProperty("type").GetString());
        Assert.Equal(path, problem.GetProperty("instance").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));
        return problem;
    }

    private static string? Detail(JsonElement problem) =>
        problem.TryGetProperty("detail", out var detail) ? detail.GetString() : null;

    [Fact]
    public async Task Getting_an_unknown_collection_is_the_shared_404_with_a_detail()
    {
        var path = $"/api/collections/{Guid.NewGuid()}";

        var problem = await NotFoundAsync(await SendAsync("GET", path), path);

        Assert.Equal(Unnamed, Detail(problem));
    }

    [Fact]
    public async Task Removing_an_unknown_card_from_a_collection_is_the_shared_404_naming_the_cards()
    {
        // The undo layer checks the rows before the controller's NotFound() can run, so this
        // 404 is thrown by a service; it must still read like every other one.
        var created = await SendAsync("POST", "/api/collections", new { name = "Pile" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var collection = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var path = $"/api/collections/{collection}/cards/{Guid.NewGuid()}";

        var problem = await NotFoundAsync(await SendAsync("DELETE", path), path);

        Assert.Equal("One or more cards no longer exist.", Detail(problem));
    }

    [Fact]
    public async Task A_path_no_route_matches_is_the_shared_404_with_a_detail()
    {
        const string path = "/api/no-such-route";

        var problem = await NotFoundAsync(await SendAsync("GET", path), path);

        Assert.Equal(Unnamed, Detail(problem));
    }

    [Fact]
    public async Task An_empty_response_with_another_status_is_left_alone()
    {
        // A wrong method on a real route: the router answers 405 with no body. Only 404s get a
        // problem written for them, so this stays exactly what the framework sent.
        var response = await SendAsync("PATCH", "/api/decks");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }
}

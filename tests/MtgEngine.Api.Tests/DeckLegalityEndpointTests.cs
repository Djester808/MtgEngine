using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>GET /api/decks/{id}/legality</c> through the real pipeline: authentication, the 404 mapping
/// for a deck the caller does not own, and the issue names the client reads.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class DeckLegalityEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public DeckLegalityEndpointTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private sealed record DeckBody(Guid Id);

    private async Task<string> TokenAsync(string username)
    {
        await _api.AddUserAsync(username);
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<Guid> CreateDeckAsync(string token, string format)
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/decks", new { name = "Deck", format }, token));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeckBody>())!.Id;
    }

    [Fact]
    public async Task A_commander_deck_reports_its_issues_by_name()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token, "commander");

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/legality", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.GetProperty("isLegal").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("cardCount").GetInt32());
        Assert.Equal(["DeckSize", "NoCommander"], json.RootElement.GetProperty("issues").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task An_unsupported_format_has_no_content()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token, "unknown");

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/legality", token));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Another_users_deck_is_not_found()
    {
        var id = await CreateDeckAsync(await TokenAsync("Owner"), "commander");

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/legality", await TokenAsync("Stranger")));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Deck not found", json.RootElement.GetProperty("detail").GetString());
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>GET /api/decks/{id}/export</c> through the real pipeline: only the owner's live deck
/// exports, an unknown format is a 400, and the file comes back named and uncached.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class DeckExportEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public DeckExportEndpointTests() => _http = _api.Client();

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

    private async Task<Guid> CreateDeckAsync(string token)
    {
        var response = await _http.SendAsync(ApiFactory.Post("/api/decks", new { name = "Mono Red", format = "modern" }, token));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DeckBody>())!.Id;
    }

    [Fact]
    public async Task The_owner_downloads_an_uncached_file_named_after_the_deck()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format=ARENA", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("Mono-Red-arena.txt", response.Content.Headers.ContentDisposition!.FileName);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("About\nName Mono Red\n\nDeck\n", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("text", "Mono-Red.txt")]
    [InlineData("arena", "Mono-Red-arena.txt")]
    [InlineData("moxfield", "Mono-Red-moxfield.txt")]
    [InlineData("mtgo", "Mono-Red.dek")]
    [InlineData("csv", "Mono-Red.csv")]
    public async Task Every_format_is_accepted(string format, string file)
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format={format}", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(file, response.Content.Headers.ContentDisposition!.FileName);
    }

    [Fact]
    public async Task Without_a_format_the_deck_exports_as_plain_text()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Mono-Red.txt", response.Content.Headers.ContentDisposition!.FileName);
    }

    [Fact]
    public async Task Another_users_deck_is_not_found()
    {
        var id = await CreateDeckAsync(await TokenAsync("Owner"));

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format=text", await TokenAsync("Stranger")));

        await AssertDeckNotFoundAsync(response);
    }

    [Fact]
    public async Task A_deleted_deck_does_not_export()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token);
        var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/decks/{id}");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(delete)).StatusCode);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format=text", token));

        await AssertDeckNotFoundAsync(response);
    }

    [Fact]
    public async Task A_collection_is_not_a_deck()
    {
        var token = await TokenAsync("Builder");
        var created = await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "Binder" }, token));
        var id = (await created.Content.ReadFromJsonAsync<DeckBody>())!.Id;

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format=text", token));

        await AssertDeckNotFoundAsync(response);
    }

    [Fact]
    public async Task An_unknown_format_is_a_bad_request_naming_the_formats()
    {
        var token = await TokenAsync("Builder");
        var id = await CreateDeckAsync(token);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/decks/{id}/export?format=html", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Choose text, arena, mtgo, moxfield or csv.", json.RootElement.GetProperty("detail").GetString());
    }

    /// <summary>
    /// The service's own 404, not the router's: the detail is only written when the export ran
    /// and found no deck of the caller's, so a missing route cannot pass this.
    /// </summary>
    private static async Task AssertDeckNotFoundAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Deck not found", json.RootElement.GetProperty("detail").GetString());
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>GET /api/collections/{id}/export/limits</c> through the real pipeline (#329): the owner reads
/// every preset's limits, uncached; anyone else, and any deck, gets a 404.
/// </summary>
public sealed class CollectionExportLimitsEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CollectionExportLimitsEndpointTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private sealed record Created(Guid Id);

    private async Task<string> TokenAsync(string username)
    {
        await _api.AddUserAsync(username);
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private async Task<Guid> CreateAsync(string path, object body, string token)
    {
        var response = await _http.SendAsync(ApiFactory.Post(path, body, token));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Created>())!.Id;
    }

    [Fact]
    public async Task The_owner_reads_every_presets_limits_uncached()
    {
        var token = await TokenAsync("Collector");
        var id = await CreateAsync("/api/collections", new { name = "Binder" }, token);

        var response = await _http.SendAsync(ApiFactory.Get($"/api/collections/{id}/export/limits", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var presets = json.RootElement.GetProperty("presets").EnumerateArray().ToList();
        Assert.Equal(["manabox", "moxfield", "archidekt", "tcgplayer", "tcgplayer-mass-entry"], presets.Select(p => p.GetProperty("format").GetString()));
        Assert.All(presets, p => Assert.Equal(0, p.GetProperty("warnings").GetArrayLength()));
        Assert.Equal(3, presets[3].GetProperty("fixed").GetArrayLength());
    }

    [Fact]
    public async Task Another_users_collection_and_a_deck_are_not_found()
    {
        var owner = await TokenAsync("Collector");
        var collection = await CreateAsync("/api/collections", new { name = "Binder" }, owner);
        var deck = await CreateAsync("/api/decks", new { name = "Mono Red", format = "modern" }, owner);
        var stranger = await TokenAsync("Stranger");
        // The route exists for the owner, so the 404s below are refusals, not a missing endpoint.
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(ApiFactory.Get($"/api/collections/{collection}/export/limits", owner))).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(ApiFactory.Get($"/api/collections/{collection}/export/limits", stranger))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(ApiFactory.Get($"/api/collections/{deck}/export/limits", owner))).StatusCode);
    }
}

using System.Net;
using System.Net.Http.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The #30 traversal ids through the real pipeline: routing and model validation must turn
/// them away before any card lookup runs. The factory removes the bulk-data worker, so a
/// request that did reach the card service would wait for a catalog that never loads; the
/// client timeout turns that into a failure instead of a hang.
/// </summary>
public sealed class CardIdEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CardIdEndpointTests()
    {
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    private sealed record TokenBody(string Token);
    private sealed record IdBody(Guid Id);

    private async Task<string> TokenAsync()
    {
        await _api.AddUserAsync("Prober");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Prober", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    [Theory]
    [InlineData("/api/cards/..%5C..%5C..%5Cplanted")]
    [InlineData("/api/cards/..%5C..%5C..%5Cplanted/rulings")]
    [InlineData("/api/cards/printings/..%5C..%5Cx/price-history")]
    [InlineData("/api/commanders/..%5C..%5C..%5Cplanted")]
    public async Task TraversalRouteIdsAreNotFound(string path)
    {
        var token = await TokenAsync();
        var response = await _http.SendAsync(ApiFactory.Get(path, token));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TraversalBodyIdsAreRejected()
    {
        var token = await TokenAsync();
        var created = await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "probe" }, token));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var collection = (await created.Content.ReadFromJsonAsync<IdBody>())!.Id;

        var response = await _http.SendAsync(ApiFactory.Post($"/api/collections/{collection}/cards", new
        {
            oracleId = "00037840-6089-42ec-8c5c-281f9f474504",
            scryfallId = @"..\..\..\cards\0000419b-0bba-4488-8f7a-6194544ce91e",
            quantity = 1,
        }, token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("ScryfallId", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }
}

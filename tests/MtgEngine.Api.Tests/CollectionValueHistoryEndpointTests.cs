using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>GET /api/collections/{id}/value-history</c> through the real pipeline (#118): the owner
/// reads the series; nobody else, signed in or not, learns anything about it; the window is
/// capped before the service runs.
/// </summary>
public sealed class CollectionValueHistoryEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CollectionValueHistoryEndpointTests()
    {
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    private sealed record TokenBody(string Token);

    private async Task<(string Token, Guid CollectionId)> OwnerWithSeriesAsync(string username)
    {
        var user = await _api.AddUserAsync(username);
        var collectionId = await _api.WithDbAsync(async db =>
        {
            var binder = new Collection(user.Id.ToString(), "Binder");
            db.Collections.Add(binder);
            db.CollectionValueSnapshots.Add(new CollectionValueSnapshot
            {
                CollectionId = binder.Id,
                CapturedAt = DateTime.UtcNow.Date,
                ValueUsd = 13.18m,
                PricedCopies = 6,
            });
            await db.SaveChangesAsync();
            return binder.Id;
        });
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        return ((await login.Content.ReadFromJsonAsync<TokenBody>())!.Token, collectionId);
    }

    [Fact]
    public async Task TheOwnerReadsTheSeriesAndNobodyCachesIt()
    {
        var (token, id) = await OwnerWithSeriesAsync("Owner");

        var response = await _http.SendAsync(ApiFactory.Get($"/api/collections/{id}/value-history?days=30", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var point = Assert.Single(body.RootElement.EnumerateArray());
        Assert.Equal(13.18m, point.GetProperty("valueUsd").GetDecimal());
        Assert.Equal(6, point.GetProperty("pricedCopies").GetInt32());
        Assert.Equal(DateTime.UtcNow.Date, point.GetProperty("date").GetDateTime().ToUniversalTime().Date);
    }

    [Fact]
    public async Task AnotherUserGetsNotFoundAndAnAnonymousCallerIsTurnedAway()
    {
        var (_, id) = await OwnerWithSeriesAsync("Owner");
        var (strangerToken, _) = await OwnerWithSeriesAsync("Stranger");

        var stranger = await _http.SendAsync(ApiFactory.Get($"/api/collections/{id}/value-history", strangerToken));
        var anonymous = await _http.SendAsync(ApiFactory.Get($"/api/collections/{id}/value-history"));

        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
        var problem = await stranger.Content.ReadAsStringAsync();
        Assert.DoesNotContain("13.18", problem, StringComparison.Ordinal);
        // Same answer as an id that does not exist, so a stranger cannot probe for collections.
        using var detail = JsonDocument.Parse(problem);
        Assert.Equal("Collection not found", detail.RootElement.GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public async Task AWindowOutsideOneToThreeHundredSixtyFiveDaysIsABadRequest(int days)
    {
        var (token, id) = await OwnerWithSeriesAsync("Owner");

        var response = await _http.SendAsync(ApiFactory.Get($"/api/collections/{id}/value-history?days={days}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Collection kinds and the shared trade list through the real pipeline (#119).</summary>
public sealed class CollectionKindEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CollectionKindEndpointTests()
    {
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    private sealed record TokenBody(string Token);

    private async Task<string> LoginAsync(string username)
    {
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        return (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    [Fact]
    public async Task An_unknown_kind_is_a_400_before_anything_is_stored()
    {
        await _api.AddUserAsync("Kinder");
        var token = await LoginAsync("Kinder");

        var bad = await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "Odd", kind = "vault" }, token));
        var good = await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "Wants", kind = "wishlist" }, token));

        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Kind", await bad.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, good.StatusCode);
        using var body = JsonDocument.Parse(await good.Content.ReadAsStringAsync());
        Assert.Equal("wishlist", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal(1, await _api.WithDbAsync(db => Task.FromResult(db.Collections.Count())));
    }

    [Fact]
    public async Task Anyone_reads_a_shared_trade_list_as_names_and_counts_with_no_money_field()
    {
        var user = await _api.AddUserAsync("Swapper");
        await _api.WithDbAsync(async db =>
        {
            db.Users.Single(u => u.Id == user.Id).PublicCollection = true;
            var binder = new Collection(user.Id.ToString(), "Trades") { Kind = CollectionKinds.Trade };
            db.Collections.Add(binder);
            db.CollectionCards.Add(new CollectionCard(binder.Id, "11111111-1111-1111-1111-111111111111", null, 2, 1)
            { PurchasePrice = 12m, PurchaseCurrency = "USD", PriceUsdAtAdd = 3.5m });
            await db.SaveChangesAsync();
            return 0;
        });

        var response = await _http.SendAsync(ApiFactory.Get("/api/public-collections/swapper/trade"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["username", "cards", "total"], body.RootElement.EnumerateObject().Select(p => p.Name));
        var card = Assert.Single(body.RootElement.GetProperty("cards").EnumerateArray());
        Assert.Equal(["oracleId", "name", "count"], card.EnumerateObject().Select(p => p.Name));
        Assert.Equal(3, card.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Wishlist_adds_validate_retry_safely_and_answer_404_problem_details_for_a_foreign_deck()
    {
        await _api.AddUserAsync("Wanter");
        var token = await LoginAsync("Wanter");
        const string bolt = "11111111-1111-1111-1111-111111111111";

        var zero = await _http.SendAsync(ApiFactory.Post("/api/wishlist/cards", new { oracleId = bolt, quantity = 0 }, token));
        var notACard = await _http.SendAsync(ApiFactory.Post("/api/wishlist/cards", new { oracleId = "bolt", quantity = 1 }, token));
        var first = await _http.SendAsync(ApiFactory.Post("/api/wishlist/cards", new { oracleId = bolt, quantity = 2 }, token));
        var retry = await _http.SendAsync(ApiFactory.Post("/api/wishlist/cards", new { oracleId = bolt, quantity = 2 }, token));
        var foreign = await _http.SendAsync(ApiFactory.Post($"/api/wishlist/from-deck/{Guid.NewGuid()}", new { }, token));

        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, notACard.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using (var body = JsonDocument.Parse(await retry.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, body.RootElement.GetProperty("cardsAdded").GetInt32());
            Assert.Equal(1, body.RootElement.GetProperty("cardsUnchanged").GetInt32());
        }
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, await _api.WithDbAsync(db => Task.FromResult(db.CollectionCards.Single().Quantity)));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("application/problem+json", foreign.Content.Headers.ContentType?.MediaType);
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }
}

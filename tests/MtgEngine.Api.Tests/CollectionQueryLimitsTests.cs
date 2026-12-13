using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The bounds on <c>POST api/collections/{id}/query</c> and <c>GET .../export</c>, through the
/// real pipeline: request validation answers 400 ProblemDetails before the service scans
/// anything, and the per-user <c>collection-read</c> limiter answers 429 with Retry-After.
/// </summary>
public sealed class CollectionQueryLimitsTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public CollectionQueryLimitsTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token, string Username);

    private async Task<(string Token, Guid Collection)> OwnerAsync(string username)
    {
        await _api.AddUserAsync(username);
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        var created = await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "Binder" }, token));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return (token, doc.RootElement.GetProperty("id").GetGuid());
    }

    private Task<HttpResponseMessage> QueryAsync((string Token, Guid Collection) owner, object body) =>
        _http.SendAsync(ApiFactory.Post($"/api/collections/{owner.Collection}/query", body, owner.Token));

    private Task<HttpResponseMessage> ExportAsync((string Token, Guid Collection) owner) =>
        _http.SendAsync(ApiFactory.Get($"/api/collections/{owner.Collection}/export?format=csv", owner.Token));

    /// <summary>Asserts a 400 ValidationProblemDetails naming <paramref name="field"/>.</summary>
    private static async Task AssertRejectedAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, doc.RootElement.GetProperty("status").GetInt32());
        var keys = doc.RootElement.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Contains(keys, k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertTooManyAsync(HttpResponseMessage response, TimeSpan maxWait)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        var retryAfter = Assert.Single(response.Headers.GetValues("Retry-After"));
        var seconds = int.Parse(retryAfter, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(seconds, 1, (int)maxWait.TotalSeconds);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(429, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal($"Too many requests. Try again in {seconds} s.", doc.RootElement.GetProperty("detail").GetString());
    }

    // ---- 400: each bound, with the value at the limit accepted ----

    [Theory]
    [InlineData("query", 200)]
    [InlineData("finish", 8)]
    [InlineData("condition", 8)]
    [InlineData("language", 32)]
    [InlineData("tag", 64)]
    [InlineData("set", 32)]
    [InlineData("cmc", 4)]
    public async Task Free_text_fields_accept_their_limit_and_refuse_one_more_character(string field, int limit)
    {
        var owner = await OwnerAsync("owner");

        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new Dictionary<string, object> { [field] = new string('x', limit) })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = new string('x', limit + 1) }), field);
    }

    [Theory]
    [InlineData("colors")]
    [InlineData("types")]
    [InlineData("rarities")]
    public async Task Facet_arrays_accept_twenty_entries_and_refuse_twenty_one(string field)
    {
        var owner = await OwnerAsync("owner");

        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new Dictionary<string, object> { [field] = Enumerable.Repeat("W", 20).ToArray() })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = Enumerable.Repeat("W", 21).ToArray() }), field);
    }

    [Theory]
    [InlineData("colors")]
    [InlineData("types")]
    [InlineData("rarities")]
    public async Task Facet_entries_must_be_one_to_thirty_two_characters(string field)
    {
        var owner = await OwnerAsync("owner");

        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new Dictionary<string, object> { [field] = new[] { "W", new string('x', 32) } })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = new[] { new string('x', 33) } }), field);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = new[] { "" } }), field);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object?> { [field] = new string?[] { null } }), field);
    }

    [Theory]
    [InlineData("sort", "name,cmc,quantity,set,rarity,price,added", "Name")]
    [InlineData("sortDir", "asc,desc", "descending")]
    [InlineData("group", "none,name,cmc,type,creature-split,color,color-identity,rarity,artist,set,subtype,month,price", "colour")]
    public async Task Ordering_fields_accept_every_value_the_server_handles_and_nothing_else(string field, string allowed, string unknown)
    {
        var owner = await OwnerAsync("owner");

        foreach (var value in allowed.Split(','))
            Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new Dictionary<string, object> { [field] = value })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = unknown }), field);
    }

    [Theory]
    [InlineData("page", 1, 0)]
    [InlineData("pageSize", 20, 19)]
    [InlineData("pageSize", 200, 201)]
    public async Task Paging_fields_accept_their_bound_and_refuse_past_it(string field, int bound, int past)
    {
        var owner = await OwnerAsync("owner");

        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new Dictionary<string, object> { [field] = bound })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new Dictionary<string, object> { [field] = past }), field);
    }

    [Fact]
    public async Task The_request_the_client_sends_is_accepted()
    {
        // CollectionQueryState.from(...) over a fully set CardFilters, as mtg-client sends it.
        var owner = await OwnerAsync("owner");
        var body = new
        {
            finish = "nonfoil",
            condition = "DMG",
            language = "ja",
            tag = "trade",
            duplicatesOnly = true,
            matchCase = true,
            matchWord = true,
            regex = true,
            query = "^Card \\d+$",
            colors = new[] { "W", "U", "B", "R", "G", "C", "M" },
            types = new[] { "Creature", "Instant", "Sorcery", "Enchantment", "Artifact", "Land", "Planeswalker", "Token", "Other" },
            rarities = new[] { "common", "uncommon", "rare", "mythic" },
            cmc = "6+",
            set = "mh3",
            sort = "added",
            sortDir = "desc",
            groupSameCard = true,
            group = "creature-split",
            page = 1,
            pageSize = 100,
        };

        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, body)).StatusCode);
    }

    // ---- 429: one per-user bucket shared by query and export ----

    [Fact]
    public async Task Query_past_the_burst_is_429_with_retry_after_and_the_bucket_covers_export()
    {
        var owner = await OwnerAsync("owner");
        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new { })).StatusCode);

        // A replenishment can land mid-burst; it adds at most 30 more before the bucket empties.
        HttpResponseMessage rejected;
        var extra = 0;
        do
            rejected = await QueryAsync(owner, new { });
        while (rejected.StatusCode == HttpStatusCode.OK && ++extra < 100);

        await AssertTooManyAsync(rejected, TimeSpan.FromSeconds(10));
        await AssertTooManyAsync(await ExportAsync(owner), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Export_past_the_burst_is_429_and_another_user_is_unaffected()
    {
        var owner = await OwnerAsync("owner");
        var other = await OwnerAsync("other");
        for (var i = 0; i < 60; i++)
            Assert.Equal(HttpStatusCode.OK, (await ExportAsync(owner)).StatusCode);

        HttpResponseMessage rejected;
        var extra = 0;
        do
            rejected = await ExportAsync(owner);
        while (rejected.StatusCode == HttpStatusCode.OK && ++extra < 100);

        await AssertTooManyAsync(rejected, TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await ExportAsync(other)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await QueryAsync(other, new { })).StatusCode);
    }

    [Fact]
    public async Task Existing_auth_policy_rejections_now_carry_retry_after()
    {
        // The rejection writer is global: the per-IP credential limit (10 a minute) gets it too.
        HttpResponseMessage response;
        var attempts = 0;
        do
            response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "nobody", password = "wrong-password" }));
        while (response.StatusCode != HttpStatusCode.TooManyRequests && ++attempts < 20);

        Assert.Equal(10, attempts);
        await AssertTooManyAsync(response, TimeSpan.FromMinutes(1));
    }
}

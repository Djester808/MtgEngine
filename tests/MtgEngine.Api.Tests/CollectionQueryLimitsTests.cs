using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The bounds on <c>POST api/collections/{id}/query</c>, through the real pipeline: request
/// validation answers 400 ProblemDetails before the service scans anything.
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

    [Fact]
    public async Task Color_mode_is_optional_and_limited_to_three_choices()
    {
        var owner = await OwnerAsync("colors");
        foreach (var colorMode in new[] { "includes", "only", "exactly" })
            Assert.Equal(HttpStatusCode.OK, (await QueryAsync(owner, new { colorMode })).StatusCode);
        await AssertRejectedAsync(await QueryAsync(owner, new { colorMode = "any" }), "colorMode");
    }

    [Fact]
    public async Task Filter_choices_schema_and_empty_response_include_all_query_fields()
    {
        using var host = _api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var properties = spec.GetProperty("components").GetProperty("schemas").GetProperty("CollectionFilterChoices").GetProperty("properties");
        var owner = await OwnerAsync("emptychoices");
        using var response = await _http.SendAsync(ApiFactory.Post($"/api/collections/{owner.Collection}/filter-choices", new { }, owner.Token));
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var field in new[] { "types", "tags", "colors", "cmc", "rarities", "finish", "condition", "language", "set", "location", "uniform" })
        {
            Assert.Equal("array", properties.GetProperty(field).GetProperty("type").GetString());
            Assert.Empty(body.GetProperty(field).EnumerateArray());
        }
        Assert.Equal("string", properties.GetProperty("uniform").GetProperty("items").GetProperty("type").GetString());
        foreach (var field in new[] { "hasNoLocation", "duplicatesOnly" })
        {
            Assert.Equal("boolean", properties.GetProperty(field).GetProperty("type").GetString());
            Assert.False(body.GetProperty(field).GetBoolean());
        }
    }

    // ---- 400: each bound, with the value at the limit accepted ----

    [Fact]
    public async Task Filter_choices_are_owner_only_uncacheable_and_accept_the_same_tag_length_as_query()
    {
        var owner = await OwnerAsync("facetowner");
        var stranger = await OwnerAsync("facetstranger");
        var path = $"/api/collections/{owner.Collection}/filter-choices";
        var response = await _http.SendAsync(ApiFactory.Post(path, new { tagPrefix = new string('z', 64) }, owner.Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("types").EnumerateArray());
        Assert.Empty(body.RootElement.GetProperty("tags").EnumerateArray());
        await AssertRejectedAsync(await _http.SendAsync(ApiFactory.Post(path, new { tagPrefix = new string('z', 65) }, owner.Token)), "tagPrefix");
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(ApiFactory.Post(path, new { }, stranger.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(ApiFactory.Post($"/api/collections/{Guid.NewGuid()}/filter-choices", new { }, owner.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(ApiFactory.Post(path, new { }))).StatusCode);
    }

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
    [InlineData("group", "none,name,cmc,type,creature-split,color,color-identity,rarity,artist,set,subtype,month,price,location", "colour")]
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
}

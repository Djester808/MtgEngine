using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>/api/storage-locations</c> and the collection page's location filter through the real
/// pipeline (#122): create is idempotent, a clash is a 409, delete is a 204 then a 404, and a bad
/// request is a 400 ProblemDetails.
/// </summary>
public sealed class StorageLocationEndpointTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public StorageLocationEndpointTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private sealed record Location(Guid Id, string Name);

    private async Task<string> TokenAsync(string username)
    {
        await _api.AddUserAsync(username);
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private static HttpRequestMessage Send(HttpMethod method, string path, string token, object? body = null)
    {
        var request = body is null ? ApiFactory.Get(path, token) : ApiFactory.Post(path, body, token);
        request.Method = method;
        return request;
    }

    [Fact]
    public async Task Create_twice_answers_201_then_200_with_the_same_id_and_a_name_clash_on_rename_is_a_409()
    {
        var token = await TokenAsync("Collector");

        var first = await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "Shelf A" }, token));
        var again = await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "  shelf a " }, token));
        var other = await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "Box 1" }, token));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var (shelf, repeated, box) = ((await first.Content.ReadFromJsonAsync<Location>())!, (await again.Content.ReadFromJsonAsync<Location>())!, (await other.Content.ReadFromJsonAsync<Location>())!);
        Assert.Equal(shelf.Id, repeated.Id);
        var clash = await _http.SendAsync(Send(HttpMethod.Put, $"/api/storage-locations/{box.Id}", token, new { name = "SHELF A" }));
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
        Assert.Equal(["Box 1", "Shelf A"], (await (await _http.SendAsync(ApiFactory.Get("/api/storage-locations", token))).Content.ReadFromJsonAsync<Location[]>())!.Select(l => l.Name));
    }

    [Fact]
    public async Task Delete_answers_204_then_404_and_another_user_cannot_delete_it()
    {
        var token = await TokenAsync("Collector");
        var stranger = await TokenAsync("Stranger");
        var id = (await (await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "Shelf A" }, token))).Content.ReadFromJsonAsync<Location>())!.Id;

        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Send(HttpMethod.Delete, $"/api/storage-locations/{id}", stranger))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(Send(HttpMethod.Delete, $"/api/storage-locations/{id}", token))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Send(HttpMethod.Delete, $"/api/storage-locations/{id}", token))).StatusCode);
    }

    [Fact]
    public async Task Usage_answers_the_card_count_for_the_owner_and_404_for_another_user()
    {
        var token = await TokenAsync("Collector");
        var stranger = await TokenAsync("Stranger");
        var id = (await (await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "Shelf A" }, token))).Content.ReadFromJsonAsync<Location>())!.Id;

        var mine = await _http.SendAsync(ApiFactory.Get($"/api/storage-locations/{id}/usage", token));
        var theirs = await _http.SendAsync(ApiFactory.Get($"/api/storage-locations/{id}/usage", stranger));

        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.Equal(0, (await mine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_name_is_a_400_problem(string name)
    {
        var token = await TokenAsync("Collector");

        var response = await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name }, token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task A_name_over_sixty_four_characters_is_a_400()
    {
        var token = await TokenAsync("Collector");

        var response = await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = new string('n', 65) }, token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_location_filter_that_is_neither_an_id_nor_none_is_a_400_and_a_real_id_is_a_200()
    {
        var token = await TokenAsync("Collector");
        var collection = (await (await _http.SendAsync(ApiFactory.Post("/api/collections", new { name = "Binder" }, token))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var shelf = (await (await _http.SendAsync(ApiFactory.Post("/api/storage-locations", new { name = "Shelf A" }, token))).Content.ReadFromJsonAsync<Location>())!.Id;

        var bogus = await _http.SendAsync(ApiFactory.Post($"/api/collections/{collection}/query", new { location = "bogus" }, token));
        var real = await _http.SendAsync(ApiFactory.Post($"/api/collections/{collection}/query", new { location = shelf }, token));
        var none = await _http.SendAsync(ApiFactory.Post($"/api/collections/{collection}/query", new { location = "none" }, token));

        Assert.Equal(HttpStatusCode.BadRequest, bogus.StatusCode);
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.Equal(HttpStatusCode.OK, none.StatusCode);
    }

    [Fact]
    public async Task Storage_locations_need_a_signed_in_caller()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(ApiFactory.Get("/api/storage-locations"))).StatusCode);
    }
}

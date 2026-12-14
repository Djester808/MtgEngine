using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>/api/preferences</c> after its reads and writes moved into <see cref="PreferencesService"/>
/// (#66): the same answers through the real pipeline, and the unknown-user case the pipeline
/// cannot reach.
/// </summary>
public sealed class PreferencesTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public PreferencesTests() => _http = _api.Client();

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
    }

    private sealed record TokenBody(string Token);

    private async Task<(Guid UserId, string Token)> SignInAsync()
    {
        var user = await _api.AddUserAsync("Prefs");
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Prefs", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (user.Id, (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token);
    }

    private async Task<JsonElement> GetAsync(string token)
    {
        var response = await _http.SendAsync(ApiFactory.Get("/api/preferences", token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Saved_preferences_are_what_the_next_read_returns()
    {
        var (_, token) = await SignInAsync();
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/preferences") { Content = JsonContent.Create(new { deckLayout = "grid", forumSort = "new" }) };
        put.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var saved = await _http.SendAsync(put);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("grid", (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deckLayout").GetString());
        var read = await GetAsync(token);
        Assert.Equal("grid", read.GetProperty("deckLayout").GetString());
        Assert.Equal("new", read.GetProperty("forumSort").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not json")]
    [InlineData("null")]
    public async Task Nothing_stored_or_a_corrupt_blob_reads_as_the_defaults(string? stored)
    {
        var (userId, token) = await SignInAsync();
        await _api.WithDbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == userId);
            user.PreferencesJson = stored;
            return await db.SaveChangesAsync();
        });

        var read = await GetAsync(token);

        Assert.Equal(JsonValueKind.Null, read.GetProperty("deckLayout").ValueKind);
    }

    [Fact]
    public async Task An_unknown_user_has_no_preferences_to_read_or_replace()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var service = new PreferencesService(db);

        Assert.Null(await service.GetAsync(Guid.NewGuid(), default));
        Assert.Null(await service.ReplaceAsync(Guid.NewGuid(), new UserPreferencesDto { DeckLayout = "grid" }, default));
    }
}

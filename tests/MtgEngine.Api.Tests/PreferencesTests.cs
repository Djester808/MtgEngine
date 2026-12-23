using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    private async Task<(Guid UserId, string Token)> SignInAsync(string name = "Prefs")
    {
        var user = await _api.AddUserAsync(name);
        var response = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = name, password = ApiFactory.Password }));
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
    public async Task Card_size_and_build_follow_one_account_including_false_and_both_size_limits()
    {
        var (_, owner) = await SignInAsync();
        var (_, other) = await SignInAsync("OtherPrefs");
        foreach (var (zoom, build) in new[] { (0.5, true), (1.25, true), (2.0, false) })
        {
            using var response = await SaveDisplayAsync(owner, zoom, build);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var read = await GetAsync(owner);
            Assert.Equal(zoom, read.GetProperty("collectionZoom").GetDouble());
            Assert.Equal(build, read.GetProperty("collectionSwapMode").GetBoolean());
            Assert.Equal("list", read.GetProperty("collectionLayout").GetString());
            Assert.Equal("type", read.GetProperty("collectionGroup").GetString());
        }

        var untouched = await GetAsync(other);
        Assert.Equal(JsonValueKind.Null, untouched.GetProperty("collectionZoom").ValueKind);
        Assert.Equal(JsonValueKind.Null, untouched.GetProperty("collectionSwapMode").ValueKind);
    }

    [Theory]
    [InlineData(0.4999)]
    [InlineData(2.0001)]
    public async Task Out_of_range_card_sizes_reject_the_whole_update(double invalid)
    {
        var (_, owner) = await SignInAsync();
        using var first = await SaveDisplayAsync(owner, 1.5, false);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var rejected = await SaveDisplayAsync(owner, invalid, true);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var previous = await GetAsync(owner);
        Assert.Equal(1.5, previous.GetProperty("collectionZoom").GetDouble());
        Assert.False(previous.GetProperty("collectionSwapMode").GetBoolean());
    }

    private async Task<HttpResponseMessage> SaveViewsAsync(string token, object? views)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/preferences") { Content = JsonContent.Create(new { deckLayout = "list", insightViews = views }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    [Theory]
    [InlineData("colors", "donut,bars,table")]
    [InlineData("manaCurve", "columns,table,line")]
    [InlineData("types", "bars,table,icons")]
    [InlineData("sets", "tiles,bars,table")]
    [InlineData("rarityAndFinish", "splitBar,bars,table,donut")]
    [InlineData("mostValuable", "art,bars,table")]
    [InlineData("movers", "gainsAndLosses,table,art")]
    [InlineData("cardsAdded", "columns,table,runningTotal")]
    [InlineData("valueOverTime", "line,changes,table")]
    public async Task Every_insight_view_a_section_offers_is_kept(string section, string views)
    {
        var (_, owner) = await SignInAsync();
        foreach (var view in views.Split(','))
        {
            using var response = await SaveViewsAsync(owner, new Dictionary<string, string> { [section] = view });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var saved = Assert.Single((await GetAsync(owner)).GetProperty("insightViews").EnumerateObject());
            Assert.Equal((section, view), (saved.Name, saved.Value.GetString()));
        }
    }

    [Theory]
    [InlineData("""{"prices":"bars"}""")]
    [InlineData("""{"Colors":"bars"}""")]
    [InlineData("""{"types":"donut"}""")]
    [InlineData("""{"manaCurve":"runningTotal"}""")]
    [InlineData("""{"cardsAdded":"line"}""")]
    [InlineData("""{"valueOverTime":"columns"}""")]
    [InlineData("""{"types":"Bars"}""")]
    [InlineData("""{"types":null}""")]
    [InlineData("""{"colors":"bars","sets":"pie"}""")]
    public async Task An_unknown_insight_section_or_view_rejects_the_whole_update(string views)
    {
        var (_, owner) = await SignInAsync();
        using var first = await SaveViewsAsync(owner, new { colors = "table" });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var rejected = await SaveViewsAsync(owner, JsonSerializer.Deserialize<JsonElement>(views));

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var errors = (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Contains("InsightViews must name a known view for each known section.",
            errors.GetProperty("InsightViews").EnumerateArray().Select(e => e.GetString()));
        var saved = Assert.Single((await GetAsync(owner)).GetProperty("insightViews").EnumerateObject());
        Assert.Equal(("colors", "table"), (saved.Name, saved.Value.GetString()));
    }

    [Fact]
    public async Task An_older_client_that_sends_no_insight_views_is_accepted_and_keeps_the_saved_ones()
    {
        var (_, owner) = await SignInAsync();
        using var response = await SaveDisplayAsync(owner, 1, true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await GetAsync(owner)).GetProperty("insightViews").ValueKind);
        var choices = new Dictionary<string, string>
        {
            ["colors"] = "bars",
            ["manaCurve"] = "table",
            ["types"] = "table",
            ["sets"] = "bars",
            ["rarityAndFinish"] = "bars",
            ["mostValuable"] = "bars",
            ["movers"] = "table",
            ["cardsAdded"] = "table",
            ["valueOverTime"] = "changes",
        };
        using var all = await SaveViewsAsync(owner, choices);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);

        // The older client replaces the profile without the map: its own fields change, the views stay.
        using var older = await SaveDisplayAsync(owner, 1.5, false);
        Assert.Equal(HttpStatusCode.OK, older.StatusCode);
        Assert.Equal(choices, (await older.Content.ReadFromJsonAsync<UserPreferencesDto>())!.InsightViews);
        var read = await GetAsync(owner);
        Assert.Equal(choices, read.GetProperty("insightViews").Deserialize<Dictionary<string, string>>());
        Assert.Equal(1.5, read.GetProperty("collectionZoom").GetDouble());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("deckLayout").ValueKind);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task A_null_or_empty_map_keeps_saved_views(string map)
    {
        var (_, owner) = await SignInAsync();
        var choices = new Dictionary<string, string> { ["colors"] = "bars" };
        using var first = await SaveViewsAsync(owner, choices);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var response = await SaveViewsAsync(owner, JsonSerializer.Deserialize<JsonElement>(map));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(choices, (await response.Content.ReadFromJsonAsync<UserPreferencesDto>())!.InsightViews);
        Assert.Equal(choices, (await GetAsync(owner)).GetProperty("insightViews").Deserialize<Dictionary<string, string>>());
    }

    [Fact]
    public async Task A_stale_client_replaces_only_the_section_it_sends()
    {
        var (_, owner) = await SignInAsync();
        using var first = await SaveViewsAsync(owner, new { colors = "bars", types = "table" });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var response = await SaveViewsAsync(owner, new { colors = "donut" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expected = new Dictionary<string, string> { ["colors"] = "donut", ["types"] = "table" };
        Assert.Equal(expected, (await response.Content.ReadFromJsonAsync<UserPreferencesDto>())!.InsightViews);
        Assert.Equal(expected, (await GetAsync(owner)).GetProperty("insightViews").Deserialize<Dictionary<string, string>>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"InsightViews":{"types":"bars"}}""")]
    public async Task A_save_between_read_and_write_survives_alongside_the_requested_section(string? stored)
    {
        var (id, owner) = await SignInAsync();
        var saved = await _api.WithDbAsync(async other =>
        {
            await other.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PreferencesJson, stored));
            var race = new BeforeFirstUpdate(async () =>
            {
                var competing = new UserPreferencesDto { InsightViews = new() { ["types"] = "table" } };
                Assert.NotNull(await new PreferencesService(other).ReplaceAsync(id, competing, default));
            });
            using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
                .UseSqlite(other.Database.GetDbConnection()).AddInterceptors(race).Options);
            var request = new UserPreferencesDto { InsightViews = new() { ["colors"] = "bars" } };
            return await new PreferencesService(db).ReplaceAsync(id, request, default);
        });

        var expected = new Dictionary<string, string> { ["types"] = "table", ["colors"] = "bars" };
        Assert.Equal(expected, (await GetAsync(owner)).GetProperty("insightViews").Deserialize<Dictionary<string, string>>());
        Assert.Equal(expected, saved!.InsightViews);
    }

    // SQLite uses a reader for SaveChanges with RETURNING and a non-query for ExecuteUpdate.
    private sealed class BeforeFirstUpdate(Func<Task> save) : DbCommandInterceptor
    {
        private bool _ran;

        private async ValueTask<InterceptionResult<T>> InterleaveAsync<T>(DbCommand command, InterceptionResult<T> result)
        {
            if (!_ran && command.CommandText.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                _ran = true;
                await save();
            }
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) => InterleaveAsync(command, result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) => InterleaveAsync(command, result);
    }

    private async Task<HttpResponseMessage> SaveDisplayAsync(string token, double zoom, bool build)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/preferences")
        {
            Content = JsonContent.Create(new
            {
                collectionLayout = "list",
                collectionGroup = "type",
                collectionZoom = zoom,
                collectionSwapMode = build
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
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
        using var response = await SaveViewsAsync(token, new { colors = "bars" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = Assert.Single((await GetAsync(token)).GetProperty("insightViews").EnumerateObject());
        Assert.Equal(("colors", "bars"), (saved.Name, saved.Value.GetString()));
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

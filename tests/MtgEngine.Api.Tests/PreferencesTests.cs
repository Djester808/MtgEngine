using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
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

    private async Task<HttpResponseMessage> SaveAsync(string token, object body, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/preferences") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await (client ?? _http).SendAsync(request);
    }

    private Task<HttpResponseMessage> SaveViewsAsync(string token, object? views) =>
        SaveAsync(token, new { deckLayout = "list", insightViews = views });

    private async Task<JsonElement> AssertSavedAsync(string token, HttpResponseMessage response, object expected)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        var read = await GetAsync(token);
        var fields = JsonSerializer.SerializeToElement(expected);
        Assert.NotEmpty(fields.EnumerateObject());
        foreach (var field in fields.EnumerateObject())
        {
            Assert.True(JsonElement.DeepEquals(field.Value, answer.GetProperty(field.Name)), $"PUT {field.Name}: {answer}");
            Assert.True(JsonElement.DeepEquals(field.Value, read.GetProperty(field.Name)), $"GET {field.Name}: {read}");
        }
        return read;
    }

    [Theory]
    [InlineData("deckLayout", "list,grid,stacks,free,visual")]
    [InlineData("deckGroup", "none,cmc,type,creature-split,name,subtype,color,color-identity,rarity,artist,set,price,month")]
    [InlineData("deckSort", "cmc,name,price,rarity,added")]
    [InlineData("deckSortDir", "asc,desc")]
    [InlineData("deckDisplay", "full,half,name,text,thumbnail")]
    public async Task Every_deck_view_choice_round_trips_unchanged(string field, string choices)
    {
        var (_, owner) = await SignInAsync();
        foreach (var choice in choices.Split(','))
        {
            var request = new Dictionary<string, string> { [field] = choice };
            using var response = await SaveAsync(owner, request);
            await AssertSavedAsync(owner, response, request);
        }
    }

    [Theory]
    [InlineData("DeckLayout", "List", "tiles")]
    [InlineData("DeckGroup", "Type", "location")]
    [InlineData("DeckSort", "Price", "quantity")]
    [InlineData("DeckSortDir", "Asc", "ascending")]
    [InlineData("DeckDisplay", "Full", "compact")]
    public async Task Invalid_deck_choices_reject_the_whole_save_without_echoing_input(string field, string wrongCase, string unknown)
    {
        var (_, owner) = await SignInAsync();
        var initial = new
        {
            deckLayout = "grid",
            deckGroup = "cmc",
            deckSort = "added",
            deckSortDir = "desc",
            deckDisplay = "half",
            forumSort = "new"
        };
        using var first = await SaveAsync(owner, initial);
        var before = await AssertSavedAsync(owner, first, initial);

        foreach (var invalid in new[] { wrongCase, unknown, "" })
        {
            using var rejected = await SaveAsync(owner, new Dictionary<string, string> { [field] = invalid, ["forumSort"] = "top" });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var body = await rejected.Content.ReadAsStringAsync();
            var errors = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("errors");
            var error = Assert.Single(errors.GetProperty(field).EnumerateArray());
            Assert.Equal($"{field} is not a known value.", error.GetString());
            Assert.DoesNotContain(invalid.Length == 0 ? "\"\"" : invalid, body);
            Assert.True(JsonElement.DeepEquals(before, await GetAsync(owner)));
        }
    }

    [Fact]
    public async Task Deck_zoom_accepts_both_limits_and_rejects_the_whole_save_just_outside_them()
    {
        var (_, owner) = await SignInAsync();
        foreach (var (limit, invalid) in new[] { (0.5, 0.4999), (2.0, 2.0001) })
        {
            var valid = new { deckZoom = limit, deckSwapMode = true };
            using var saved = await SaveAsync(owner, valid);
            await AssertSavedAsync(owner, saved, valid);

            using var rejected = await SaveAsync(owner, new { deckZoom = invalid, deckSwapMode = false });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var errors = (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.Single(errors.GetProperty("DeckZoom").EnumerateArray());
            var read = await GetAsync(owner);
            Assert.Equal(limit, read.GetProperty("deckZoom").GetDouble());
            Assert.True(read.GetProperty("deckSwapMode").GetBoolean());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Omitted_and_null_deck_settings_keep_all_six_choices_but_clear_the_layout(bool build)
    {
        var (_, owner) = await SignInAsync();
        var kept = new
        {
            deckLayout = (string?)null,
            deckGroup = "artist",
            deckSort = "price",
            deckSortDir = "asc",
            deckDisplay = "thumbnail",
            deckZoom = 1.25,
            deckSwapMode = build
        };
        var initial = kept with { deckLayout = "visual" };
        using var first = await SaveAsync(owner, initial);
        await AssertSavedAsync(owner, first, initial);

        using var older = await SaveDisplayAsync(owner, 1.5, !build);
        await AssertSavedAsync(owner, older, kept);

        using var resetLayout = await SaveAsync(owner, new { deckLayout = "grid" });
        await AssertSavedAsync(owner, resetLayout, kept with { deckLayout = "grid" });
        using var nulls = await SaveAsync(owner, new
        {
            deckLayout = (string?)null,
            deckGroup = (string?)null,
            deckSort = (string?)null,
            deckSortDir = (string?)null,
            deckDisplay = (string?)null,
            deckZoom = (double?)null,
            deckSwapMode = (bool?)null
        });
        await AssertSavedAsync(owner, nulls, kept);
    }

    [Fact]
    public async Task Turning_build_off_changes_only_the_deck_switch()
    {
        var (_, owner) = await SignInAsync();
        var initial = new
        {
            deckGroup = "color",
            deckSort = "rarity",
            deckSortDir = "desc",
            deckDisplay = "full",
            deckZoom = 1.75,
            deckSwapMode = true
        };
        using var first = await SaveAsync(owner, initial);
        await AssertSavedAsync(owner, first, initial);
        using var change = await SaveAsync(owner, new { deckSwapMode = false });
        await AssertSavedAsync(owner, change, initial with { deckSwapMode = false });
    }

    [Theory]
    [InlineData("visual")]
    [InlineData("list")]
    [InlineData("legacy-layout")]
    public async Task Old_layouts_read_unchanged_without_copying_collection_settings_to_the_deck(string layout)
    {
        var (id, owner) = await SignInAsync();
        var stored = $$"""
            {"DeckLayout":"{{layout}}","CollectionLayout":"grid","CollectionGroup":"type","CollectionZoom":1.5,"CollectionSwapMode":true}
            """;
        await _api.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PreferencesJson, stored)));

        var read = await GetAsync(owner);
        Assert.Equal(layout, read.GetProperty("deckLayout").GetString());
        Assert.Equal("grid", read.GetProperty("collectionLayout").GetString());
        Assert.Equal("type", read.GetProperty("collectionGroup").GetString());
        Assert.Equal(1.5, read.GetProperty("collectionZoom").GetDouble());
        Assert.True(read.GetProperty("collectionSwapMode").GetBoolean());
        foreach (var field in new[] { "deckGroup", "deckSort", "deckSortDir", "deckDisplay", "deckZoom", "deckSwapMode" })
            Assert.Equal(JsonValueKind.Null, read.GetProperty(field).ValueKind);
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
    [InlineData("colorBalance", "donut,splitBar,table")]
    [InlineData("priceByGroup", "tiles,bars,table")]
    [InlineData("subtypes", "bars,table")]
    [InlineData("deckRarity", "splitBar,bars,donut,table")]
    public async Task Every_insight_view_a_section_offers_is_kept(string section, string views)
    {
        var (_, owner) = await SignInAsync();
        foreach (var view in views.Split(','))
        {
            var insightViews = new Dictionary<string, string> { [section] = view };
            using var response = await SaveViewsAsync(owner, insightViews);
            await AssertSavedAsync(owner, response, new { insightViews });
        }
    }

    [Theory]
    [InlineData("""{"prices":"bars"}""")]
    [InlineData("""{"Colors":"bars"}""")]
    [InlineData("""{"types":"donut"}""")]
    [InlineData("""{"manaCurve":"runningTotal"}""")]
    [InlineData("""{"cardsAdded":"line"}""")]
    [InlineData("""{"valueOverTime":"columns"}""")]
    [InlineData("""{"colorBalance":"bars"}""")]
    [InlineData("""{"priceByGroup":"splitBar"}""")]
    [InlineData("""{"subtypes":"icons"}""")]
    [InlineData("""{"deckRarity":"tiles"}""")]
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

    private static Dictionary<string, string> CollectionViews() => new()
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

    private static Dictionary<string, string> AllViews() => new(CollectionViews())
    {
        ["colorBalance"] = "splitBar",
        ["priceByGroup"] = "tiles",
        ["subtypes"] = "bars",
        ["deckRarity"] = "donut",
    };

    [Fact]
    public async Task All_thirteen_views_round_trip_and_a_collection_only_save_keeps_the_deck_sections()
    {
        var (_, owner) = await SignInAsync();
        var choices = AllViews();
        using var all = await SaveViewsAsync(owner, choices);
        await AssertSavedAsync(owner, all, new { insightViews = choices });

        var collection = CollectionViews();
        collection["manaCurve"] = "line";
        using var older = await SaveViewsAsync(owner, collection);
        choices["manaCurve"] = "line";
        await AssertSavedAsync(owner, older, new { insightViews = choices });
    }

    [Fact]
    public async Task A_fourteenth_section_exceeds_the_count_limit_and_leaves_saved_views_unchanged()
    {
        var (_, owner) = await SignInAsync();
        using var first = await SaveViewsAsync(owner, new { colors = "donut" });
        var before = await AssertSavedAsync(owner, first, new { insightViews = new { colors = "donut" } });

        var oversized = AllViews();
        oversized["extra"] = "table";
        using var rejected = await SaveViewsAsync(owner, oversized);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var errors = (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Contains(
            new MaxLengthAttribute(13).FormatErrorMessage("InsightViews"),
            errors.GetProperty("InsightViews").EnumerateArray().Select(e => e.GetString()));
        Assert.True(JsonElement.DeepEquals(before, await GetAsync(owner)));
    }

    [Fact]
    public async Task An_older_client_that_sends_no_insight_views_is_accepted_and_keeps_the_saved_ones()
    {
        var (_, owner) = await SignInAsync();
        using var response = await SaveDisplayAsync(owner, 1, true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await GetAsync(owner)).GetProperty("insightViews").ValueKind);
        var choices = CollectionViews();
        using var all = await SaveViewsAsync(owner, choices);
        await AssertSavedAsync(owner, all, new { insightViews = choices });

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
    [InlineData("""{"InsightViews":{"types":"bars"},"DeckGroup":"type","DeckSwapMode":true,"DeckZoom":1}""")]
    public async Task A_save_between_read_and_write_preserves_both_deck_changes_and_both_insight_sections(string? stored)
    {
        var (id, owner) = await SignInAsync();
        await _api.WithDbAsync(db => db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PreferencesJson, stored)));
        var race = new BeforeFirstUpdate(async () =>
        {
            using var competing = await SaveAsync(owner, new
            {
                deckGroup = "month",
                deckSwapMode = false,
                insightViews = new { types = "table" }
            });
            Assert.Equal(HttpStatusCode.OK, competing.StatusCode);
        });
        using var host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.ConfigureDbContext<MtgEngineDbContext>(o => o.AddInterceptors(race))));
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var response = await SaveAsync(owner, new { deckZoom = 1.5, insightViews = new { colors = "bars" } }, client);
        await AssertSavedAsync(owner, response, new
        {
            deckGroup = "month",
            deckSwapMode = false,
            deckZoom = 1.5,
            insightViews = new { types = "table", colors = "bars" }
        });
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

    private Task<HttpResponseMessage> SaveDisplayAsync(string token, double zoom, bool build) =>
        SaveAsync(token, new
        {
            collectionLayout = "list",
            collectionGroup = "type",
            collectionZoom = zoom,
            collectionSwapMode = build
        });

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

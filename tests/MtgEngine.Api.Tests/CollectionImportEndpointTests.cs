using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// CSV collection import (#116) through the real pipeline: authentication, ownership, multipart
/// binding, request validation, the Undo headers and the import rate limit.
/// </summary>
public sealed class CollectionImportEndpointTests : IDisposable
{
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public CollectionImportEndpointTests() : this(("RateLimiting:Import:PermitLimit", "100")) { }

    private CollectionImportEndpointTests(params (string Key, string Value)[] settings)
    {
        _api = new ApiFactory(settings);
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(ImportCatalog.Samples());
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private async Task<string> SignInAsync(string username)
    {
        await _api.AddUserAsync(username);
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    private async Task<Guid> CreateCollectionAsync(string token)
    {
        var created = await SendAsync(HttpMethod.Post, "/api/collections", token, JsonContent.Create(new { name = "Binder" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>The fixture as a browser uploads it, with the byte order mark a spreadsheet may add.</summary>
    private static MultipartFormDataContent Upload(string csv)
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        return new MultipartFormDataContent { { file, "file", "export.csv" } };
    }

    private Task<HttpResponseMessage> PreviewAsync(string token, Guid collection, HttpContent content, string query = "") =>
        SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import/preview{query}", token, content);

    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("detail").GetString()!;
    }

    private static object[] Lines(JsonElement preview) =>
        [.. preview.GetProperty("rows").EnumerateArray()
            .Where(r => r.GetProperty("status").GetString() == "matched")
            .Select(r => new
            {
                scryfallId = r.GetProperty("match").GetProperty("scryfallId").GetString(),
                language = r.GetProperty("language").GetString(),
                finish = r.GetProperty("finish").GetString(),
                quantity = r.GetProperty("quantity").GetInt32(),
                condition = r.GetProperty("condition").GetString(),
            })];

    [Fact]
    public async Task A_supplied_import_snapshot_requires_three_nonnegative_counts()
    {
        var token = await SignInAsync("importcounts");
        var collection = await CreateCollectionAsync(token);
        object[] invalid =
        [
            new { foil = 0, etched = 0 },
            new { nonfoil = 0, etched = 0 },
            new { nonfoil = 0, foil = 0 },
            new { nonfoil = -1, foil = 0, etched = 0 },
            new { nonfoil = 0, foil = -1, etched = 0 },
            new { nonfoil = 0, foil = 0, etched = -1 },
        ];
        foreach (var seen in invalid)
        {
            var line = new { scryfallId = ImportCatalog.Id(91), language = "en", finish = "nonfoil", quantity = 1, seen };
            using var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
                JsonContent.Create(new { lines = new[] { line } }));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task A_legacy_set_invalidates_the_preview_and_a_fresh_preview_can_set_the_same_printing()
    {
        var token = await SignInAsync("importseen");
        var collection = await CreateCollectionAsync(token);
        var path = $"/api/collections/{collection}/import";
        async Task<JsonElement> CountsAsync()
        {
            using var preview = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"));
            var body = await preview.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("rows")[0].GetProperty("match").GetProperty("owned");
        }
        Task<HttpResponseMessage> SetAsync(object line) =>
            SendAsync(HttpMethod.Post, path, token, JsonContent.Create(new { lines = new[] { line } }));

        var scryfallId = ImportCatalog.Id(91);
        using var seed = await SetAsync(new { scryfallId, language = "en", finish = "nonfoil", quantity = 2 });
        seed.EnsureSuccessStatusCode();
        var initial = await CountsAsync();
        Assert.Equal(2, initial.GetProperty("nonfoil").GetInt32());
        using var legacy = await SetAsync(new { scryfallId, language = "en", finish = "nonfoil", quantity = 5 });
        legacy.EnsureSuccessStatusCode();
        var line = new { scryfallId, language = "en", finish = "nonfoil", quantity = 1, seen = initial };
        using var stale = await SetAsync(line);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Preview the file again.", await DetailAsync(stale));
        Assert.False(stale.Headers.Contains("X-Compleat-Undo"));
        var fresh = await CountsAsync();
        Assert.Equal(5, fresh.GetProperty("nonfoil").GetInt32());
        using var retry = await SetAsync(line with { seen = fresh });
        retry.EnsureSuccessStatusCode();
        Assert.Equal(1, await CardCountAsync(token));
    }

    private async Task<int> CardCountAsync(string token)
    {
        var list = await SendAsync(HttpMethod.Get, "/api/collections", token);
        using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        return body.RootElement.EnumerateArray().Single().GetProperty("cardCount").GetInt32();
    }

    [Fact]
    public async Task A_preview_upload_reads_a_bom_prefixed_export_and_writes_nothing()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var response = await PreviewAsync(token, collection, Upload(ImportCatalog.Fixture("manabox.csv")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(("manabox", 6), (body.RootElement.GetProperty("source").GetString(), body.RootElement.GetProperty("matched").GetInt32()));
        Assert.Equal(0, await CardCountAsync(token));
    }

    private async Task<CollectionCard> SeedBoltAsync(Guid collection, string note)
    {
        var row = new CollectionCard(collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 1, notes: note);
        await _api.WithDbAsync(db =>
        {
            db.CollectionCards.Add(row);
            return db.SaveChangesAsync();
        });
        return await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_import_note_changes_the_count_and_preserves_the_stored_note_verbatim(string notes)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        // A migrated note may already exceed the edit limit. A blank cell must leave it alone.
        var note = " " + new string('a', 4000) + "\nBinder 3 ";
        var row = await SeedBoltAsync(collection, note);
        var line = new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "nonfoil", quantity = 3, notes };
        var body = JsonContent.Create(new { lines = new[] { line } });
        var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
        Assert.Equal(row.Id, saved.Id);
        Assert.Equal(3, saved.Quantity);
        Assert.Equal(note, saved.Notes);
    }

    [Theory]
    [InlineData(false, "Sol Ring")]
    [InlineData(true, "Lightning Bolt")]
    public async Task Import_rejects_an_overflow_between_file_lines_or_with_a_stored_note_without_saving_any_line(bool stored, string name)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        var row = await SeedBoltAsync(collection, "binder");
        var first = new { scryfallId = ImportCatalog.Id(91), language = "en", finish = "nonfoil", quantity = 2, notes = "ring" };
        var addition = first with { scryfallId = stored ? ImportCatalog.Bolt : first.scryfallId, finish = "foil", notes = new string('x', 4000) };
        var body = JsonContent.Create(new { lines = new[] { first, addition } });

        var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"The joined note of {name} is longer than 4,000 characters. Shorten one of them.", await DetailAsync(response));
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equivalent(row, await _api.WithDbAsync(db => db.CollectionCards.SingleAsync()), strict: true);
        Assert.False(await _api.WithDbAsync(db => db.CollectionUndos.AnyAsync()));
        Assert.False(await _api.WithDbAsync(db => db.CollectionCardEvents.AnyAsync()));
    }

    [Fact]
    public async Task A_commit_offers_an_hour_of_undo_and_undo_empties_the_collection_again()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        using var preview = JsonDocument.Parse(await (await PreviewAsync(token, collection, Upload(ImportCatalog.Fixture("archidekt.csv")))).Content.ReadAsStringAsync());

        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Lines(preview.RootElement) }));

        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        Assert.Equal("import", Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Kind")));
        Assert.Equal(collection.ToString(), Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Collections")));
        var expires = DateTime.Parse(Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Expires")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(_api.UndoClock.GetUtcNow().UtcDateTime.AddHours(1), expires);
        using var result = JsonDocument.Parse(await commit.Content.ReadAsStringAsync());
        Assert.Equal((5, 7), (result.RootElement.GetProperty("created").GetInt32(), result.RootElement.GetProperty("copies").GetInt32()));
        Assert.Equal(7, await CardCountAsync(token));

        var undo = await SendAsync(HttpMethod.Post, "/api/collections/undo/" + Assert.Single(commit.Headers.GetValues("X-Compleat-Undo")), token, JsonContent.Create(new { }));

        Assert.True(undo.IsSuccessStatusCode, undo.StatusCode.ToString());
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task Import_needs_a_signed_in_owner()
    {
        var owner = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(owner);
        var stranger = await SignInAsync("jace");

        Assert.Equal(HttpStatusCode.Unauthorized, (await PreviewAsync(null!, collection, Upload("Count,Name\n1,Sol Ring\n"))).StatusCode);
        var foreign = await PreviewAsync(stranger, collection, Upload("Count,Name\n1,Sol Ring\n"));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("Collection not found.", await DetailAsync(foreign));
        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", stranger, JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 } } }));
        Assert.Equal(HttpStatusCode.NotFound, commit.StatusCode);
    }

    [Fact]
    public async Task A_preview_without_a_file_or_with_an_unknown_source_is_a_400()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var empty = await PreviewAsync(token, collection, new MultipartFormDataContent { { new StringContent("x"), "note" } });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal("Choose a file to import.", await DetailAsync(empty));
        var source = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=deckbox");
        Assert.Equal(HttpStatusCode.BadRequest, source.StatusCode);
        var named = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=tcgplayer");
        Assert.Equal(HttpStatusCode.BadRequest, named.StatusCode);
        Assert.Equal("This file has no Quantity column.", await DetailAsync(named));
        Assert.Equal(HttpStatusCode.OK, (await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=moxfield")).StatusCode);
    }

    [Theory]
    [InlineData("galaxy", 1, "en")]
    [InlineData("foil", 0, "en")]
    [InlineData("foil", 10000, "en")]
    [InlineData("foil", 1, "english-language")]
    public async Task A_commit_line_out_of_bounds_is_a_400_before_anything_is_written(string finish, int quantity, string language)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
            JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language, finish, quantity } } }));

        Assert.Equal(HttpStatusCode.BadRequest, commit.StatusCode);
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task A_commit_of_more_than_5000_lines_or_none_is_a_400()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        var line = new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 };

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Enumerable.Repeat(line, 5001) }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Array.Empty<object>() }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Enumerable.Repeat(line, 5000) }))).StatusCode);
    }

    [Fact]
    public async Task Preview_and_commit_share_the_import_rate_limit()
    {
        using var limited = new CollectionImportEndpointTests(("RateLimiting:Import:PermitLimit", "2"));
        var token = await limited.SignInAsync("liliana");
        var collection = await limited.CreateCollectionAsync(token);

        Assert.Equal(HttpStatusCode.OK, (await limited.PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await limited.SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
            JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 } } }))).StatusCode);
        var third = await limited.PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"));

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
    }
}

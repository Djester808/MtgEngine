using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Race deck writes on separate SQLite connections.</summary>
public abstract class DeckWriteLockTest : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}.db");
    private readonly ApiFactory _api = new();
    private protected readonly WebApplicationFactory<Program> _host;
    private protected readonly HttpClient _http;
    private protected readonly WriteOverlap _overlap = new();

    private protected DeckWriteLockTest()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={_file};Pooling=False").AddInterceptors(_overlap));
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
    }

    private protected async Task LoginAsync()
    {
        var user = new User { Username = "owner", Email = "owner@example.test", PasswordHash = PasswordHasher.Hash(ApiFactory.Password) };
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }
}

/// <summary>Race DeckLibraryService and CollectionService writes on separate SQLite connections.</summary>
[Trait("Scope", "Deck")]
public sealed class DeckLibraryLockTests : DeckWriteLockTest
{
    private const string Folders = "/api/decks/folders";

    [Fact]
    public async Task Concurrent_creates_of_the_same_name_return_created_and_conflict_and_leave_one_folder()
    {
        await LoginAsync();
        Task<HttpResponseMessage> Create() => _http.PostAsJsonAsync(Folders, new { name = "Games" });
        var responses = await _overlap.RaceAsync(Create, Create);
        Assert.Equal(HttpStatusCode.Created, responses[0].StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, responses[1].StatusCode);
        Assert.Equal("A folder already has that name.", (await responses[1].Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        var folder = Assert.Single((await _http.GetFromJsonAsync<JsonElement>(Folders)).EnumerateArray());
        Assert.Equal("Games", folder.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Assigning_a_category_during_its_deletion_leaves_no_row_with_its_id(bool deleteFirst)
    {
        await LoginAsync();
        async Task<Guid> CreateAsync(string path)
        {
            using var response = await _http.PostAsJsonAsync(path, new { name = "Combo" });
            return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        var deckId = await CreateAsync("/api/decks");
        var categories = $"/api/decks/{deckId}/categories";
        var categoryId = await CreateAsync(categories);
        var row = new CollectionCard(deckId, Guid.NewGuid().ToString(), null);
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        db.CollectionCards.Add(row);
        await db.SaveChangesAsync();

        Task<HttpResponseMessage> Assign() => _http.PutAsJsonAsync($"{categories}/cards", new { cardIds = new[] { row.Id }, categoryIds = new[] { categoryId } });
        Task<HttpResponseMessage> Delete() => _http.DeleteAsync($"{categories}/{categoryId}");
        var responses = deleteFirst ? await _overlap.RaceAsync(Delete, Assign) : await _overlap.RaceAsync(Assign, Delete);

        Assert.Equal(HttpStatusCode.NoContent, responses[deleteFirst ? 0 : 1].StatusCode);
        var assign = responses[deleteFirst ? 1 : 0];
        Assert.Equal(deleteFirst ? HttpStatusCode.NotFound : HttpStatusCode.NoContent, assign.StatusCode);
        if (deleteFirst)
            Assert.Equal("Category not found", (await assign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Empty((await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == row.Id)).CategoryIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Moving_into_a_folder_during_deletion_leaves_the_deck_unfiled(bool deleteFirst)
    {
        await LoginAsync();
        async Task<Guid> CreateAsync(string path)
        {
            using var response = await _http.PostAsJsonAsync(path, new { name = "Games" });
            return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        var folderId = await CreateAsync(Folders);
        var deck = $"/api/decks/{await CreateAsync("/api/decks")}";
        Task<HttpResponseMessage> Move() => _http.PutAsJsonAsync(deck, new { folderId });
        Task<HttpResponseMessage> Delete() => _http.DeleteAsync($"{Folders}/{folderId}");
        var responses = deleteFirst ? await _overlap.RaceAsync(Delete, Move) : await _overlap.RaceAsync(Move, Delete);
        Assert.Equal(HttpStatusCode.NoContent, responses[deleteFirst ? 0 : 1].StatusCode);
        var move = responses[deleteFirst ? 1 : 0];
        Assert.Equal(deleteFirst ? HttpStatusCode.NotFound : HttpStatusCode.OK, move.StatusCode);
        if (deleteFirst)
            Assert.Equal("Folder not found", (await move.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Empty((await _http.GetFromJsonAsync<JsonElement>(Folders)).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, (await _http.GetFromJsonAsync<JsonElement>(deck)).GetProperty("folderId").ValueKind);
    }
}

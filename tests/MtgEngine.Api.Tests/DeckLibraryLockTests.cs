using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Race DeckLibraryService and CollectionService writes on separate SQLite connections.</summary>
[Trait("Scope", "Deck")]
public sealed class DeckLibraryLockTests : IDisposable
{
    private const string Folders = "/api/decks/folders";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}.db");
    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly WriteOverlap _overlap = new();

    public DeckLibraryLockTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={_file};Pooling=False").AddInterceptors(_overlap));
            // The host's own catalogue never loads, and a deck copy waits for it.
            services.AddSingleton<ICardLookup, LoadedCatalogue>();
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

    private sealed class LoadedCatalogue : StubScryfallService;

    private async Task LoginAsync()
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

    // Hold the first uncommitted write until the other request reaches BEGIN on its own connection.
    private sealed class WriteOverlap : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource<DbConnection> _writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<DbConnection> _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _armed;

        public async Task<HttpResponseMessage[]> RaceAsync(Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
        {
            _armed = true;
            var pending = first();
            var writer = await _writing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var responses = await Task.WhenAll(pending, second());
            Assert.NotSame(writer, await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            return responses;
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (_writing.Task.IsCompleted)
                _waiting.TrySetResult(connection);
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && _writing.TrySetResult(transaction.Connection!))
                await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task Concurrent_copies_of_one_post_with_the_same_id_share_one_deck()
    {
        await LoginAsync();
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        var deck = new Collection("author", "Storm", isDeck: true);
        var post = new ForumPost { AuthorId = deck.UserId, AuthorUsername = "author", DeckId = deck.Id };
        db.AddRange(deck, post);
        await db.SaveChangesAsync();
        var copyId = Guid.NewGuid();
        Task<HttpResponseMessage> Copy() => _http.PostAsJsonAsync($"/api/forum/{post.Id}/copy", new { copyId });
        var responses = await _overlap.RaceAsync(Copy, Copy);
        Assert.Equal(HttpStatusCode.Created, responses[0].StatusCode);
        Assert.Equal(HttpStatusCode.OK, responses[1].StatusCode);
        var id = await db.Collections.Where(d => d.Id != deck.Id).Select(d => d.Id).SingleAsync();
        foreach (var response in responses)
            Assert.Equal(id, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
    }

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

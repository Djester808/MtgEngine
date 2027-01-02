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
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>
/// #1077: bulk remove takes an optional finish, so a filtered view removes only the finish it
/// shows. Each test goes through the real pipeline over a SQLite file.
/// </summary>
public sealed class CollectionBulkFinishRemoveEndpointTests : IAsyncLifetime, IDisposable
{
    private const string NoCopy = "Some selected cards have no copy in that finish. Reload and try again.";
    private static readonly DateTime Added = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly string[] Finishes = ["nonfoil", "foil", "etched"];

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("bulk-finish-");
    private readonly ApiFactory _api = new();
    private readonly AiFakes.Cards _cards = new();
    private readonly Gate _gate = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly StorageLocation _box = new() { Name = "Box A" };
    private Guid _collection;

    public CollectionBulkFinishRemoveEndpointTests()
    {
        foreach (var oracle in new[] { "mixed", "only", "other" })
            _cards.ById[oracle] = new CardDefinition { OracleId = oracle, Name = oracle, Prices = new CardPrices { Usd = 1m, UsdFoil = 10m, UsdEtched = 100m } };
        var file = Path.Combine(_folder.FullName, "bulk.db");
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={file};Pooling=False").AddInterceptors(_gate));
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_cards);
            // The five-second Undo must not depend on how busy the machine is.
            services.Replace(ServiceDescriptor.Scoped(sp => ActivatorUtilities.CreateInstance<CollectionMetadataService>(sp, _api.UndoClock)));
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public async Task InitializeAsync()
    {
        await SignInAsync("Owner");
        var created = await SendAsync("/api/collections", new { name = "Binder" });
        _collection = (await JsonAsync(created)).GetProperty("id").GetGuid();
        await WithDbAsync(async db =>
        {
            _box.UserId = (await db.Collections.SingleAsync(c => c.Id == _collection)).UserId;
            db.StorageLocations.Add(_box);
            return await db.SaveChangesAsync();
        });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        _folder.Delete(recursive: true);
    }

    [Theory]
    [InlineData("nonfoil")]
    [InlineData("foil")]
    [InlineData("etched")]
    public async Task Only_the_named_finish_leaves_and_an_emptied_row_goes(string finish)
    {
        var mixed = await SeedAsync("mixed", 2, 3, 4);
        var only = await SeedAsync("only", finish == "nonfoil" ? 5 : 0, finish == "foil" ? 5 : 0, finish == "etched" ? 5 : 0);
        var untouched = await SeedAsync("other", 1, 1, 1);
        var taken = Count(mixed, finish);

        var body = await JsonAsync(await RemoveAsync(finish, mixed.Id, only.Id));

        Assert.Equal(2, body.GetProperty("affected").GetInt32());
        Assert.Equal(taken + 5, body.GetProperty("copiesRemoved").GetInt32());
        var changes = body.GetProperty("changes");
        Assert.Equal([only.Id], changes.GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        var shown = Assert.Single(changes.GetProperty("rows").EnumerateArray());
        Assert.Equal(mixed.Id, shown.GetProperty("id").GetGuid());
        Assert.Equal(2, changes.GetProperty("summary").GetProperty("totalRows").GetInt32());
        Assert.Equal(12 - taken, changes.GetProperty("summary").GetProperty("valuation").GetProperty("copies").GetInt32());

        var rows = await RowsAsync();
        Assert.Equal([mixed.Id, untouched.Id], rows.Keys.Order().OrderBy(id => id != mixed.Id));
        var kept = rows[mixed.Id];
        foreach (var other in Finishes)
            Assert.Equal(other == finish ? 0 : Count(mixed, other), Count(kept, other));
        Assert.Equal(Finishes.Where(f => f != finish).Order(), CollectionFinishData.All(kept).Keys.Order());
        foreach (var other in Finishes.Where(f => f != finish))
            Assert.Equal([$"{other}-tag"], CollectionFinishData.All(kept)[other].Tags!);
        Assert.Equal((mixed.TagsJson, "LP", _box.Id, "from the draft", Added, 7.5m),
            (kept.TagsJson, kept.Condition, kept.StorageLocationId!.Value, kept.Notes, kept.AddedAt, kept.PurchasePrice!.Value));

        var events = await EventsAsync();
        Assert.Equal(2, events.Length);
        var left = events.Single(e => e.OracleId == "mixed");
        Assert.Equal(CollectionCardEventType.QuantityChanged, left.EventType);
        Assert.Equal(Deltas(finish, -taken), (left.QuantityDelta, left.QuantityFoilDelta, left.QuantityEtchedDelta));
        Assert.Equal((kept.Quantity, kept.QuantityFoil, kept.QuantityEtched), (left.QuantityAfter, left.QuantityFoilAfter, left.QuantityEtchedAfter));
        var gone = events.Single(e => e.OracleId == "only");
        Assert.Equal(CollectionCardEventType.Removed, gone.EventType);
        Assert.Equal(Deltas(finish, -5), (gone.QuantityDelta, gone.QuantityFoilDelta, gone.QuantityEtchedDelta));
    }

    [Fact]
    public async Task One_undo_restores_exactly_what_left_and_a_second_is_refused()
    {
        var mixed = await SeedAsync("mixed", 2, 3, 4);
        var only = await SeedAsync("only", 0, 5, 0);
        var before = await StateAsync();
        var token = (await JsonAsync(await RemoveAsync("foil", mixed.Id, only.Id))).GetProperty("undoToken").GetGuid();
        Assert.NotEqual(before, await StateAsync());

        var undo = await UndoAsync(token);

        Assert.Equal(HttpStatusCode.NoContent, undo.StatusCode);
        Assert.Equal(before, await StateAsync());
        var back = (await EventsAsync()).Where(e => e.QuantityFoilDelta > 0).ToDictionary(e => e.OracleId);
        Assert.Equal((CollectionCardEventType.QuantityChanged, 0, 3, 0), (back["mixed"].EventType, back["mixed"].QuantityDelta, back["mixed"].QuantityFoilDelta, back["mixed"].QuantityEtchedDelta));
        Assert.Equal((CollectionCardEventType.Added, 5), (back["only"].EventType, back["only"].QuantityFoilDelta));

        var again = await UndoAsync(token);

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("The undo window has ended.", await DetailAsync(again));
        Assert.Equal(before, await StateAsync());
        Assert.Equal(4, (await EventsAsync()).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_in_between_refuses_the_whole_undo(bool readdTheRemovedCard)
    {
        var mixed = await SeedAsync("mixed", 2, 3, 0);
        var only = await SeedAsync("only", 0, 5, 0);
        var token = (await JsonAsync(await RemoveAsync("foil", mixed.Id, only.Id))).GetProperty("undoToken").GetGuid();
        if (readdTheRemovedCard)
            await SeedAsync("only", 0, 1, 0);
        else
            await WithDbAsync(db => db.CollectionCards.Where(c => c.Id == mixed.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Notes, "newer")));
        var changed = await StateAsync();

        var undo = await UndoAsync(token);

        Assert.Equal(HttpStatusCode.Conflict, undo.StatusCode);
        Assert.Equal(readdTheRemovedCard
            ? "These printings changed after removal. Undo could not restore them safely."
            : "These cards changed after the bulk edit. Undo would overwrite newer work.", await DetailAsync(undo));
        Assert.Equal(changed, await StateAsync());
    }

    [Fact]
    public async Task A_stale_seen_refuses_the_whole_removal()
    {
        var mixed = await SeedAsync("mixed", 2, 3, 0);
        var only = await SeedAsync("only", 0, 5, 0);
        var before = await StateAsync();

        var response = await SendAsync(BulkPath, new
        {
            cardIds = new[] { mixed.Id, only.Id },
            action = "remove",
            finish = "foil",
            seen = new[] { Seen(2, 3, 0), Seen(0, 4, 0) },
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Some cards changed. Reload and try again.", await DetailAsync(response));
        await AssertNothingWrittenAsync(before);
    }

    [Fact]
    public async Task A_row_with_no_copy_of_the_finish_refuses_the_whole_removal()
    {
        var mixed = await SeedAsync("mixed", 2, 3, 0);
        var only = await SeedAsync("only", 5, 0, 0);
        var before = await StateAsync();

        var response = await RemoveAsync("foil", mixed.Id, only.Id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(NoCopy, await DetailAsync(response));
        await AssertNothingWrittenAsync(before);
    }

    [Fact]
    public async Task Someone_elses_collection_is_not_found_and_keeps_its_copies()
    {
        var row = await SeedAsync("mixed", 2, 3, 0);
        var before = await StateAsync();
        await SignInAsync("Stranger");

        var response = await RemoveAsync("foil", row.Id);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Collection not found.", await DetailAsync(response));
        await AssertNothingWrittenAsync(before);
    }

    [Theory]
    [InlineData("shiny")]
    [InlineData("regular")]
    [InlineData("")]
    [InlineData("foil-and-etched")]
    public async Task An_unknown_finish_is_a_400_with_a_fixed_text(string finish)
    {
        var row = await SeedAsync("mixed", 2, 3, 4);
        var before = await StateAsync();

        var response = await RemoveAsync(finish, row.Id);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Choose nonfoil, foil or etched.", await RefusalAsync(response, finish));
        await AssertNothingWrittenAsync(before);
    }

    /// <summary>The text of a 400: <c>detail</c>, or the one model-binding error of a value too long to bind.</summary>
    private static async Task<string?> RefusalAsync(HttpResponseMessage response, string finish)
    {
        var problem = await JsonAsync(response);
        return finish.Length > 8
            ? problem.GetProperty("errors").EnumerateObject().Single().Value.EnumerateArray().Single().GetString()
            : problem.GetProperty("detail").GetString();
    }

    private async Task<Guid> CreateAsync(string path, string name) =>
        (await JsonAsync(await SendAsync(path, new { name }))).GetProperty("id").GetGuid();

    [Fact]
    public async Task Two_removals_of_one_finish_at_once_take_it_once()
    {
        var row = await SeedAsync("mixed", 2, 3, 0);
        _gate.Hold(2);

        var responses = await Task.WhenAll(RemoveAsync("foil", row.Id), RemoveAsync("foil", row.Id));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        Assert.Equal(NoCopy, await DetailAsync(responses.Single(r => !r.IsSuccessStatusCode)));
        var kept = (await RowsAsync())[row.Id];
        Assert.Equal((2, 0), (kept.Quantity, kept.QuantityFoil));
        Assert.Single(await EventsAsync());
        Assert.Equal(1, await WithDbAsync(db => db.CollectionUndos.CountAsync()));
    }

    [Fact]
    public async Task Without_a_finish_the_whole_row_goes_and_the_answer_keeps_its_fields()
    {
        var row = await SeedAsync("mixed", 2, 3, 4);

        var body = await JsonAsync(await SendAsync(BulkPath, new { cardIds = new[] { row.Id }, action = "remove" }));

        Assert.Equal(["undoToken", "expiresAt", "affected", "changes"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal([row.Id], body.GetProperty("changes").GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Empty(await RowsAsync());
    }

    [Theory]
    [InlineData("tag")]
    [InlineData("untag")]
    [InlineData("condition")]
    [InlineData("location")]
    [InlineData("deck move")]
    [InlineData("deck remove")]
    [InlineData("move")]
    [InlineData("single move")]
    [InlineData("merge")]
    public async Task A_finish_where_none_is_supported_is_refused_and_nothing_changes(string place) =>
        await AssertRefusedAsync(place, "foil", "A finish can be chosen only for a collection bulk remove.");

    [Theory]
    [InlineData("tag", "regular")]
    [InlineData("untag", "regular")]
    [InlineData("condition", "regular")]
    [InlineData("location", "regular")]
    [InlineData("deck move", "regular")]
    [InlineData("deck remove", "regular")]
    [InlineData("move", "regular")]
    [InlineData("single move", "regular")]
    [InlineData("merge", "regular")]
    [InlineData("tag", "foil-and-etched")]
    [InlineData("untag", "foil-and-etched")]
    [InlineData("condition", "foil-and-etched")]
    [InlineData("location", "foil-and-etched")]
    [InlineData("deck move", "foil-and-etched")]
    [InlineData("deck remove", "foil-and-etched")]
    [InlineData("move", "foil-and-etched")]
    [InlineData("single move", "foil-and-etched")]
    [InlineData("merge", "foil-and-etched")]
    public async Task An_unknown_finish_gets_the_same_400_where_none_is_supported(string place, string finish) =>
        await AssertRefusedAsync(place, finish, "Choose nonfoil, foil or etched.");

    /// <summary>
    /// Sends a request that would change the seeded row without <paramref name="finish"/>, and
    /// expects the 400 and every row, event and Undo as before.
    /// </summary>
    private async Task AssertRefusedAsync(string place, string finish, string expected)
    {
        var deck = place.StartsWith("deck", StringComparison.Ordinal);
        var source = deck ? await CreateAsync("/api/decks", "Deck") : _collection;
        var target = place is "move" or "single move" or "merge" ? await CreateAsync("/api/collections", "Other") : Guid.Empty;
        if (target != Guid.Empty)
            await SeedAsync("other", 1, 0, 1, target);
        var row = await SeedAsync("mixed", 2, 3, 0, source);
        var cardIds = new[] { row.Id };
        var (path, body) = place switch
        {
            "tag" => (BulkPath, (object)new { cardIds, action = "tag", tag = "trade", finish }),
            "untag" => (BulkPath, new { cardIds, action = "untag", tag = "keep", finish }),
            "condition" => (BulkPath, new { cardIds, action = "condition", condition = "NM", finish }),
            "location" => (BulkPath, new { cardIds, action = "location", finish }),
            "deck move" => ($"/api/decks/{source}/cards/bulk", new { cardIds, action = "move", board = "side", finish }),
            "deck remove" => ($"/api/decks/{source}/cards/bulk", new { cardIds, action = "remove", finish }),
            "single move" => ($"/api/collections/{source}/cards/{row.Id}/move", new { targetCollectionId = target, finish }),
            "merge" => ($"/api/collections/{target}/merge", new { sourceCollectionId = source, deleteSource = true, finish }),
            _ => ($"/api/collections/{source}/cards/move", new { targetCollectionId = target, cardIds, finish }),
        };
        var before = await StateAsync();
        var collections = await CollectionsAsync();

        var response = await SendAsync(path, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, await RefusalAsync(response, finish));
        await AssertNothingWrittenAsync(before);
        Assert.Equal(collections, await CollectionsAsync());

        Task<string> CollectionsAsync() => WithDbAsync(async db => JsonSerializer.Serialize(
            await db.Collections.AsNoTracking().Where(c => c.Id == source || c.Id == target).OrderBy(c => c.Id).ToArrayAsync()));
    }

    /// <summary>Holds write transactions until every request of a race has reached one.</summary>
    private sealed class Gate : DbTransactionInterceptor
    {
        private TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiting;

        public void Hold(int requests) => _waiting = requests;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _waiting) > 0)
            {
                if (Interlocked.Decrement(ref _waiting) == 0)
                    _all.SetResult();
                await _all.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            }
            return result;
        }
    }

    private string BulkPath => $"/api/collections/{_collection}/cards/bulk";

    private Task<HttpResponseMessage> RemoveAsync(string finish, params Guid[] cardIds) =>
        SendAsync(BulkPath, new { cardIds, action = "remove", finish });

    private Task<HttpResponseMessage> UndoAsync(Guid token) => SendAsync($"/api/collections/undo/{token}", null);

    private static object Seen(int quantity, int quantityFoil, int quantityEtched) =>
        new { board = "main", quantity, quantityFoil, quantityEtched };

    private static int Count(CollectionCard row, string finish) => CollectionFinishData.Quantity(row, finish);

    private static (int, int, int) Deltas(string finish, int delta) =>
        (finish == "nonfoil" ? delta : 0, finish == "foil" ? delta : 0, finish == "etched" ? delta : 0);

    private async Task<CollectionCard> SeedAsync(string oracle, int quantity, int quantityFoil, int quantityEtched, Guid? collection = null)
    {
        var row = new CollectionCard(collection ?? _collection, oracle, $"{oracle}-print", quantity, quantityFoil)
        {
            QuantityEtched = quantityEtched,
            Notes = "from the draft",
            Condition = "LP",
            PurchasePrice = 7.5m,
            PurchaseCurrency = "USD",
            TagsJson = """["keep"]""",
            StorageLocationId = _box.Id,
            AddedAt = Added,
            PriceUsdAtAdd = 1m,
            PriceUsdFoilAtAdd = 2m,
            PriceUsdEtchedAtAdd = 3m,
        };
        foreach (var finish in Finishes.Where(f => Count(row, f) > 0))
            CollectionFinishData.Write(row, finish, new("LP", 7.5m, "USD", [$"{finish}-tag"], Added, 1m));
        await WithDbAsync(db =>
        {
            db.CollectionCards.Add(row);
            return db.SaveChangesAsync();
        });
        return row;
    }

    private async Task<T> WithDbAsync<T>(Func<MtgEngineDbContext, Task<T>> run)
    {
        using var scope = _host.Services.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>());
    }

    private Task<Dictionary<Guid, CollectionCard>> RowsAsync() =>
        WithDbAsync(db => db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == _collection).ToDictionaryAsync(c => c.Id));

    private Task<CollectionCardEvent[]> EventsAsync() => WithDbAsync(db => db.CollectionCardEvents.AsNoTracking().ToArrayAsync());

    /// <summary>Every stored field of every row, to compare before and after.</summary>
    private async Task<string> StateAsync() =>
        JsonSerializer.Serialize((await WithDbAsync(db => db.CollectionCards.AsNoTracking().ToArrayAsync())).OrderBy(r => r.Id).Select(r => new
        {
            r.Id,
            r.CollectionId,
            r.OracleId,
            r.ScryfallId,
            r.Quantity,
            r.QuantityFoil,
            r.QuantityEtched,
            r.Notes,
            r.Condition,
            r.PurchasePrice,
            r.PurchaseCurrency,
            r.TagsJson,
            r.FinishMetadataJson,
            r.StorageLocationId,
            r.AddedAt,
            r.PriceUsdAtAdd,
            r.PriceUsdFoilAtAdd,
            r.PriceUsdEtchedAtAdd,
            r.Board,
            r.Language,
        }));

    private async Task AssertNothingWrittenAsync(string before)
    {
        Assert.Equal(before, await StateAsync());
        Assert.Empty(await EventsAsync());
        Assert.Equal(0, await WithDbAsync(db => db.CollectionUndos.CountAsync()));
    }

    private sealed record TokenBody(string Token);
    private string? _token;

    private async Task SignInAsync(string name)
    {
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
            db.Users.Add(new User { Username = name.ToLowerInvariant(), Email = $"{name}@example.test", PasswordHash = PasswordHasher.Hash(ApiFactory.Password) });
            await db.SaveChangesAsync();
        }
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = name, password = ApiFactory.Password }));
        _token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private Task<HttpResponseMessage> SendAsync(string path, object? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (_token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return _http.SendAsync(request);
    }

    private static Task<JsonElement> JsonAsync(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> DetailAsync(HttpResponseMessage response) => (await JsonAsync(response)).GetProperty("detail").GetString();
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

[Trait("Scope", "Deck")]
public sealed class PublishedDeckCopyTests : IDisposable
{
    private const string Oracle = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Pin = "11111111-1111-1111-1111-111111111111";
    private const string Cover = "https://cards.scryfall.io/art_crop/front/a.jpg";
    private readonly ApiFactory _api = new(("RateLimiting:ForumWrite:PermitLimit", "100"));
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly IServiceScope _scope;
    private readonly MtgEngineDbContext _db;
    private readonly Catalogue _catalogue = new();
    private readonly Guid _copyId = Guid.NewGuid();
    private readonly Collection _deck = new(Guid.NewGuid().ToString(), "Storm", isDeck: true);
    private readonly ForumPost _post = new() { AuthorUsername = "author", Description = "Forum text" };
    private string Path => $"/api/forum/{_post.Id}/copy";

    private sealed class Catalogue : StubScryfallService, ICardLookup
    {
        public List<string> Reads { get; } = [];
        public bool Ready { get; set; } = true;
        public Action? OnRead { get; set; }

        public Task<bool> WaitReadyAsync(CancellationToken ct) => Task.FromResult(Ready);

        public Task<CardDefinition?> GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct = default) =>
            Lookup(scryfallId, scryfallId == Pin ? new CardPrices { Usd = 2, UsdFoil = 3, UsdEtched = 4 } : null);

        public Task<CardDefinition?> GetLocalByOracleIdAsync(string oracleId, CancellationToken ct = default) =>
            Lookup(oracleId, oracleId == Oracle ? new CardPrices { Usd = 5 } : null);

        private Task<CardDefinition?> Lookup(string id, CardPrices? prices)
        {
            Reads.Add(id);
            OnRead?.Invoke();
            return Task.FromResult(prices is null ? null : new CardDefinition { OracleId = Oracle, Prices = prices });
        }
    }

    public PublishedDeckCopyTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ICardLookup>(_catalogue)));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        _scope = _host.Services.CreateScope();
        _db = _scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        _post.DeckId = _deck.Id;
        _post.AuthorId = _deck.UserId;
        _db.AddRange(_deck, _post);
    }

    public void Dispose()
    {
        _scope.Dispose();
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private async Task<string> LoginAsync(string username = "reader")
    {
        var id = (await _api.AddUserAsync(username)).Id.ToString();
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username, password = ApiFactory.Password });
        var body = await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return id;
    }

    private Task<HttpResponseMessage> Copy() => _http.PostAsJsonAsync(Path, new { copyId = _copyId });

    private async Task<DuplicateDeckDto> CreateAsync()
    {
        await _db.SaveChangesAsync();
        using var response = await Copy();
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<DuplicateDeckDto>())!;
        Assert.Equal($"/api/decks/{dto.Id}", response.Headers.Location!.AbsolutePath, ignoreCase: true);
        Assert.Null(dto.FolderId);
        return dto;
    }

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(detail, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
    }

    private Guid Category(int position, string name)
    {
        return _db.Add(new DeckCategory { DeckId = _deck.Id, Position = position, Name = name, NameKey = name.ToUpperInvariant() }).Entity.Id;
    }

    [Fact]
    public async Task Public_fields_and_ordered_categories_have_new_ids_including_empty_categories()
    {
        var reader = await LoginAsync();
        _deck.Format = "commander";
        _deck.CommanderOracleId = Oracle;
        _deck.SecondaryCommanderOracleId = Guid.NewGuid().ToString();
        _deck.CoverUri = Cover;
        var mana = Category(1, "Mana");
        var draw = Category(0, "Draw");
        var empty = Category(2, "Empty");
        foreach (var board in new[] { "main", "side", "maybe" })
            _db.Add(new CollectionCard(_deck.Id, Oracle, Pin, 1, 2, board: board) { QuantityEtched = 3, CategoryIds = [mana, draw] });
        _db.Add(new CollectionCard(_deck.Id, Oracle, quantity: 0));
        var dto = await CreateAsync();
        var deck = await _db.Collections.Include(d => d.Categories).Include(d => d.Cards).AsSplitQuery().SingleAsync(d => d.Id == dto.Id);
        Assert.Equal("Storm (Copy)", dto.Name);
        Assert.Equal(dto.Name, deck.Name);
        Assert.Equal(reader, deck.UserId);
        Assert.True(deck.IsDeck);
        Assert.Equal("commander", deck.Format);
        Assert.Equal(Oracle, deck.CommanderOracleId);
        Assert.Equal(_deck.SecondaryCommanderOracleId, deck.SecondaryCommanderOracleId);
        Assert.Equal(Cover, deck.CoverUri);
        var categories = deck.Categories.OrderBy(c => c.Position).ToArray();
        Assert.Equal(["Draw", "Mana", "Empty"], categories.Select(c => c.Name));
        Assert.All(categories, c => Assert.DoesNotContain(c.Id, new[] { draw, mana, empty }));
        Assert.Equal(["main", "maybe", "side"], deck.Cards.Select(c => c.Board).Order());
        Assert.All(deck.Cards, row =>
        {
            Assert.Equal((Oracle, Pin, 1, 2, 3), (row.OracleId, row.ScryfallId, row.Quantity, row.QuantityFoil, row.QuantityEtched));
            Assert.Equal(new[] { categories[1].Id, categories[0].Id }, row.CategoryIds);
        });
        Assert.Equal([Pin], _catalogue.Reads);
    }

    [Fact]
    public async Task Private_fields_stay_on_the_original_even_when_the_author_copies()
    {
        _deck.UserId = _post.AuthorId = await LoginAsync("author");
        _deck.FolderId = _db.Add(new DeckFolder { UserId = _deck.UserId, Name = "Mine", NameKey = "MINE" }).Entity.Id;
        _deck.Description = "Private";
        _deck.Notes = "Deck notes";
        _deck.Tags = ["deck"];
        var box = new StorageLocation { Name = "Box", UserId = _deck.UserId };
        _db.Add(box);
        var source = new CollectionCard(_deck.Id, Oracle, quantityFoil: 1, notes: "Row notes")
        {
            Condition = "NM",
            Language = "de",
            PurchasePrice = 9,
            PurchaseCurrency = "EUR",
            PriceUsdAtAdd = 11,
            PriceUsdFoilAtAdd = 12,
            PriceUsdEtchedAtAdd = 13,
            TagsJson = "[\"secret\"]",
            AddedAt = DateTime.UnixEpoch,
            StorageLocationId = box.Id,
        };
        CollectionFinishData.Write(source, "foil", new("LP", 10, "CAD", ["private"], DateTime.UnixEpoch, 15));
        _db.Add(source);
        var before = DateTime.UtcNow;
        var dto = await CreateAsync();
        var deck = await _db.Collections.Include(d => d.Cards).SingleAsync(d => d.Id == dto.Id);
        Assert.Null(deck.FolderId);
        Assert.Null(deck.Description);
        Assert.Null(deck.Notes);
        Assert.Empty(deck.Tags);
        Assert.Equal(_deck.Id, (await _db.ForumPosts.SingleAsync()).DeckId);
        var row = Assert.Single(deck.Cards);
        Assert.NotEqual(source.Id, row.Id);
        Assert.Equal("en", row.Language);
        Assert.Null(row.Notes);
        Assert.Null(row.Condition);
        Assert.Null(row.PurchasePrice);
        Assert.Null(row.PurchaseCurrency);
        Assert.Null(row.StorageLocationId);
        Assert.Equal("[]", row.TagsJson);
        Assert.InRange(row.AddedAt, before, DateTime.UtcNow);
        Assert.Equal(5m, row.PriceUsdAtAdd);
        Assert.Null(row.PriceUsdFoilAtAdd);
        Assert.Null(row.PriceUsdEtchedAtAdd);
        var foil = CollectionFinishData.Read(row, "foil");
        Assert.InRange(foil.AddedAt!.Value, before, DateTime.UtcNow);
        Assert.Empty(foil.Tags!);
        Assert.Null(foil.Condition);
        Assert.Null(foil.PurchasePrice);
        Assert.Null(foil.Currency);
        Assert.Null(foil.PriceAtAdd);
        var original = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == source.Id);
        foreach (var field in _db.Entry(source).Properties)
            Assert.Equal(field.CurrentValue, _db.Entry(original).Property(field.Metadata.Name).CurrentValue);
    }

    [Fact]
    public async Task Prices_come_from_the_local_printing_or_unpinned_card_and_a_missing_pin_stays_unpriced()
    {
        await LoginAsync();
        var unknown = Guid.NewGuid().ToString();
        foreach (var pin in new string?[] { Pin, unknown, null })
            _db.Add(new CollectionCard(_deck.Id, Oracle, pin) { PriceUsdAtAdd = 99 });
        var dto = await CreateAsync();
        var rows = await _db.CollectionCards.Where(c => c.CollectionId == dto.Id).ToListAsync();
        var known = Assert.Single(rows, r => r.ScryfallId == Pin);
        Assert.Equal(2m, known.PriceUsdAtAdd);
        Assert.Equal(3m, known.PriceUsdFoilAtAdd);
        Assert.Equal(4m, known.PriceUsdEtchedAtAdd);
        Assert.Null(Assert.Single(rows, r => r.ScryfallId == unknown).PriceUsdAtAdd);
        Assert.Equal(5m, Assert.Single(rows, r => r.ScryfallId == null).PriceUsdAtAdd);
    }

    [Fact]
    public async Task A_copy_while_the_card_data_loads_is_refused_and_stores_no_deck()
    {
        var reader = await LoginAsync();
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin));
        await _db.SaveChangesAsync();
        _catalogue.Ready = false;
        await Error(await Copy(), HttpStatusCode.ServiceUnavailable, "Card data is still loading. Try again in a minute.");
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync(d => d.UserId == reader));
    }

    [Fact]
    public async Task A_reader_who_leaves_during_a_catalogue_read_stops_the_copy_there()
    {
        _db.AddRange(new CollectionCard(_deck.Id, Oracle), new CollectionCard(_deck.Id, Oracle, Pin));
        await _db.SaveChangesAsync();
        using var gone = new CancellationTokenSource();
        _catalogue.OnRead = gone.Cancel;
        var copies = _scope.ServiceProvider.GetRequiredService<PublishedDeckCopyService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copies.CopyAsync("reader", _post.Id, _copyId, gone.Token));
        Assert.Single(_catalogue.Reads);
        Assert.Equal(_deck.Id, (await _db.Collections.IgnoreQueryFilters().SingleAsync()).Id);
    }

    [Fact]
    public async Task A_retry_answers_with_the_folder_the_reader_moved_the_copy_to()
    {
        var reader = await LoginAsync();
        var first = await CreateAsync();
        var folder = _db.Add(new DeckFolder { UserId = reader, Name = "Mine", NameKey = "MINE" }).Entity.Id;
        await _db.SaveChangesAsync();
        (await _http.PutAsJsonAsync($"/api/decks/{first.Id}", new { folderId = folder })).EnsureSuccessStatusCode();
        using var again = await Copy();
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(first with { FolderId = folder }, await again.Content.ReadFromJsonAsync<DuplicateDeckDto>());
    }

    [Fact]
    public async Task Languages_and_commander_board_merge_counts_and_keep_the_first_ten_distinct_categories()
    {
        await LoginAsync();
        var ids = Enumerable.Range(0, 11).Select(i => Category(i, $"Group {i}")).ToArray();
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin) { Id = new Guid(1, 0, 0, new byte[8]), CategoryIds = ids[..2] });
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin, 2, 3) { Id = new Guid(2, 0, 0, new byte[8]), Language = "fr", CategoryIds = ids[1..4] });
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin, 0, board: "commander")
        {
            Id = new Guid(3, 0, 0, new byte[8]),
            QuantityEtched = 4,
            CategoryIds = ids[4..],
        });
        var dto = await CreateAsync();
        var row = await _db.CollectionCards.SingleAsync(c => c.CollectionId == dto.Id);
        Assert.Equal(("en", "main", 3, 3, 4), (row.Language, row.Board, row.Quantity, row.QuantityFoil, row.QuantityEtched));
        var categories = _db.DeckCategories.Where(c => c.DeckId == dto.Id).OrderBy(c => c.Position);
        Assert.Equal(await categories.Take(10).Select(c => c.Id).ToArrayAsync(), row.CategoryIds);
    }

    [Fact]
    public async Task Foreign_cover_is_omitted()
    {
        await LoginAsync();
        _deck.CoverUri = "https://elsewhere.test/private.jpg";
        var dto = await CreateAsync();
        Assert.Null((await _db.Collections.SingleAsync(d => d.Id == dto.Id)).CoverUri);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_returns_one_deck_and_one_set_of_events_even_after_unpublishing(bool remove)
    {
        var reader = await LoginAsync();
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin, 2));
        var first = await CreateAsync();
        if (remove)
        {
            _db.Remove(_post);
            await _db.SaveChangesAsync();
        }
        using var again = await Copy();
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(first, await again.Content.ReadFromJsonAsync<DuplicateDeckDto>());
        Assert.Equal(first.Id, await _db.Collections.Where(d => d.UserId == reader).Select(d => d.Id).SingleAsync());
        Assert.Equal(2, (await _db.CollectionCards.SingleAsync(c => c.CollectionId == first.Id)).Quantity);
        Assert.Equal(CollectionCardEventType.Added, (await _db.CollectionCardEvents.SingleAsync()).EventType);
        Assert.Equal([Pin], _catalogue.Reads);
    }

    [Fact]
    public async Task A_new_press_another_account_and_another_post_each_get_their_own_deck()
    {
        var reader = await LoginAsync();
        var first = await CreateAsync();
        using var next = await _http.PostAsJsonAsync(Path, new { copyId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Created, next.StatusCode);
        Assert.Equal(2, await _db.Collections.CountAsync(d => d.UserId == reader));
        var other = await LoginAsync("other");
        var second = await CreateAsync();
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(other, (await _db.Collections.SingleAsync(d => d.Id == second.Id)).UserId);
        _db.Remove(_post);
        await _db.SaveChangesAsync();
        _post.Id = Guid.NewGuid();
        _db.Add(_post);
        Assert.NotEqual(second.Id, (await CreateAsync()).Id);
    }

    [Fact]
    public async Task Deleted_copy_cannot_be_recreated_by_retrying()
    {
        await LoginAsync();
        var dto = await CreateAsync();
        (await _http.DeleteAsync($"/api/decks/{dto.Id}")).EnsureSuccessStatusCode();
        await Error(await Copy(), HttpStatusCode.Conflict, "This copy was deleted. Copy the deck again.");
    }

    [Fact]
    public async Task Failed_second_insert_rolls_back_every_write_and_allows_retry()
    {
        await LoginAsync();
        Category(0, "Mana");
        _db.AddRange(new CollectionCard(_deck.Id, Oracle), new CollectionCard(_deck.Id, Oracle, Pin));
        await _db.SaveChangesAsync();
        await _db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_copy BEFORE INSERT ON CollectionCards
            WHEN EXISTS (SELECT 1 FROM CollectionCards WHERE CollectionId = NEW.CollectionId)
            BEGIN SELECT RAISE(ABORT, 'failed on second row'); END;
            """);
        await Error(await Copy(), HttpStatusCode.Conflict, "The deck could not be copied.");
        Assert.Equal(_deck.Id, (await _db.Collections.IgnoreQueryFilters().SingleAsync()).Id);
        Assert.Equal(2, await _db.CollectionCards.IgnoreQueryFilters().CountAsync());
        Assert.Equal(_deck.Id, (await _db.DeckCategories.IgnoreQueryFilters().SingleAsync()).DeckId);
        Assert.False(await _db.CollectionCardEvents.AnyAsync());
        Assert.False(await _db.DeckHistory.AnyAsync(h => h.DeckId != _deck.Id));
        await _db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_copy");
        var dto = await CreateAsync();
        Assert.Equal(2, await _db.CollectionCards.CountAsync(c => c.CollectionId == dto.Id));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("moderated")]
    [InlineData("deleted")]
    [InlineData("binder")]
    [InlineData("blocked")]
    [InlineData("hidden")]
    [InlineData("reverse")]
    public async Task Only_the_readers_view_of_the_post_controls_copying(string reason)
    {
        var reader = await LoginAsync();
        if (reason == "missing")
            _db.Remove(_post);
        if (reason == "moderated")
            _post.HiddenAt = DateTime.UtcNow;
        if (reason == "deleted")
            _deck.DeletedAt = DateTime.UtcNow;
        if (reason == "binder")
            _deck.IsDeck = false;
        if (reason == "blocked")
            _db.Add(new UserBlock { BlockerId = reader, BlockedId = _deck.UserId });
        if (reason == "hidden")
            _db.Add(new HiddenContent { UserId = reader, Kind = ContentKind.Post, TargetId = _post.Id });
        if (reason == "reverse")
            _db.Add(new UserBlock { BlockerId = _deck.UserId, BlockedId = reader });
        await _db.SaveChangesAsync();
        if (reason == "reverse")
            Assert.Equal(HttpStatusCode.Created, (await Copy()).StatusCode);
        else
            await Error(await Copy(), HttpStatusCode.NotFound, "Forum post not found");
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(1001)]
    public async Task Limit_counts_rows_before_copying(int count)
    {
        var reader = await LoginAsync();
        for (var i = 0; i < count; i++)
            _db.Add(new CollectionCard(_deck.Id, Guid.NewGuid().ToString(), quantity: 2));
        await _db.SaveChangesAsync();
        if (count == 1000)
        {
            var dto = await CreateAsync();
            Assert.Equal(1000, await _db.CollectionCards.CountAsync(c => c.CollectionId == dto.Id));
            return;
        }
        await Error(await Copy(), HttpStatusCode.Conflict, "This deck is too large to copy.");
        Assert.False(await _db.Collections.IgnoreQueryFilters().AnyAsync(d => d.UserId == reader));
        Assert.Empty(_catalogue.Reads);
    }

    [Fact]
    public async Task Copy_requires_a_token_and_a_nonempty_copy_id()
    {
        // An invalid body must also be rejected before validation runs.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.PostAsJsonAsync(Path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Copy()).StatusCode);
        await LoginAsync();
        foreach (var content in new HttpContent?[] { null, JsonContent.Create(new { }) })
        {
            using var missing = await _http.PostAsync(Path, content);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            var errors = (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.Contains("Send a copy id.", errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray()).Select(e => e.GetString()));
        }
        await Error(await _http.PostAsJsonAsync(Path, new { copyId = Guid.Empty }), HttpStatusCode.BadRequest, "Send a copy id.");
    }

    [Fact]
    public async Task History_has_one_copy_entry_counting_every_board_and_finish()
    {
        await LoginAsync();
        _db.Add(new CollectionCard(_deck.Id, Oracle, Pin, 2, 3) { QuantityEtched = 4 });
        _db.Add(new CollectionCard(_deck.Id, Oracle, board: "side"));
        var dto = await CreateAsync();
        var history = await _http.GetFromJsonAsync<JsonElement>($"/api/decks/{dto.Id}/history");
        var entry = Assert.Single(history.EnumerateArray());
        Assert.Equal("Copy", entry.GetProperty("kind").GetString());
        Assert.Equal(10, entry.GetProperty("count").GetInt32());
    }
}

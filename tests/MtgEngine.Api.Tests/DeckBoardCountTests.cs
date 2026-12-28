using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class DeckBoardCountTests : IDisposable
{
    private const string Golgari = "00000000-0000-0000-0000-000000000001";
    private const string Partner = "00000000-0000-0000-0000-000000000002";
    private const string Blue = "00000000-0000-0000-0000-000000000003";
    private const string OtherBlue = "00000000-0000-0000-0000-000000000004";
    private const string Red = "00000000-0000-0000-0000-000000000005";
    private const string Clear = "00000000-0000-0000-0000-000000000006";
    private const string Unknown = "00000000-0000-0000-0000-000000000007";
    private const string Printing = "00000000-0000-0000-0000-000000000008";

    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly Cards _cards = new();

    public DeckBoardCountTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.RemoveAll<IScryfallService>();
            services.AddSingleton<ICardLookup>(_cards);
            services.AddSingleton<IScryfallService>(_cards);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private sealed class Cards : StubScryfallService, ICardLookup
    {
        public List<string> Requests { get; } = [];
        public CancellationTokenSource? CancelOnLookup { get; set; }

        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct) =>
            ((ICardLookup)this).GetByOracleIdAsync(oracleId, ct);

        // Let the service observe cancellation, even if it attempts another lookup.
        Task<CardDefinition?> ICardLookup.GetByOracleIdAsync(string oracleId, CancellationToken ct)
        {
            CancelOnLookup?.Cancel();
            return GetByOracleIdAsync(oracleId);
        }

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) =>
            Task.FromResult<CardDefinition?>(scryfallId == Printing
                ? new CardDefinition { OracleId = Clear, Name = "Pinned edition" } : null);

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Requests.Add(oracleId);
            ManaColor[] colors = oracleId switch
            {
                Golgari => [ManaColor.Green, ManaColor.Black],
                Partner => [ManaColor.Green, ManaColor.White],
                Blue or OtherBlue => [ManaColor.Blue],
                Red => [ManaColor.Red],
                Clear => [ManaColor.Colorless],
                _ => [],
            };
            return Task.FromResult<CardDefinition?>(oracleId == Unknown ? null
                : new CardDefinition { OracleId = oracleId, Name = oracleId, ColorIdentity = colors });
        }
    }

    private async Task<string> SignInAsync()
    {
        var user = await _api.AddUserAsync("tallies");
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return user.Id.ToString();
    }

    private async Task<ForumPost> SeedAsync(bool published = true, string? partner = null)
    {
        var owner = await SignInAsync();
        var deck = new Collection(owner, "Three boards", isDeck: true)
        {
            Format = "commander",
            CommanderOracleId = Golgari,
            SecondaryCommanderOracleId = partner,
        };
        var post = new ForumPost { AuthorId = owner, AuthorUsername = "tallies", DeckId = deck.Id, ColorIdentityJson = "[\"U\"]" };
        await _api.WithDbAsync(async db =>
        {
            db.Collections.Add(deck);
            db.CollectionCards.AddRange(
                new CollectionCard(deck.Id, Golgari, board: "commander"),
                new CollectionCard(deck.Id, Clear, quantity: 90, quantityFoil: 7) { QuantityEtched = 2 },
                new CollectionCard(deck.Id, Blue, quantity: 8, quantityFoil: 4, board: "side") { QuantityEtched = 3 },
                new CollectionCard(deck.Id, OtherBlue, quantity: 1, quantityFoil: 2, board: "maybe") { QuantityEtched = 3 },
                new CollectionCard(deck.Id, Red, quantity: 0));
            if (published)
                db.ForumPosts.Add(post);
            return await db.SaveChangesAsync();
        });
        return post;
    }

    private static void AssertBoards(JsonElement deck)
    {
        Assert.Equal(100, deck.GetProperty("cardCount").GetInt32());
        Assert.Equal(15, deck.GetProperty("sideboardCount").GetInt32());
        Assert.Equal(6, deck.GetProperty("maybeboardCount").GetInt32());
    }

    private static void AssertColors(JsonElement deck, params string[] expected) =>
        Assert.Equal(expected, deck.GetProperty("colorIdentity").EnumerateArray().Select(c => c.GetString()));

    [Theory]
    [InlineData("/api/decks")]
    [InlineData("/api/forum")]
    [InlineData("/api/commanders/" + Golgari + "/decks")]
    public async Task Deck_lists_count_the_seeded_commander_once_and_ignore_stale_published_colours(string path)
    {
        await SeedAsync();
        var deck = Assert.Single((await _http.GetFromJsonAsync<JsonElement>(path)).EnumerateArray());
        AssertBoards(deck);
        AssertColors(deck, "B", "G");
    }

    [Fact]
    public async Task Post_detail_uses_live_colours_and_keeps_all_boards_in_the_card_list()
    {
        var post = await SeedAsync();
        var detail = await _http.GetFromJsonAsync<JsonElement>($"/api/forum/{post.Id}");
        AssertColors(detail, "B", "G");
        AssertBoards(detail);
        Assert.Equal(5, detail.GetProperty("cards").GetArrayLength());
        Assert.Equal([Golgari, Blue, OtherBlue, Red, Clear], _cards.Requests.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publishing_returns_live_totals_without_writing_the_old_colour_column(bool republish)
    {
        var post = await SeedAsync(published: republish);
        using var response = await _http.PostAsJsonAsync("/api/forum", new { post.DeckId });
        var summary = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        AssertBoards(summary);
        AssertColors(summary, "B", "G");
        Assert.Equal(republish ? "[\"U\"]" : "[]", await _api.WithDbAsync(db => db.ForumPosts.Select(p => p.ColorIdentityJson).SingleAsync()));
    }

    [Fact]
    public async Task Post_detail_shows_the_pinned_printing_instead_of_the_oracle_default()
    {
        var post = await SeedAsync();
        await _api.WithDbAsync(async db =>
        {
            (await db.CollectionCards.SingleAsync(c => c.OracleId == Clear)).ScryfallId = Printing;
            return await db.SaveChangesAsync();
        });
        var detail = await _http.GetFromJsonAsync<JsonElement>($"/api/forum/{post.Id}");
        var pinned = detail.GetProperty("cards").EnumerateArray().Single(c => c.GetProperty("oracleId").GetString() == Clear);
        Assert.Equal("Pinned edition", pinned.GetProperty("cardDetails").GetProperty("name").GetString());
    }

    // An earlier soft delete would hide the post itself. Delete after the post read completes.
    private sealed class DeleteAfterPostRead(MtgEngineDbContext writer, Guid deckId) : DbCommandInterceptor
    {
        private int _reads;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (++_reads == 2)
            {
                (await writer.Collections.SingleAsync(d => d.Id == deckId, cancellationToken)).DeletedAt = DateTime.UtcNow;
                await writer.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Post_detail_has_empty_boards_and_colours_when_the_deck_disappears_after_reading_the_post()
    {
        var post = await SeedAsync();
        var detail = await _api.WithDbAsync(async db =>
        {
            var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
                .UseSqlite(db.Database.GetDbConnection()).AddInterceptors(new DeleteAfterPostRead(db, post.DeckId)).Options;
            await using var reader = new MtgEngineDbContext(options);
            return await new ForumService(reader, _cards).GetPostAsync(post.Id);
        });
        Assert.NotNull(detail);
        Assert.Equal(0, detail.CardCount);
        Assert.Equal(0, detail.SideboardCount);
        Assert.Equal(0, detail.MaybeboardCount);
        Assert.Empty(detail.ColorIdentity);
        Assert.Empty(detail.Cards);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publishing_another_users_deck_or_ones_own_collection_returns_not_found_without_a_post(bool foreignDeck)
    {
        var owner = await SignInAsync();
        var other = await _api.AddUserAsync("other");
        var target = new Collection(foreignDeck ? other.Id.ToString() : owner, "Target", isDeck: foreignDeck);
        await _api.WithDbAsync(async db =>
        {
            db.Collections.AddRange(target, new Collection(owner, "Publishable", isDeck: true));
            return await db.SaveChangesAsync();
        });
        using var response = await _http.PostAsJsonAsync("/api/forum", new { deckId = target.Id });
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Deck not found", problem.GetProperty("detail").GetString());
        Assert.False(await _api.WithDbAsync(db => db.ForumPosts.IgnoreQueryFilters().AnyAsync()));
    }

    private async Task<ForumPost> SeedTwoRowsAsync()
    {
        var owner = await SignInAsync();
        var deck = new Collection(owner, "Two finishes", isDeck: true);
        var post = new ForumPost { DeckId = deck.Id, AuthorId = owner, AuthorUsername = "tallies" };
        await _api.WithDbAsync(async db =>
        {
            db.Collections.Add(deck);
            db.CollectionCards.AddRange(
                new CollectionCard(deck.Id, Blue, quantity: 0, quantityFoil: 1),
                new CollectionCard(deck.Id, Red, quantity: 0) { QuantityEtched = 1 });
            db.ForumPosts.Add(post);
            return await db.SaveChangesAsync();
        });
        return post;
    }

    [Fact]
    public async Task Most_played_includes_foil_only_and_etched_only_main_board_cards()
    {
        await SeedTwoRowsAsync();
        var profile = await _http.GetFromJsonAsync<JsonElement>("/api/users/tallies");
        var played = profile.GetProperty("mostPlayedCards").EnumerateArray();
        Assert.Equal([Blue, Red], played.Select(c => c.GetProperty("oracleId").GetString()));
        Assert.All(played, c => Assert.Equal(1, c.GetProperty("deckCount").GetInt32()));
    }

    [Fact]
    public async Task Deck_list_stops_between_empty_commander_decks_on_cancellation()
    {
        var owner = await SignInAsync();
        await _api.WithDbAsync(async db =>
        {
            foreach (var id in new[] { Golgari, Partner })
                db.Collections.Add(new Collection(owner, id, isDeck: true) { Format = "commander", CommanderOracleId = id });
            return await db.SaveChangesAsync();
        });
        using var scope = _host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ICollectionService>();
        await AssertStopsAfterFirstLookupAsync(ct => service.GetUserDecksAsync(owner, ct));
    }

    [Fact]
    public async Task Deck_list_stops_between_main_board_rows_on_cancellation()
    {
        var post = await SeedTwoRowsAsync();
        using var scope = _host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ICollectionService>();
        await AssertStopsAfterFirstLookupAsync(ct => service.GetUserDecksAsync(post.AuthorId, ct));
    }

    [Fact]
    public async Task Post_detail_stops_before_resolving_the_second_card_on_cancellation()
    {
        var post = await SeedTwoRowsAsync();
        using var scope = _host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IForumService>();
        await AssertStopsAfterFirstLookupAsync(ct => service.GetPostAsync(post.Id, ct: ct));
    }

    private async Task AssertStopsAfterFirstLookupAsync(Func<CancellationToken, Task> read)
    {
        using var source = new CancellationTokenSource();
        _cards.CancelOnLookup = source;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read(source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        // In post detail the later tally loop would still throw, but only after both lookups.
        Assert.Single(_cards.Requests);
    }

    [Fact]
    public async Task Public_profile_rails_agree_and_most_played_requires_a_main_board_copy()
    {
        await SeedAsync();
        var profile = await _http.GetFromJsonAsync<JsonElement>("/api/users/tallies");
        var played = profile.GetProperty("mostPlayedCards").EnumerateArray();
        Assert.Equal([Golgari, Clear], played.Select(c => c.GetProperty("oracleId").GetString()));
        Assert.All(played, c => Assert.Equal(1, c.GetProperty("deckCount").GetInt32()));
        AssertBoards(Assert.Single(profile.GetProperty("recentlyActive").EnumerateArray()));
        var published = Assert.Single(profile.GetProperty("publishedDecks").EnumerateArray());
        AssertBoards(published);
        AssertColors(published, "B", "G");
    }

    [Fact]
    public async Task Owner_rail_counts_unpublished_decks_by_board()
    {
        await SeedAsync(published: false);
        var mine = await _http.GetFromJsonAsync<JsonElement>("/api/profile/me");
        AssertBoards(Assert.Single(mine.GetProperty("profile").GetProperty("recentlyActive").EnumerateArray()));
    }

    [Fact]
    public async Task Partner_colours_count_once_per_deck_without_changing_the_primary_commander()
    {
        var post = await SeedAsync(partner: Partner);
        await _api.WithDbAsync(async db =>
        {
            (await db.Users.SingleAsync()).FavoriteCommanderOracleId = Partner;
            db.Collections.Add(new Collection(post.AuthorId, "Solo", isDeck: true) { Format = "commander", CommanderOracleId = Golgari });
            return await db.SaveChangesAsync();
        });
        var profile = await _http.GetFromJsonAsync<JsonElement>("/api/users/tallies");
        var spread = profile.GetProperty("stats").GetProperty("colorSpread").EnumerateArray();
        Assert.Equal(["W", "B", "G"], spread.Select(c => c.GetProperty("color").GetString()));
        Assert.Equal([1, 2, 2], spread.Select(c => c.GetProperty("deckCount").GetInt32()));
        AssertColors(Assert.Single(profile.GetProperty("publishedDecks").EnumerateArray()), "W", "B", "G");
        var top = Assert.Single(profile.GetProperty("topCommanders").EnumerateArray());
        Assert.Equal(Golgari, top.GetProperty("oracleId").GetString());
        Assert.Equal(2, top.GetProperty("deckCount").GetInt32());
        Assert.Equal(0, profile.GetProperty("favoriteCommander").GetProperty("deckCount").GetInt32());
    }

    [Fact]
    public async Task Only_resolved_commanders_override_main_colours_and_each_oracle_is_looked_up_once_per_batch()
    {
        var owner = await SignInAsync();
        Collection Deck(string format, string? primary, string? secondary = null)
        {
            var deck = new Collection(owner, Guid.NewGuid().ToString(), isDeck: true)
            {
                Format = format,
                CommanderOracleId = primary,
                SecondaryCommanderOracleId = secondary,
            };
            deck.Cards.Add(new CollectionCard(deck.Id, Red, quantity: 0) { QuantityEtched = 1 });
            deck.Cards.Add(new CollectionCard(deck.Id, Blue, quantity: 0, quantityFoil: 1));
            deck.Cards.Add(new CollectionCard(deck.Id, Golgari, quantity: 0));
            deck.Cards.Add(new CollectionCard(deck.Id, Partner, board: "side"));
            deck.Cards.Add(new CollectionCard(deck.Id, Golgari, board: "maybe"));
            return deck;
        }

        (Collection Deck, string[] Colors)[] cases =
        [
            (Deck("commander", Clear), []),
            (Deck("commander", null), ["U", "R"]),
            (Deck("commander", Unknown), ["U", "R"]),
            (Deck("commander", Unknown, Partner), ["W", "G"]),
            (Deck("brawl", Golgari, Partner), ["W", "B", "G"]),
            (Deck("modern", Golgari), ["U", "R"]),
            (Deck("standard", null), ["U", "R"]),
        ];
        var other = await _api.AddUserAsync("other");
        var foreign = new Collection(other.Id.ToString(), "Other deck", isDeck: true);
        foreign.Cards.Add(new CollectionCard(foreign.Id, OtherBlue));
        await _api.WithDbAsync(async db =>
        {
            db.Collections.Add(foreign);
            db.Collections.AddRange(cases.Select(c => c.Deck));
            return await db.SaveChangesAsync();
        });

        var list = await _http.GetFromJsonAsync<JsonElement>("/api/decks");
        var byId = list.EnumerateArray().ToDictionary(d => d.GetProperty("id").GetGuid());
        foreach (var (deck, colors) in cases)
        {
            AssertColors(byId[deck.Id], colors);
            Assert.Equal(2, byId[deck.Id].GetProperty("cardCount").GetInt32());
        }
        Assert.Equal([Golgari, Partner, Blue, Red, Clear, Unknown], _cards.Requests.Order(StringComparer.Ordinal));
    }
}

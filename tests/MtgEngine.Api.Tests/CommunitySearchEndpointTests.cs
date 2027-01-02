using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>GET /api/forum/search and GET /api/players through HTTP and SQLite (#143).</summary>
public sealed class CommunitySearchEndpointTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public CommunitySearchEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(new AiFakes.Cards());
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
        });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private Task SaveAsync(params object[] rows) => _api.WithDbAsync(db =>
    {
        db.AddRange(rows);
        return db.SaveChangesAsync();
    });

    private static User Member(string username, string? displayName = null, string? tagline = null) => new()
    {
        Username = username,
        Email = $"{username}@mail.test",
        PasswordHash = "x",
        DisplayName = displayName,
        Tagline = tagline,
    };

    private static (Collection Deck, ForumPost Post) Publication(User author, string name, int minute = 0, string? format = null)
    {
        var deck = new Collection(author.Id.ToString(), name, isDeck: true) { Format = format };
        return (deck, new ForumPost
        {
            DeckId = deck.Id,
            AuthorId = deck.UserId,
            AuthorUsername = author.Username,
            PublishedAt = Start.AddMinutes(minute),
        });
    }

    private async Task<ForumPost> PublishAsync(User author, string name, int minute = 0, string? format = null)
    {
        var (deck, post) = Publication(author, name, minute, format);
        await SaveAsync(deck, post);
        return post;
    }

    private static ForumComment Comment(ForumPost post, User author) => new()
    {
        ForumPostId = post.Id,
        AuthorId = author.Id.ToString(),
        AuthorUsername = author.Username,
        Content = "Reply",
    };

    private async Task<string> SignInAsync(User user)
    {
        using var login = await _http.PostAsJsonAsync("/api/auth/login", new { user.Username, password = ApiFactory.Password });
        return (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private async Task<JsonElement> ReadAsync(string path, string? token = null)
    {
        using var request = ApiFactory.Get(path, token);
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string?[] Names(JsonElement page, string property) =>
        [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty(property).GetString())];

    private async Task AssertFindsAsync(string query, string[] expected, string? token = null)
    {
        var players = query.StartsWith("/api/players", StringComparison.Ordinal);
        var page = await ReadAsync(query, token);
        Assert.Equal(expected, Names(page, players ? "username" : "deckName"));
        Assert.Equal(expected.Length, page.GetProperty("total").GetInt32());
    }

    // ---- Forum -------------------------------------------------------------

    [Fact]
    public async Task Forum_search_finds_a_post_beyond_the_first_page_by_deck_or_author()
    {
        var author = Member("author");
        var nissa = Member("nissa");
        await SaveAsync(author, nissa);
        foreach (var i in Enumerable.Range(1, 21))
            await PublishAsync(author, $"Filler {i}", i);
        await PublishAsync(nissa, "Landfall");

        var first = await ReadAsync("/api/forum/search");
        Assert.Equal((22, 1, 20), (first.GetProperty("total").GetInt32(), first.GetProperty("page").GetInt32(), first.GetProperty("pageSize").GetInt32()));
        Assert.Equal(20, first.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain("Landfall", Names(first, "deckName"));

        await AssertFindsAsync("/api/forum/search?q=%20LANDF%20", ["Landfall"]);
        await AssertFindsAsync("/api/forum/search?q=Niss", ["Landfall"]);
        await AssertFindsAsync("/api/forum/search?q=nobody", []);
    }

    [Theory]
    [InlineData("newest")]
    [InlineData("comments")]
    [InlineData("cards")]
    public async Task Forum_pages_show_tied_posts_once_each_in_id_order(string sort)
    {
        var author = Member("author");
        await SaveAsync(author);
        var posts = new List<ForumPost>();
        foreach (var i in Enumerable.Range(0, 7))
            posts.Add(await PublishAsync(author, $"Deck {i}"));

        var seen = new List<Guid>();
        foreach (var page in Enumerable.Range(1, 3))
            seen.AddRange((await ReadAsync($"/api/forum/search?sort={sort}&pageSize=3&page={page}"))
                .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));

        Assert.Equal(posts.Select(p => p.Id).OrderBy(id => id.ToString(), StringComparer.Ordinal), seen);
    }

    [Fact]
    public async Task Forum_sorts_rank_by_the_numbers_each_post_shows_and_then_by_date()
    {
        var author = Member("author");
        var bob = Member("bob");
        var reader = await _api.AddUserAsync("reader");
        await SaveAsync(author, bob);
        var plain = await PublishAsync(author, "Plain", 1);
        var talked = await PublishAsync(author, "Talked", 2);
        var big = await PublishAsync(author, "Big", 3);
        var latest = await PublishAsync(author, "Latest", 4);
        await SaveAsync(
            Comment(talked, author), Comment(talked, author), Comment(big, bob), Comment(big, bob), Comment(big, bob),
            new CollectionCard(big.DeckId, "forest", quantity: 1, quantityFoil: 2) { QuantityEtched = 3 },
            new CollectionCard(latest.DeckId, "forest", quantity: 5),
            new CollectionCard(plain.DeckId, "forest", quantity: 60, board: "side"),
            new CollectionCard(plain.DeckId, "island", quantity: 60, board: "maybe"));

        await AssertFindsAsync("/api/forum/search?sort=newest", ["Latest", "Big", "Talked", "Plain"]);
        await AssertFindsAsync("/api/forum/search?sort=cards", ["Big", "Latest", "Talked", "Plain"]);
        await AssertFindsAsync("/api/forum/search?sort=comments", ["Big", "Talked", "Latest", "Plain"]);

        // Bob's comments do not count for a reader who blocked him.
        await SaveAsync(new UserBlock { BlockerId = reader.Id.ToString(), BlockedId = bob.Id.ToString() });
        await AssertFindsAsync("/api/forum/search?sort=comments", ["Talked", "Latest", "Big", "Plain"], await SignInAsync(reader));
    }

    [Fact]
    public async Task Forum_search_narrows_by_any_of_the_formats_together_with_the_text()
    {
        var author = Member("author");
        await SaveAsync(author);
        await PublishAsync(author, "Elves A", 4, "commander");
        await PublishAsync(author, "Elves B", 3, "Modern");
        await PublishAsync(author, "Elves C", 2, "pauper");
        await PublishAsync(author, "Elves D", 1);
        await PublishAsync(author, "Goblins", 0, "modern");

        await AssertFindsAsync("/api/forum/search?q=elves&formats=Commander&formats=modern", ["Elves A", "Elves B"]);
        await AssertFindsAsync("/api/forum/search?formats=MODERN", ["Elves B", "Goblins"]);
    }

    [Fact]
    public async Task Forum_search_leaves_blocked_hidden_and_deleted_content_out_of_the_page_and_the_total()
    {
        var author = Member("author");
        var bob = Member("bob");
        var reader = await _api.AddUserAsync("reader");
        await SaveAsync(author, bob);
        await PublishAsync(author, "Elves seen", 5);
        await PublishAsync(bob, "Elves by Bob", 4);
        var hidden = await PublishAsync(author, "Elves hidden by the reader", 3);
        var (moderatedDeck, moderated) = Publication(author, "Elves moderated", 2);
        moderated.HiddenAt = Start;
        var (deletedDeck, deleted) = Publication(author, "Elves deleted", 1);
        deletedDeck.DeletedAt = Start;
        await SaveAsync(moderatedDeck, moderated, deletedDeck, deleted,
            new Collection(author.Id.ToString(), "Elves never published", isDeck: true),
            new UserBlock { BlockerId = reader.Id.ToString(), BlockedId = bob.Id.ToString() },
            new HiddenContent { UserId = reader.Id.ToString(), Kind = ContentKind.Post, TargetId = hidden.Id });

        await AssertFindsAsync("/api/forum/search?q=elves", ["Elves seen", "Elves by Bob", "Elves hidden by the reader"]);
        await AssertFindsAsync("/api/forum/search?q=elves", ["Elves seen"], await SignInAsync(reader));
    }

    // ---- Players -----------------------------------------------------------

    [Fact]
    public async Task Player_pages_reach_every_member_past_200_for_a_signed_in_reader()
    {
        var reader = await _api.AddUserAsync("aaa_reader");
        string[] names = [.. Enumerable.Range(0, 205).Select(i => $"member{i:D3}")];
        await SaveAsync([.. names.Select(n => Member(n))]);
        var token = await SignInAsync(reader);

        var seen = new List<string?>();
        foreach (var page in Enumerable.Range(1, 5))
        {
            // 500 is asked for and 50 is served.
            var body = await ReadAsync($"/api/players?pageSize=500&page={page}", token);
            Assert.Equal((206, page, 50), (body.GetProperty("total").GetInt32(), body.GetProperty("page").GetInt32(), body.GetProperty("pageSize").GetInt32()));
            seen.AddRange(Names(body, "username"));
        }

        Assert.Equal(["aaa_reader", .. names], seen);
        Assert.Equal(20, (await ReadAsync("/api/players", token)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Player_pages_end_after_200_members_for_a_signed_out_reader()
    {
        string[] names = [.. Enumerable.Range(0, 205).Select(i => $"member{i:D3}")];
        await SaveAsync([.. names.Select(n => Member(n))]);

        // Page 7 holds places 181 to 210, so the bound falls inside it.
        var seen = new List<string?>();
        foreach (var page in Enumerable.Range(1, 8))
        {
            var body = await ReadAsync($"/api/players?pageSize=30&page={page}");
            Assert.Equal((200, page), (body.GetProperty("total").GetInt32(), body.GetProperty("page").GetInt32()));
            seen.AddRange(Names(body, "username"));
        }

        Assert.Equal(names.Take(200), seen);
    }

    [Fact]
    public async Task A_signed_out_search_finds_only_the_200_members_the_old_list_shows()
    {
        var reader = await _api.AddUserAsync("zzz_reader");
        await SaveAsync([.. Enumerable.Range(0, 200).Select(i => Member($"member{i:D3}")), Member("outsider")]);
        var token = await SignInAsync(reader);

        await AssertFindsAsync("/api/players?q=outsider", []);
        await AssertFindsAsync("/api/players?q=member199", ["member199"]);
        await AssertFindsAsync("/api/players?q=outsider", ["outsider"], token);
    }

    [Theory]
    [InlineData("name", "aaa_outsider")]
    [InlineData("comments", "zzz_talker")]
    public async Task A_signed_out_sort_orders_the_same_200_members(string sort, string outsider)
    {
        // Ranked by decks first, so everybody with a deck comes before the two without one.
        var reader = await _api.AddUserAsync("zzz_reader");
        User[] publishers = [.. Enumerable.Range(0, 200).Select(i => Member($"member{i:D3}"))];
        var talker = Member("zzz_talker");
        await SaveAsync([.. publishers, talker, Member("aaa_outsider")]);
        var published = publishers.Select((u, i) => Publication(u, $"Deck {i}", 0)).ToArray();
        await SaveAsync([.. published.Select(p => p.Item1), .. published.Select(p => p.Item2)]);
        await SaveAsync(Comment(published[0].Item2, talker));
        var token = await SignInAsync(reader);

        var signedOut = await ReadAsync($"/api/players?sort={sort}&pageSize=1");
        Assert.Equal(200, signedOut.GetProperty("total").GetInt32());
        Assert.Equal("member000", Assert.Single(Names(signedOut, "username")));
        Assert.Equal(outsider, Assert.Single(Names(await ReadAsync($"/api/players?sort={sort}&pageSize=1", token), "username")));
    }

    [Fact]
    public async Task Player_search_reads_the_name_display_name_and_tagline_and_never_the_email()
    {
        await SaveAsync(
            Member("alice"), Member("bob", displayName: "Ali the Great"), Member("carol", tagline: "I beat ALIce"), Member("dave"));

        await AssertFindsAsync("/api/players?q=Ali", ["alice", "bob", "carol"]);
        await AssertFindsAsync("/api/players?q=dave", ["dave"]);
        await AssertFindsAsync("/api/players?q=mail.test", []);
        Assert.DoesNotContain("mail.test", (await ReadAsync("/api/players")).GetRawText());
    }

    [Fact]
    public async Task Player_sorts_use_public_counts_and_break_ties_by_the_other_count_and_the_name()
    {
        User abe = Member("abe"), bea = Member("bea"), cat = Member("cat"), dan = Member("dan"), eve = Member("eve");
        eve.HideProfileDecks = true;
        await SaveAsync(dan, eve, cat, bea, abe);
        await PublishAsync(bea, "One");
        var deck = await PublishAsync(cat, "Two");
        await PublishAsync(eve, "Hidden three");
        await PublishAsync(eve, "Hidden four");
        await SaveAsync(Comment(deck, cat), Comment(deck, dan));

        // Eve hides her decks: neither the count nor her place may give them away.
        await AssertFindsAsync("/api/players?sort=decks", ["cat", "bea", "dan", "abe", "eve"]);
        await AssertFindsAsync("/api/players", ["cat", "bea", "dan", "abe", "eve"]);
        await AssertFindsAsync("/api/players?sort=comments", ["cat", "dan", "bea", "abe", "eve"]);
        await AssertFindsAsync("/api/players?sort=name", ["abe", "bea", "cat", "dan", "eve"]);
        var last = (await ReadAsync("/api/players")).GetProperty("items")[4];
        Assert.Equal(0, last.GetProperty("deckCount").GetInt32());
    }

    [Fact]
    public async Task Player_pages_leave_out_deleted_members_and_those_the_reader_blocked()
    {
        var reader = await _api.AddUserAsync("reader");
        var bob = Member("bob");
        var gone = Member("gone");
        gone.DeletedAt = Start;
        await SaveAsync(bob, gone, new UserBlock { BlockerId = reader.Id.ToString(), BlockedId = bob.Id.ToString() });

        await AssertFindsAsync("/api/players", ["bob", "reader"]);
        await AssertFindsAsync("/api/players", ["reader"], await SignInAsync(reader));
    }

    // ---- Both --------------------------------------------------------------

    [Theory]
    [InlineData("100%", "100% Elves", "1000 Elves")]
    [InlineData("a_b", "A_B", "AxB")]
    [InlineData("(a+)+$", "(a+)+$ combo", "aaaa")]
    [InlineData("élan", "ÉLAN Vital", "Elan")]
    [InlineData("ÆTHER", "æther Storm", "Aether")]
    [InlineData("Эльфы", "Эльфы", "Гоблины")]
    [InlineData("Éowyn and Lúthien", "Éowyn and Lúthien", "Eowyn and Luthien")]
    public async Task Search_text_is_plain_text_in_any_case(string q, string match, string other)
    {
        var author = Member("author", displayName: match);
        await SaveAsync(author, Member("second", tagline: match), Member("third", displayName: other, tagline: other));
        await PublishAsync(author, match);
        await PublishAsync(author, other);

        var text = Uri.EscapeDataString(q);
        await AssertFindsAsync($"/api/forum/search?q={text}", [match]);
        await AssertFindsAsync($"/api/players?q={text}&sort=name", ["author", "second"]);
    }

    [Theory]
    [InlineData("page=0&pageSize=0", 1, 1, 1)]
    [InlineData("page=2147483647&pageSize=2147483647", 20_000, 50, 0)]
    public async Task Out_of_range_pages_are_pulled_into_range(string query, int page, int pageSize, int items)
    {
        var author = Member("author");
        await SaveAsync(author);
        await PublishAsync(author, "Deck");

        foreach (var path in new[] { "/api/forum/search", "/api/players" })
        {
            var body = await ReadAsync($"{path}?{query}");
            Assert.Equal((1, page, pageSize, items), (body.GetProperty("total").GetInt32(), body.GetProperty("page").GetInt32(),
                body.GetProperty("pageSize").GetInt32(), body.GetProperty("items").GetArrayLength()));
        }
    }

    [Theory]
    [InlineData("/api/forum/search?q=", "Q")]
    [InlineData("/api/players?q=", "Q")]
    [InlineData("/api/forum/search?sort=oldest", "Sort")]
    [InlineData("/api/players?sort=email", "Sort")]
    [InlineData("/api/forum/search?formats=a&formats=b&formats=c&formats=d&formats=e&formats=f&formats=g&formats=h&formats=i&formats=j&formats=k", "Formats")]
    [InlineData("/api/forum/search?formats=12345678901234567890123456789012345678901", "Formats")]
    [InlineData("/api/forum/search?formats=", "Formats")]
    public async Task Too_much_text_or_an_unknown_choice_is_a_400_that_names_the_field(string path, string field)
    {
        if (path.EndsWith("q=", StringComparison.Ordinal))
        {
            using var longest = await _http.GetAsync(path + new string('a', 100));
            Assert.Equal(HttpStatusCode.OK, longest.StatusCode);
            path += new string('a', 101);
        }

        using var response = await _http.GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Equal(field, Assert.Single(errors.EnumerateObject()).Name);
    }
}

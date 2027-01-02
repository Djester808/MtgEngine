using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.ImportCatalog;

namespace MtgEngine.Api.Tests;

// Exercise DeckImportService and the binder against the same real BulkDataService (#1120).
public sealed class ImportNameEndpointTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("import-names-").FullName;
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly Scryfall _site = new();

    public ImportNameEndpointTests()
    {
        _api = new ApiFactory(
            ("BulkData:Directory", _dir),
            ("ScryfallCache:Directory", Path.Combine(_dir, "cache")),
            ("DeckImport:LiveLookupsPerImport", "2"),
            ("DeckImport:LiveLookupsPerMinute", "2"));
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient("ScryfallApi").ConfigurePrimaryHttpMessageHandler(() => _site)));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    private static object Card(int n, string name, string layout = "normal", string type = "Instant") => new
    {
        layout,
        id = Id(n),
        oracle_id = Oracle(n),
        name,
        type_line = type,
        set = "tst",
        collector_number = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        lang = "en",
        finishes = new[] { "nonfoil" },
        image_uris = new { normal = "https://img.invalid/card.jpg" },
    };

    private sealed class Scryfall : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            Requests.Add(path);
            object? answer = path switch
            {
                "/cards/named?fuzzy=Lightning Blot" => Card(6, "Lightning Blow"),
                "/cards/named?fuzzy=???" => Card(3, "_____"),
                "/cards/named?fuzzy=Sol Ring" => Card(7, "Sol Ring"),
                "/cards/named?fuzzy=wear/tear" or "/cards/named?fuzzy=Tear" or "/cards/named?fuzzy=Wear/Tearx"
                    => Card(8, "Wear // Tear"),
                "/cards/named?fuzzy=Lim-Dul’s Paladin" => Card(10, "Lim-Dûl's Paladin"),
                "/cards/named?fuzzy=SP" => Card(11, "SP//dr, Piloted by Peni"),
                "/cards/named?fuzzy=Waste-Land" => Card(12, "Wasteland"),
                "/cards/named?fuzzy=Krenko Mob Boss" => Card(14, "Krenko, Mob Boss"),
                "/cards/named?fuzzy=Urzas Saga" => Card(15, "Urza's Saga"),
                "/cards/named?fuzzy=Lim Duls Vault" => Card(2, "Lim-Dûl's Vault"),
                "/cards/named?fuzzy=Fire Ice" => Card(1, "Fire // Ice"),
                "/cards/named?fuzzy=Royal" => Card(26, "Royal // Virtuous", "flip", "Token Enchantment — Aura Role // Token Enchantment — Aura Role"),
                "/cards/named?fuzzy=Zombie" => Card(23, "Snake // Zombie", "double_faced_token"),
                "/cards/named?fuzzy=Goblin" => Card(24, "_____ Goblin"),
                "/cards/named?fuzzy=Borrowing 10,000 Arrows" => Card(25, "Borrowing 100,000 Arrows"),
                "/cards/named?fuzzy=Soul-Tether" => Card(16, "Improviser // Soul Tether"),
                "/cards/named?fuzzy=Swords-to-Plowshares" => Card(18, "Swords to Plowshares"),
                "/cards/named?fuzzy=Start" => Card(22, "Start // Fire"),
                _ when path == Prints(7) => new { data = new[] { Card(7, "Sol Ring") } },
                _ when path == Prints(8) => new { data = new[] { Card(8, "Wear // Tear") } },
                _ when path == Prints(10) => new { data = new[] { Card(10, "Lim-Dûl's Paladin") } },
                _ => null,
            };
            return Task.FromResult(answer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) });
        }
    }

    private static string Prints(int n) => $"/cards/search?q=oracleid:{Oracle(n)}&unique=prints&order=released&dir=desc";

    private async Task SignInAsync()
    {
        var cards = new[]
        {
            Card(1, "Fire // Ice"),
            Card(2, "Lim-Dûl's Vault"),
            Card(3, "_____"),
            Card(4, "Ambitious Farmhand // Seasoned Cathar"),
            Card(5, "Lightning Bolt"),
            Card(9, "\"Ach! Hans, Run!\""),
            Card(12, "Wasteland"),
            Card(13, "Waste Land"),
            Card(14, "Krenko, Mob Boss"),
            Card(15, "Urza's Saga"),
            Card(16, "Improviser // Soul Tether"),
            Card(17, "Crafter // Soul Tether"),
            Card(18, "Swords to Plowshares"),
            Card(19, "Truce // Swords to Plowshares"),
            Card(20, "Envoy // Swords to Plowshares"),
            Card(21, "Start // Finish"),
            Card(22, "Start // Fire"),
            Card(26, "Royal // Virtuous", "flip", "Token Enchantment — Aura Role // Token Enchantment — Aura Role"),
            Card(27, "Finish Line // Start"),
            Card(28, "Séance"),
        };
        var lines = cards.Select(c => JsonSerializer.Serialize(c)).ToArray();
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), lines);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"), lines);
        await _host.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        await _api.AddUserAsync("jace");
        var login = await _http.PostAsJsonAsync("/api/auth/login", new { username = "jace", password = ApiFactory.Password });
        var body = await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    // Read the wire contract independently so the regression also runs against the old API.
    private sealed record Issue(int Line, string Text, string Reason, string? Suggestion = null);
    private sealed record Row(string OracleId, string? ScryfallId, int Quantity);
    private sealed record Deck(Row[] Cards);
    private sealed record Result(Deck Deck, int CardsResolved, int CardsTotal, string[] UnresolvedCards, Issue[] Issues);

    private async Task<Result> ImportAsync(string text)
    {
        await SignInAsync();
        var response = await _http.PostAsJsonAsync("/api/decks/import", new { text });
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Result>())!;
    }

    [Fact]
    public async Task A_guess_is_only_a_suggestion_and_punctuation_spends_neither_allowance()
    {
        var result = await ImportAsync("Deck\n1 Lightning Blot\n4 ???\n2 lightning blot\n3 Sol Ring\n1 Unknown");

        Assert.Equal((1, 5), (result.CardsResolved, result.CardsTotal));
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal((Oracle(7), Id(7), 3), (row.OracleId, row.ScryfallId, row.Quantity));
        Assert.Equal(["1x Lightning Blot", "4x ???", "2x lightning blot", "1x Unknown"], result.UnresolvedCards);
        Assert.Equal(
            [
                new Issue(2, "1 Lightning Blot", "unmatched", "Lightning Blow"),
                new Issue(3, "4 ???", "unmatched"),
                new Issue(4, "2 lightning blot", "unmatched", "Lightning Blow"),
                new Issue(6, "1 Unknown", "unmatched"),
            ],
            result.Issues);
        // The same cached answer is still useful for an explicit search.
        var search = await _http.GetFromJsonAsync<JsonElement>("/api/cards/by-name?name=Lightning%20Blot");
        Assert.Equal("Lightning Blow", search.GetProperty("name").GetString());
        Assert.Equal(["/cards/named?fuzzy=Lightning Blot", "/cards/named?fuzzy=Sol Ring", Prints(7)], _site.Requests);
    }

    [Fact]
    public async Task Local_spellings_faces_and_literal_punctuation_need_no_live_lookup()
    {
        var result = await ImportAsync("""
            1 lightning BOLT
            2 Lim-Dul's Vault
            3 Lim-Dûl’s Vault
            4 Seasoned Cathar
            5 Fire/Ice
            6 Fire // Ice
            7 _____
            8 “Ach! Hans, Run!”
            9 Seance
            """);

        Assert.Empty(result.Issues);
        Assert.Equal(9, result.CardsResolved);
        Assert.Equal(
            [(Oracle(1), 11), (Oracle(2), 5), (Oracle(3), 7), (Oracle(4), 4), (Oracle(5), 1), (Oracle(9), 8), (Oracle(28), 9)],
            result.Deck.Cards.OrderBy(c => c.OracleId).Select(c => (c.OracleId, c.Quantity)));
        Assert.Empty(_site.Requests);
    }

    [Theory]
    [InlineData("Krenko Mob Boss", 14)]
    [InlineData("Urzas Saga", 15)]
    [InlineData("Lim Duls Vault", 2)]
    [InlineData("Fire Ice", 1)]
    public async Task A_name_that_differs_only_in_punctuation_or_spacing_is_added(string name, int card)
    {
        var result = await ImportAsync("1 " + name);

        Assert.Empty(result.Issues);
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal((Oracle(card), 1), (row.OracleId, row.Quantity));
    }

    // Both names are real cards. Their own spellings add them; a third spelling picks neither.
    [Fact]
    public async Task A_spelling_that_fits_two_cards_adds_neither()
    {
        var result = await ImportAsync("1 Wasteland\n2 Waste Land\n3 Waste-Land");

        Assert.Equal(new Issue(3, "3 Waste-Land", "unmatched", "Wasteland"), Assert.Single(result.Issues));
        Assert.Equal(
            [(Oracle(12), 1), (Oracle(13), 2)],
            result.Deck.Cards.OrderBy(c => c.OracleId).Select(c => (c.OracleId, c.Quantity)));
    }

    // A token, a name with a blank, another number and a face two cards print: none is the card asked for.
    [Theory]
    [InlineData("4 Royal", null)]
    [InlineData("4 Zombie", null)]
    [InlineData("4 Goblin", null)]
    [InlineData("1 Borrowing 10,000 Arrows", "Borrowing 100,000 Arrows")]
    [InlineData("1 Soul-Tether", "Improviser // Soul Tether")]
    [InlineData("1 Start", "Start // Fire")]
    public async Task A_live_answer_that_is_not_the_card_asked_for_adds_nothing(string line, string? suggestion)
    {
        var result = await ImportAsync(line);

        Assert.Equal(new Issue(1, line, "unmatched", suggestion), Assert.Single(result.Issues));
        Assert.Empty(result.Deck.Cards);
    }

    // Two cards print "Swords to Plowshares" as a face; the card of that whole name is still the one.
    [Fact]
    public async Task A_whole_name_wins_over_the_faces_that_spell_it()
    {
        var result = await ImportAsync("1 Swords-to-Plowshares");

        Assert.Empty(result.Issues);
        Assert.Equal(Oracle(18), Assert.Single(result.Deck.Cards).OracleId);
    }

    [Fact]
    public async Task A_slash_inside_one_face_does_not_make_a_face_of_its_first_letters()
    {
        var result = await ImportAsync("1 SP");

        Assert.Equal(new Issue(1, "1 SP", "unmatched", "SP//dr, Piloted by Peni"), Assert.Single(result.Issues));
        Assert.Empty(result.Deck.Cards);
    }

    [Fact]
    public async Task A_live_face_matches_but_a_wrong_second_face_does_not()
    {
        var result = await ImportAsync("1 Tear\n2 Wear/Tearx");

        Assert.Equal(new Issue(2, "2 Wear/Tearx", "unmatched", "Wear // Tear"), Assert.Single(result.Issues));
        var row = Assert.Single(result.Deck.Cards);
        Assert.Equal((Oracle(8), 1), (row.OracleId, row.Quantity));
    }

    [Fact]
    public async Task Live_whole_names_accept_the_same_spelling_variants_as_local_names()
    {
        var result = await ImportAsync("1 wear/tear\n2 Lim-Dul’s Paladin");

        Assert.Empty(result.Issues);
        Assert.Equal(
            [(Oracle(8), 1), (Oracle(10), 2)],
            result.Deck.Cards.OrderBy(c => c.OracleId).Select(c => (c.OracleId, c.Quantity)));
    }

    [Fact]
    public async Task Binder_distinguishes_shared_faces_from_typos_and_commits_only_the_local_match()
    {
        await SignInAsync();
        var created = await _http.PostAsJsonAsync("/api/collections", new { name = "Binder" });
        var binder = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var path = $"/api/collections/{binder.GetProperty("id").GetGuid()}/import";
        using var form = new MultipartFormDataContent { { new StringContent("1 Lightning Blot\n2 Fire/Ice\n1 Start\n1 Soul Tether\n1 Royal"), "file", "cards.txt" } };
        var response = await _http.PostAsync(path + "/preview", form);
        var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!;
        Assert.Equal(["unmatched", "matched", "unmatched", "unmatched", "unmatched"], preview.Rows.Select(r => r.Status));
        const string shared = "Several cards have this name. Enter the full card name. Finish not given; counted as regular.";
        Assert.Equal(shared, preview.Rows[2].Reason);
        Assert.Equal(shared, preview.Rows[3].Reason);
        Assert.All(preview.Rows, row => Assert.Null(row.ReasonCode));
        Assert.Equal("No card has this name. Finish not given; counted as regular.", preview.Rows[4].Reason);
        var typo = preview.Rows[0];
        Assert.Equal((1, "Lightning Blot"), (typo.Line, typo.Name));
        Assert.Equal("No card has this name. Finish not given; counted as regular.", typo.Reason);
        Assert.Null(typo.Match);
        Assert.Empty(typo.Candidates);

        var lines = preview.Rows.Where(r => r.Match is not null)
            .Select(r => new CollectionImportLine(r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity));
        var commit = await _http.PostAsJsonAsync(path, new { lines });
        commit.EnsureSuccessStatusCode();
        var saved = await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
        Assert.Equal((Oracle(1), Id(1), 2), (saved.OracleId, saved.ScryfallId, saved.Quantity));
        Assert.Empty(_site.Requests);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}

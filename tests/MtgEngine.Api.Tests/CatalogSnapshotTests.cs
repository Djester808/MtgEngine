using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

public sealed class CatalogSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "catalog-audit-" + Guid.NewGuid());
    private readonly Handler _handler = new();
    private readonly ScryfallService _api;
    private readonly BulkDataService _catalog;
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
    private sealed class Factory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://catalog.invalid/") };
    }
    public CatalogSnapshotTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var factory = new Factory(_handler);
        _api = new(factory, NullLogger<ScryfallService>.Instance, config);
        _catalog = new(_api, factory, NullLogger<BulkDataService>.Instance, config);
    }
    private async Task LoadAsync(string prefix)
    {
        var cards = $$"""
            {"oracle_id":"one","name":"{{prefix}} A","type_line":"Instant","cmc":5,"mana_cost":"{5}"}
            {"oracle_id":"two","name":"{{prefix}} Z","type_line":"Instant","cmc":1,"mana_cost":"{1}"}
            """;
        await LoadSearchCardsAsync(cards);
    }

    private async Task LoadSearchCardsAsync(string cards)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"), cards);
        await _catalog.RebuildIndexesAsync();
    }

    [Theory]
    [InlineData("asc", "exact,pine,wood,repeat,word,inside,joined,rules,type")]
    [InlineData("desc", "exact,wood,pine,word,repeat,joined,inside,type,rules")]
    public async Task ClientSearchKeepsItsNameGroupsInBothDirections(string direction, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"rules","name":"A Map","type_line":"Artifact","oracle_text":"Find a Forest."}
            {"oracle_id":"type","name":"Bayou","type_line":"Land — Forest Swamp"}
            {"oracle_id":"inside","name":"Cloudforest","type_line":"Land"}
            {"oracle_id":"joined","name":"Dark Forests","type_line":"Land"}
            {"oracle_id":"word","name":"Wild-Forest's Edge","type_line":"Land"}
            {"oracle_id":"repeat","name":"Rainforest of the Forest","type_line":"Land"}
            {"oracle_id":"wood","name":"Forestwood","type_line":"Land"}
            {"oracle_id":"pine","name":"Forest Pine","type_line":"Land"}
            {"oracle_id":"exact","name":"Forest","type_line":"Basic Land — Forest"}
            {"oracle_id":"miss","name":"Plains","type_line":"Basic Land — Plains"}
            """);

        var cards = await _catalog.SearchAsync("(name:\"fOrEsT\" or o:\"fOrEsT\")", sortDir: direction);
        Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("eclair")]
    [InlineData("ÉCLAIR")]
    public async Task TheWholeNameComesBeforeEitherFaceEvenWhenTheAccentDiffers(string query)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"word","name":"A Sweet Eclair","type_line":"Instant"}
            {"oracle_id":"prefix","name":"Eclair Blast","type_line":"Instant"}
            {"oracle_id":"early","name":"Aura // Eclair","type_line":"Instant"}
            {"oracle_id":"whole","name":"Éclair","type_line":"Instant"}
            {"oracle_id":"front","name":"Éclair // Fire","type_line":"Instant"}
            {"oracle_id":"back","name":"Zest // Eclair","type_line":"Instant"}
            """);

        var cards = await _catalog.SearchAsync(query);
        Assert.Equal(["whole", "early", "front", "back", "prefix", "word"], cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("\"Sol Ring\"", "exact,wrong-type,prefix,word")]
    [InlineData("\"Sol Ring\" t:artifact", "exact,prefix,word")]
    [InlineData("t:artifact Sol Ring", "exact,prefix,word")]
    [InlineData("name:\"Sol Ring\" t:artifact", "exact,prefix,word")]
    [InlineData("(name:\"Sol Ring\" or o:\"Sol Ring\") t:artifact", "exact,prefix,word")]
    public async Task PhraseRanksAsOneNameAndStillRespectsFilters(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"word","name":"Ancient Sol Ring","type_line":"Artifact"}
            {"oracle_id":"prefix","name":"Sol Ring Replica","type_line":"Artifact"}
            {"oracle_id":"exact","name":"Sol Ring","type_line":"Artifact"}
            {"oracle_id":"miss","name":"Arcane Signet","type_line":"Artifact"}
            {"oracle_id":"wrong-type","name":"Sol Ring Mage","type_line":"Creature"}
            """);

        var cards = await _catalog.SearchAsync(query);
        Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("asc")]
    [InlineData("desc")]
    public async Task PagesSplitTiesAndCrossGroupsWithoutLosingOracleIds(string direction)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"id-b","name":"Bolt","type_line":"Instant"}
            {"oracle_id":"id-c","name":"Bolt","type_line":"Instant"}
            {"oracle_id":"id-a","name":"Bolt","type_line":"Instant"}
            {"oracle_id":"word","name":"A Bolt","type_line":"Instant"}
            {"oracle_id":"prefix","name":"Bolt Strike","type_line":"Instant"}
            """);

        async Task<string[]> Page(int offset) =>
            [.. (await _catalog.SearchAsync("bolt", limit: 2, offset: offset, sortDir: direction)).Select(c => c.OracleId)];

        var middle = await Page(2);
        Assert.Equal(["id-c", "prefix"], middle);
        Assert.Equal(["id-a", "id-b", "id-c", "prefix", "word"], (await Page(0)).Concat(middle).Concat(await Page(4)));
        Assert.Equal(middle, await Page(2));
        Assert.Empty(await Page(6));
    }

    [Theory]
    [InlineData("Goblin", true, "asc", "digit,word,exact,odd")]
    [InlineData("Goblin", true, "desc", "exact,word,digit,odd")]
    [InlineData("(t:creature or t:instant)", false, "asc", "digit,word,exact,odd")]
    [InlineData("t:creature", false, "asc", "digit,word,exact,odd")]
    [InlineData("t:creature", false, "desc", "exact,word,digit,odd")]
    [InlineData("Goblin", false, "asc", "exact,digit,word,odd")]
    [InlineData("Goblin", false, "desc", "exact,word,digit,odd")]
    public async Task OnlyPlainTextBoostsNamesAndOddInitialsStayLast(string query, bool regex, string direction, string expected)
    {
        foreach (var odd in new[] { "_____ Goblin", " Goblin" })
        {
            await LoadSearchCardsAsync($$"""
                {"oracle_id":"odd","name":"{{odd}}","type_line":"Creature"}
                {"oracle_id":"exact","name":"Goblin","type_line":"Creature"}
                {"oracle_id":"word","name":"A Goblin","type_line":"Creature"}
                {"oracle_id":"digit","name":"7 Goblin","type_line":"Creature"}
                """);

            var cards = await _catalog.SearchAsync(query, useRegex: regex, sortDir: direction);
            Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
        }
    }

    [Theory]
    [InlineData("Etude", false, false, "exact,prefix,word,joined")]
    [InlineData("Étude", true, false, "prefix,word,joined")]
    [InlineData("Etude", false, true, "exact,word")]
    [InlineData("Étude", true, true, "word")]
    public async Task CaseAndWordSwitchesStillRestrictAccentedNames(string query, bool matchCase, bool matchWord, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"exact","name":"étude","type_line":"Instant"}
            {"oracle_id":"prefix","name":"Études","type_line":"Instant"}
            {"oracle_id":"word","name":"An Étude","type_line":"Instant"}
            {"oracle_id":"joined","name":"AÉtude","type_line":"Instant"}
            """);

        var cards = await _catalog.SearchAsync(query, matchCase: matchCase, matchWord: matchWord);
        Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("cmc", "asc", "prefix,exact,word")]
    [InlineData("cmc", "desc", "word,exact,prefix")]
    [InlineData("price", "asc", "word,exact,prefix")]
    public async Task NonNameSortsGetNoRelevanceBoost(string sort, string direction, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"prefix","name":"Bolt Strike","type_line":"Instant","cmc":1}
            {"oracle_id":"exact","name":"Bolt","type_line":"Instant","cmc":2}
            {"oracle_id":"word","name":"A Bolt","type_line":"Instant","cmc":4}
            """);

        var cards = await _catalog.SearchAsync("\"Bolt\"", sortBy: sort, sortDir: direction);
        Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task RawRegexKeepsLiteralQuotesAndPatternSyntax()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"plain","name":"Goblin","type_line":"Creature"}
            {"oracle_id":"quoted","name":"The \"Goblin\"","type_line":"Creature"}
            """);

        var cards = await _catalog.SearchAsync("\"G.blin\"", useRegex: true);
        Assert.Equal(["quoted"], cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task SetFilterRanksDistinctCardsBeforeChoosingThePrinting()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"word","set":"abc","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"exact","set":"abc","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"exact","set":"abc","image_uris":{"normal":"https://img.invalid/3"}}
            {"id":"4","oracle_id":"exact","set":"xyz","released_at":"2026-01-01","image_uris":{"normal":"https://img.invalid/4"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"word","name":"A Swamp","type_line":"Land"}
            {"oracle_id":"outside","name":"Swamp Bog","type_line":"Land"}
            {"oracle_id":"exact","name":"Swamp","type_line":"Basic Land — Swamp"}
            """);

        var cards = await _catalog.SearchAsync("Swamp s:abc");
        Assert.Equal(["exact", "word"], cards.Select(c => c.OracleId));
        Assert.All(cards, c => Assert.Equal("abc", c.SetCode));
    }

    [Theory]
    [InlineData("( t:creature or t:instant )", "elf,spell,goblin,blue")]
    [InlineData("t:creature and c:g", "elf,goblin")]
    [InlineData("t:\"creature\" AND c:\"g\"", "elf,goblin")]
    [InlineData("goblin or t:creature", "elf,goblin,blue")]
    [InlineData("t:creature OR goblin", "elf,goblin,blue")]
    [InlineData("goblin t:creature", "goblin")]
    [InlineData("(goblin t:creature)", "goblin")]
    [InlineData("(goblin) t:creature", "goblin")]
    [InlineData("( goblin ) t:creature", "goblin")]
    [InlineData("goblin AND t:creature", "goblin")]
    [InlineData("t:creature cmc>3 mv<=3 -t:land", "elf,goblin,blue")]
    [InlineData("cmc>3", "elf,land,spell,goblin,blue")]
    [InlineData("mv<=3", "elf,land,spell,goblin,blue")]
    [InlineData("-t:land", "elf,land,spell,goblin,blue")]
    public async Task GroupingAndIgnoredOperatorsDoNotBecomeNameRequirements(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"elf","name":"Elf","type_line":"Creature","color_identity":["G"],"cmc":5}
            {"oracle_id":"land","name":"Forest","type_line":"Land","color_identity":["G"]}
            {"oracle_id":"spell","name":"Goblin Blast","type_line":"Instant"}
            {"oracle_id":"goblin","name":"Goblin Scout","type_line":"Creature","color_identity":["G"]}
            {"oracle_id":"blue","name":"Wizard","type_line":"Creature","color_identity":["U"]}
            """);

        Assert.Equal(expected.Split(','), (await _catalog.SearchAsync(query)).Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("Fact or Fiction t:instant", "fact")]
    [InlineData("fact or fiction", "fact")]
    [InlineData("Rise and Shine", "rise")]
    [InlineData("Rise AND Shine t:sorcery", "rise")]
    [InlineData("Erase (Not the Urza's Legacy One) t:instant", "erase")]
    public async Task JoinersAndParenthesesInsideNamesStayLiteral(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"fact","name":"Fact or Fiction","type_line":"Instant"}
            {"oracle_id":"rise","name":"Rise and Shine","type_line":"Sorcery"}
            {"oracle_id":"erase","name":"Erase (Not the Urza's Legacy One)","type_line":"Instant"}
            {"oracle_id":"other","name":"Erase","type_line":"Instant"}
            """);

        Assert.Equal(expected, Assert.Single(await _catalog.SearchAsync(query)).OracleId);
    }

    [Theory]
    [InlineData("(f:standard or f:modern)", "standard,modern,both")]
    [InlineData("f:standard format:modern", "standard,modern,both")]
    [InlineData("-f:standard -f:modern", "neither")]
    [InlineData("f:standard OR -f:modern", "standard")]
    [InlineData("-format:modern (f:standard or f:modern)", "standard")]
    [InlineData("(f:standard OR f:modern) -f:\"standard\"", "modern")]
    public async Task PositiveFormatsAreAlternativesAndEveryExclusionWins(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"standard","name":"Alpha","type_line":"Instant","legalities":{"standard":"legal"}}
            {"oracle_id":"modern","name":"Beta","type_line":"Instant","legalities":{"modern":"restricted"}}
            {"oracle_id":"both","name":"Delta","type_line":"Instant","legalities":{"modern":"legal","standard":"legal"}}
            {"oracle_id":"neither","name":"Omega","type_line":"Instant","legalities":{"standard":"banned"}}
            """);

        Assert.Equal(expected.Split(','), (await _catalog.SearchAsync(query)).Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("f:commander", "commander")]
    [InlineData("f:\"commander\"", "commander")]
    [InlineData("FORMAT:BRAWL", "standardbrawl")]
    [InlineData("F:STANDARD", "standard")]
    [InlineData("format:modern", "modern")]
    [InlineData("f:pioneer", "pioneer")]
    [InlineData("f:legacy", "legacy")]
    [InlineData("f:vintage", "vintage")]
    [InlineData("f:pauper", "pauper")]
    public async Task FormatUsesTheDeckPoolAndKeepsOnlyLegalAndRestrictedCards(string query, string key)
    {
        await LoadSearchCardsAsync($$$"""
            {"oracle_id":"yes","name":"Alpha","type_line":"Instant","legalities":{"{{{key}}}":"LEGAL"}}
            {"oracle_id":"one","name":"Beta","type_line":"Instant","legalities":{"{{{key}}}":"Restricted"}}
            {"oracle_id":"ban","name":"Delta","type_line":"Instant","legalities":{"{{{key}}}":"banned","brawl":"legal"}}
            {"oracle_id":"out","name":"Gamma","type_line":"Instant","legalities":{"{{{key}}}":"not_legal"}}
            {"oracle_id":"missing","name":"Omega","type_line":"Instant"}
            """);

        var cards = await _catalog.SearchAsync(query);
        Assert.Equal(["yes", "one"], cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("-f:vintage")]
    [InlineData("-FORMAT:VINTAGE")]
    public async Task NegatedFormatKeepsBannedNotLegalAndMissingCards(string query)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"yes","name":"Alpha","type_line":"Instant","legalities":{"vintage":"legal"}}
            {"oracle_id":"one","name":"Beta","type_line":"Instant","legalities":{"vintage":"restricted"}}
            {"oracle_id":"ban","name":"Delta","type_line":"Instant","legalities":{"vintage":"banned"}}
            {"oracle_id":"out","name":"Gamma","type_line":"Instant","legalities":{"vintage":"not_legal"}}
            {"oracle_id":"missing","name":"Omega","type_line":"Instant"}
            """);

        var cards = await _catalog.SearchAsync(query);
        Assert.Equal(["ban", "out", "missing"], cards.Select(c => c.OracleId));
    }

    [Theory]
    [InlineData("f:madeup")]
    [InlineData("format:historic")]
    [InlineData("-f:timeless")]
    [InlineData("f:oathbreaker")]
    [InlineData("f:standardbrawl")]
    public async Task UnknownFormatIsIgnoredEvenWhenTheCatalogHasThatKey(string query)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"a","name":"Bolt A","type_line":"Instant","legalities":{"madeup":"legal","historic":"legal","timeless":"legal","oathbreaker":"legal","standardbrawl":"legal"}}
            {"oracle_id":"b","name":"Bolt B","type_line":"Instant"}
            {"oracle_id":"c","name":"Spark","type_line":"Instant"}
            """);

        Assert.Equal(["a", "b", "c"], (await _catalog.SearchAsync(query)).Select(c => c.OracleId));
        var cards = await _catalog.SearchAsync($"Bolt {query}");
        Assert.Equal(["a", "b"], cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task OnlyUnquotedFormatWordsConstrainTheName()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"yes","name":"Note f:legacy","type_line":"Instant","legalities":{"modern":"legal","legacy":"banned"}}
            {"oracle_id":"both","name":"Note f:legacy Two","type_line":"Instant","legalities":{"modern":"legal","vintage":"restricted"}}
            {"oracle_id":"other","name":"Another","type_line":"Instant","legalities":{"modern":"legal"}}
            {"oracle_id":"missing","name":"Note f:legacy Three","type_line":"Instant"}
            """);

        var cards = await _catalog.SearchAsync("f:modern \"Note f:legacy\" -f:vintage");
        Assert.Equal("yes", Assert.Single(cards).OracleId);
    }

    [Fact]
    public async Task FormatAndIdentityConstrainBothNameAndRulesTextMatches()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"name","name":"Bloom","type_line":"Instant","color_identity":["G"],"legalities":{"modern":"legal"}}
            {"oracle_id":"text","name":"A Rose","type_line":"Instant","oracle_text":"Bloom","color_identity":["G"],"legalities":{"modern":"legal"}}
            {"oracle_id":"ban","name":"Bloom Again","type_line":"Instant","color_identity":["G"],"legalities":{"modern":"banned"}}
            {"oracle_id":"out","name":"Rose","type_line":"Instant","oracle_text":"Bloom","color_identity":["G"],"legalities":{"modern":"not_legal"}}
            {"oracle_id":"blue","name":"Bloom Blue","type_line":"Instant","color_identity":["U"],"legalities":{"modern":"legal"}}
            {"oracle_id":"miss","name":"Thorn","type_line":"Instant","color_identity":["G"],"legalities":{"modern":"legal"}}
            """);

        var cards = await _catalog.SearchAsync("(name:\"Bloom\" or o:\"Bloom\") c:g f:modern");
        Assert.Equal(["name", "text"], cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task CommanderNamePageStartsWithLettersAndKeepsLegalPunctuationForLater()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"joke","name":"_____","type_line":"Artifact","legalities":{"commander":"not_legal"}}
            {"oracle_id":"odd","name":"! Surprise","type_line":"Artifact","legalities":{"commander":"legal"}}
            {"oracle_id":"ban","name":"Alpha","type_line":"Artifact","legalities":{"commander":"banned"}}
            {"oracle_id":"blue","name":"Azure","type_line":"Instant","color_identity":["U"],"legalities":{"commander":"legal"}}
            {"oracle_id":"green","name":"Bloom","type_line":"Instant","color_identity":["B","G"],"legalities":{"commander":"legal"}}
            {"oracle_id":"clear","name":"Crystal","type_line":"Artifact","legalities":{"commander":"legal"}}
            """);

        const string query = "c:bgc f:commander";
        var first = await _catalog.SearchAsync(query, limit: 2, sortBy: "name");
        Assert.Equal(["Bloom", "Crystal"], first.Select(c => c.Name));
        var next = await _catalog.SearchAsync(query, limit: 2, offset: 2, sortBy: "name");
        Assert.Equal(["! Surprise"], next.Select(c => c.Name));
    }

    [Fact]
    public async Task SetNameAndCardNameMatchesRespectFormatAndIdentity()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"yes","set":"abc","set_name":"First","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"ban","set":"def","set_name":"Bloom","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"blue","set":"ghi","set_name":"Third","image_uris":{"normal":"https://img.invalid/3"}}
            {"id":"4","oracle_id":"set","set":"jkl","set_name":"Bloom Again","image_uris":{"normal":"https://img.invalid/4"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"yes","name":"Bloom","type_line":"Instant","color_identity":["G"],"legalities":{"modern":"legal"}}
            {"oracle_id":"ban","name":"Bloom Twice","type_line":"Instant","color_identity":["G"],"legalities":{"modern":"banned"}}
            {"oracle_id":"blue","name":"Bloom Blue","type_line":"Instant","color_identity":["U"],"legalities":{"modern":"legal"}}
            {"oracle_id":"set","name":"Thorn","type_line":"Instant","oracle_text":"Draw a card.","color_identity":["G"],"legalities":{"modern":"legal"}}
            """);

        var sets = await _catalog.GetSetsAsync("Bloom c:g format:modern");
        Assert.Equal(["ABC", "JKL"], sets.Select(s => s.Code).Order());
        Assert.Equal("DEF", Assert.Single(await _catalog.GetSetsAsync("Bloom c:g -f:modern")).Code);
        Assert.Equal("JKL", Assert.Single(await _catalog.GetSetsAsync("o:draw c:g f:modern")).Code);
    }

    [Theory]
    [InlineData("bird o:flying", "both")]
    [InlineData("o:flying bird", "both")]
    [InlineData("(name:\"bird\" or o:\"flying\")", "both,named,ruled")]
    public async Task ABareWordNarrowsARulesTextFilterWhileTheNameFormWidensIt(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"both","name":"Bird A","type_line":"Artifact","oracle_text":"Flying"}
            {"oracle_id":"named","name":"Bird B","type_line":"Artifact"}
            {"oracle_id":"ruled","name":"Drake","type_line":"Artifact","oracle_text":"Flying"}
            """);

        var cards = await _catalog.SearchAsync(query);
        Assert.Equal(expected.Split(','), cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task SetSearchIgnoresAccentsAndNarrowsRulesTextLikeCardSearch()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"both","set":"abc","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"named","set":"def","set_name":"Second","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"ruled","set":"ghi","image_uris":{"normal":"https://img.invalid/3"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"both","name":"Jötun Grunt","type_line":"Creature","oracle_text":"Flying"}
            {"oracle_id":"named","name":"Jötun Owl","type_line":"Creature"}
            {"oracle_id":"ruled","name":"Drake","type_line":"Creature","oracle_text":"Flying"}
            """);

        Assert.Equal(["ABC", "DEF"], (await _catalog.GetSetsAsync("jotun")).Select(s => s.Code).Order());
        Assert.Equal("ABC", Assert.Single(await _catalog.GetSetsAsync("jotun o:flying")).Code);
        Assert.Empty(await _catalog.GetSetsAsync("name:\"\""));
        Assert.Equal(["ABC", "GHI"], (await _catalog.GetSetsAsync("(name:\"\" or o:\"flying\")")).Select(s => s.Code).Order());
    }

    private static async Task<string?> SignInAsync(ApiFactory api, HttpClient client)
    {
        await api.AddUserAsync("searcher");
        var login = await client.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "searcher", password = ApiFactory.Password }));
        return (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
    }

    [Theory]
    // Rank 1 is the most played. Equal ranks go by name, and a card without a rank is last in both directions.
    [InlineData("popular", "asc", "Zed Ring,Arcane Signet,Mind Stone,Aardvark,Beta")]
    [InlineData("Popular", "desc", "Arcane Signet,Mind Stone,Zed Ring,Aardvark,Beta")]
    public async Task PopularSortPutsTheMostPlayedCardsFirstAndKeepsThatOrderAcrossPages(string sortBy, string sortDir, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"beta","name":"Beta","type_line":"Artifact"}
            {"oracle_id":"mind","name":"Mind Stone","type_line":"Artifact","edhrec_rank":40}
            {"oracle_id":"zed","name":"Zed Ring","type_line":"Artifact","edhrec_rank":2}
            {"oracle_id":"aardvark","name":"Aardvark","type_line":"Artifact"}
            {"oracle_id":"signet","name":"Arcane Signet","type_line":"Artifact","edhrec_rank":40}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        async Task<string[]> Page(string paging)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?q=cmc%3E%3D0&sortBy={sortBy}&sortDir={sortDir}{paging}", token));
            response.EnsureSuccessStatusCode();
            var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
            return [.. rows.EnumerateArray().Select(row => row.GetProperty("name").GetString()!)];
        }

        Assert.Equal(expected.Split(','), await Page(""));
        string[] paged = [.. await Page("&limit=2"), .. await Page("&limit=2&offset=2"), .. await Page("&limit=2&offset=4")];
        Assert.Equal(expected.Split(','), paged);
    }

    [Theory]
    [InlineData("q=cmc%3E%3D0&sortBy=rank")]
    [InlineData("q=cmc%3E%3D0&sortBy=popularity")]
    [InlineData("q=Sol&sortBy=price")]
    public async Task AnUnknownSortIsRefusedWithAShortReason(string query)
    {
        using var api = new ApiFactory();
        using var client = api.Client();
        var token = await SignInAsync(api, client);

        using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?{query}", token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Sort cards by name, cmc or popular.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AwkwardNamesFindOnlyTheirOwnRowBareFilteredAndInTheClientForm()
    {
        string[] names =
        [
            "Henzie \"Toolbox\" Torre",
            "Kongming, \"Sleeping Dragon\"",
            "\"Brims\" Barone, Midway Mobster",
            "Miles \"Tails\" Prower",
            "Dr. Leonard \"Bones\" McCoy",
            "Erase (Not the Urza's Legacy One)",
            "B.F.M. (Big Furry Monster)",
            "Fact or Fiction",
            "Rise and Shine",
            "And They Shall Know No Fear",
            "Fire // Ice",
            "Circle of Protection: Red",
            "+2 Mace",
            "_____",
            "\"Rumors of My Death . . .\""
        ];
        // Give every row the same type so the type alone cannot select the right name.
        await LoadSearchCardsAsync(string.Join('\n', names.Select((name, i) =>
            JsonSerializer.Serialize(new { oracle_id = i.ToString(), name, type_line = "Creature" }))));
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        foreach (var name in names)
        {
            foreach (var query in new[] { name, $"{name} t:creature", $"t:creature {name}", $"(name:\"{name}\" or o:\"{name}\")", $"name:\"{name}\"", $"name:\"{name}\" t:creature" })
                Assert.Equal([name], await SearchNamesAsync(client, token, query));
        }
    }

    private static async Task<string[]> SearchNamesAsync(HttpClient client, string? token, string query)
    {
        using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?q={Uri.EscapeDataString(query)}", token));
        response.EnsureSuccessStatusCode();
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        return [.. rows.EnumerateArray().Select(row => row.GetProperty("name").GetString()!)];
    }

    [Fact]
    public async Task ClientTextKeepsLiteralQuotesInBothHalvesAndAppliesTrailingFilters()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"light","name":"\"Light\" Mage","type_line":"Creature"}
            {"oracle_id":"doctor","name":"Dr. Leonard \"Bones\" McCoy","type_line":"Creature"}
            {"oracle_id":"other","name":"Dr. Leonard Smith","type_line":"Creature","oracle_text":"Light"}
            {"oracle_id":"rules","name":"Scribe","type_line":"Creature","oracle_text":"\"Light\" and Dr. Leonard \"Bones\""}
            {"oracle_id":"spell","name":"Flash","type_line":"Instant","oracle_text":"\"Light\""}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q) => SearchNamesAsync(client, token, q);

        const string light = "(name:\"\"light\" or o:\"\"light\")";
        Assert.Equal(["\"Light\" Mage", "Flash", "Scribe"], await Search(light));
        Assert.Equal(["\"Light\" Mage", "Scribe"], await Search($"{light} t:creature"));
        Assert.Equal(["\"Light\" Mage"], await Search("name:\"\"light\""));
        Assert.Equal(["Dr. Leonard \"Bones\" McCoy", "Scribe"], await Search("(name:\"Dr. Leonard \"Bo\" or o:\"Dr. Leonard \"Bo\")"));
        Assert.Equal(["Scribe"], await Search("(name:\"\" or o:\"Bones\")"));
        Assert.Equal(["Scribe"], await Search("(name:\"Scribe\" or o:\"\")"));
    }

    [Theory]
    [InlineData("(((")]
    [InlineData("x>y")]
    [InlineData("name:")]
    [InlineData("name:\"\"")]
    [InlineData("name:\"open")]
    [InlineData("o:")]
    [InlineData("o:\"\"")]
    [InlineData("o:\"open")]
    [InlineData("(name:\"\" or o:\"\")")]
    public async Task LiteralMissesAndUnreadableTextNeverReturnTheCatalogue(string query)
    {
        await LoadAsync("Lightning");
        Assert.Empty(await _catalog.SearchAsync(query));
        Assert.Empty(await _catalog.SearchAsync(query, useRegex: true));
    }

    [Fact]
    public async Task ByNameFallbackSearchesLiteralNamesAndEnforcesTheSearchLimit()
    {
        var longest = new string('a', 1024);
        await LoadSearchCardsAsync($$"""
            {"oracle_id":"other","name":"Alpha","type_line":"Creature — Goblin"}
            {"oracle_id":"match","name":"Note t:land","type_line":"Instant"}
            {"oracle_id":"long","name":"{{longest}}","type_line":"Land"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<IScryfallService>(_catalog)));
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var token = await SignInAsync(api, client);
        Task<HttpResponseMessage> Lookup(string name) =>
            client.SendAsync(ApiFactory.Get($"/api/cards/by-name?name={Uri.EscapeDataString(name)}", token));

        foreach (var miss in new[] { "a=b", "cmc>3", "t:creature", "Goblin", "name:\"Alpha\"" })
            Assert.Equal(HttpStatusCode.NotFound, (await Lookup(miss)).StatusCode);
        var match = await Lookup("t:land");
        Assert.Equal("Note t:land", (await match.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Lookup(longest)).StatusCode);
        var bad = await Lookup(longest + "a");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Use at most 1024 characters for card search.", problem.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("search")]
    [InlineData("sets")]
    public async Task CatalogueAcceptsTheFullClientQueryAndRejectsOnlyPastTheLimit(string route)
    {
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        Task<HttpResponseMessage> Search(string query) =>
            client.SendAsync(ApiFactory.Get($"/api/cards/{route}?q={Uri.EscapeDataString(query)}", token));

        var text = new string('a', 200);
        var full = $"(name:\"{text}\" or o:\"{text}\") c:wubrgcm " +
            "(t:creature or t:instant or t:sorcery or t:enchantment or t:artifact or t:land or t:planeswalker or t:token or t:other) " +
            "(r:common or r:uncommon or r:rare or r:mythic) cmc>=7 s:abc t:legendary (t:creature OR t:planeswalker)";
        Assert.Equal(HttpStatusCode.OK, (await Search(full)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Search(new string('a', 1024))).StatusCode);
        var bad = await Search(new string('a', 1025));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var problem = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Use at most 1024 characters for card search.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task OpenApiExplainsFormatSearchOnCardAndSetQueries()
    {
        using var api = new ApiFactory();
        using var host = api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var paths = spec.GetProperty("paths").EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { "/api/cards/search", "/api/cards/sets", "/api/explore/search" })
        {
            var parameters = paths[path].GetProperty("get").GetProperty("parameters");
            var query = parameters.EnumerateArray().Single(p => p.GetProperty("name").GetString() == "q");
            var description = query.GetProperty("description").GetString();
            Assert.Contains("Use f:commander", description);
            Assert.Contains("format:commander", description);
            Assert.Contains("legal or restricted", description);
            Assert.Contains("-f:commander", description);
            Assert.Contains("any listed format, with or without the word 'or'", description);
            Assert.Contains("Exclusions always win", description);
            if (path.StartsWith("/api/cards/", StringComparison.Ordinal))
                Assert.Equal(1024, query.GetProperty("schema").GetProperty("maxLength").GetInt32());
        }
    }

    [Fact]
    public async Task NameSearchHonorsManaOrderingAndNegativeFiltersNeverInvokeFuzzyLookup()
    {
        await LoadAsync("Lightning");
        var sorted = await _catalog.SearchAsync("lightning", sortBy: "cmc");
        Assert.Equal(["Lightning Z", "Lightning A"], sorted.Select(c => c.Name));
        Assert.Empty(await _catalog.SearchAsync("name:\"Lightning A\" t:creature"));
        Assert.Equal(0, _handler.Calls);
    }
    [Fact]
    public async Task SearchesSeeOneCatalogGenerationDuringRefresh()
    {
        await LoadAsync("Old");
        var reads = Task.Run(async () =>
        {
            for (var i = 0; i < 1000; i++)
            {
                var result = await _catalog.SearchAsync("name:\" \"");
                Assert.Equal(2, result.Length);
                Assert.True(result.All(c => c.Name.StartsWith("Old", StringComparison.Ordinal))
                    || result.All(c => c.Name.StartsWith("New", StringComparison.Ordinal)));
            }
        });
        await LoadAsync("New");
        await reads;
        Assert.Equal(2, _catalog.CatalogVersion);
        Assert.All(await _catalog.SearchAsync("new"), c => Assert.StartsWith("New", c.Name));
    }
    public void Dispose()
    {
        _catalog.Dispose();
        _api.Dispose();
        _handler.Dispose();
        Directory.Delete(_dir, true);
    }
}

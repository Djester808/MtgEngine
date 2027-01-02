using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;

namespace MtgEngine.Api.Tests;

public sealed class CatalogSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "catalog-audit-" + Guid.NewGuid());
    private readonly Handler _handler = new();
    private readonly ScryfallService _api;
    private readonly BulkDataService _catalog;
    private readonly MatchClock _clock = new();

    private sealed class MatchClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public int Reads { get; private set; }
        public Func<int, long> Timestamp { get; set; } = _ => 0;
        public override long GetTimestamp() => Timestamp(Reads++);
    }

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
        _catalog = new(_api, factory, NullLogger<BulkDataService>.Instance, config, _clock);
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
        Assert.Equal(["ABC", "GHI"], (await _catalog.GetSetsAsync("o:Flying", matchCase: true)).Select(s => s.Code).Order());
        Assert.Empty(await _catalog.GetSetsAsync("o:flying", matchCase: true));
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

    private static async Task<string[]> SearchNamesAsync(HttpClient client, string? token, string query, string options = "")
    {
        using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?q={Uri.EscapeDataString(query)}{options}", token));
        response.EnsureSuccessStatusCode();
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        return [.. rows.EnumerateArray().Select(row => row.GetProperty("name").GetString()!)];
    }

    private async Task LoadRegexCardsAsync(params string[] names)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"card0","set":"abc","set_name":"Dawn","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"card1","set":"def","set_name":"Dusk","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"card2","set":"def","set_name":"Dusk","image_uris":{"normal":"https://img.invalid/3"}}
            """);
        await LoadSearchCardsAsync(string.Join('\n', names.Select((name, i) =>
            JsonSerializer.Serialize(new { oracle_id = $"card{i}", name, type_line = "Instant" }))));
    }

    private HttpClient RegexClient(ApiFactory api) =>
        api.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<IScryfallService>(_catalog)))
            .CreateClient(new() { BaseAddress = new Uri("https://localhost") });

    private static async Task AssertSlowAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("This pattern is too slow. Try a simpler one.", problem.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("(((")]
    [InlineData("[")]
    [InlineData("*abc")]
    [InlineData("a{2,1}")]
    [InlineData("name:\"[z-a]\"")]
    [InlineData("name:\"(abc\"")]
    [InlineData("-name:\"(abc\"")]
    [InlineData("name:\"^A\" -name:\"[abc\"")]
    [InlineData("(name:\"(abc\" or o:\"(abc\")")]
    [InlineData("[", "sets")]
    [InlineData("-name:\"[abc\"", "sets")]
    public async Task InvalidNamePatternsRefuseTheWholeSearchWithoutEchoingThePattern(string query, string route = "search")
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"one","name":"Alpha","type_line":"Instant","oracle_text":"(abc"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        var url = $"/api/cards/{route}?q={Uri.EscapeDataString(query)}&useRegex=true";
        using var response = await client.SendAsync(ApiFactory.Get(url, token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Invalid request", problem.GetProperty("title").GetString());
        Assert.Equal("This pattern is not valid. Check its brackets and symbols.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task ANameThatIsSlowTwiceRefusesTheWholeSearch()
    {
        await LoadRegexCardsAsync("aa", new string('a', 48) + "!", "aaaa");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        using var response = await client.SendAsync(ApiFactory.Get("/api/cards/search?q=(a%2B)%2B$&useRegex=true", token));
        await AssertSlowAsync(response);
        // One match, then two tries of the slow name. The name after it never runs.
        Assert.Equal(6, _clock.Reads);
    }

    [Theory]
    [InlineData("search", 20)]
    [InlineData("sets", 2)]
    public async Task NameAndExclusionShareTwoSecondsAndAnIdenticalRetryStartsFresh(string route, int expectedRows)
    {
        await LoadRegexCardsAsync([.. Enumerable.Range(0, 20).Select(i => $"Alpha {i}")]);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        var query = Uri.EscapeDataString("^Al -name:\"^Z\"");
        var url = $"/api/cards/{route}?q={query}&useRegex=true";
        _clock.Timestamp = read => read * 50L;
        using var refusal = await client.SendAsync(ApiFactory.Get(url, token));
        await AssertSlowAsync(refusal);
        Assert.Equal(80, _clock.Reads);

        // Ten seconds between matches, which no budget counts. 40 matches of 47 ms fit.
        _clock.Timestamp = read => read / 2 * 10_000L + read % 2 * 47;
        using var retry = await client.SendAsync(ApiFactory.Get(url, token));
        retry.EnsureSuccessStatusCode();
        var rows = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expectedRows, rows.GetArrayLength());
    }

    [Fact]
    public async Task TheSetPickerSpendsNoMoreOfThePatternBudgetThanSearch()
    {
        await LoadRegexCardsAsync([.. Enumerable.Range(0, 20).Select(i => $"Alpha {i}")]);
        _clock.Timestamp = read => read * 50L;
        const string query = "^Alpha 1$ -name:\"^Z\"";

        // Twenty names and one exclusion fit in two seconds. Twenty exclusions more would not.
        Assert.Equal("Alpha 1", Assert.Single(await _catalog.SearchAsync(query, useRegex: true)).Name);
        var searchReads = _clock.Reads;
        Assert.Equal("DEF", Assert.Single(await _catalog.GetSetsAsync(query, useRegex: true)).Code);
        Assert.Equal(searchReads, _clock.Reads - searchReads);
    }

    [Fact]
    public async Task ALongPauseAroundOneMatchIsChargedAsOneMatchOnly()
    {
        await LoadRegexCardsAsync("aa", "aaaa");
        _clock.Timestamp = read => read == 0 ? 0 : 3000;
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        Assert.Equal(["aa", "aaaa"], await SearchNamesAsync(client, token, "^a", "&useRegex=true"));
    }

    [Fact]
    public async Task SetPickerAppliesTheThreeSearchSwitchesToCardsOverHttp()
    {
        await LoadRegexCardsAsync("Bloom", "bloom", "Blooming");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);

        async Task<string[]> Codes(string query, string modes)
        {
            var url = $"/api/cards/sets?q={Uri.EscapeDataString(query)}&{modes}";
            using var response = await client.SendAsync(ApiFactory.Get(url, token));
            response.EnsureSuccessStatusCode();
            var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
            return [.. rows.EnumerateArray().Select(row => row.GetProperty("code").GetString()!).Order()];
        }

        Assert.Equal(["ABC", "DEF"], await Codes("bloom", ""));
        Assert.Equal(["DEF"], await Codes("bloom", "matchCase=true"));
        Assert.Empty(await Codes("Bloo", "matchWord=true"));
        Assert.Equal(["ABC", "DEF"], await Codes("-name:\"bloom\"", "matchCase=true"));
        Assert.Equal(["DEF"], await Codes("-name:\"Bloom\"", "matchWord=true"));
        Assert.Equal(["ABC"], await Codes("Bloom", "matchCase=true&matchWord=true"));
        Assert.Equal(["ABC"], await Codes("^Bloom$", "useRegex=true&matchCase=true"));
    }

    [Fact]
    public async Task SetPickerHonoursNamePatternsAndExclusionsButReadsSetNamesLiterally()
    {
        await LoadRegexCardsAsync("Bloom", "Blue", "Rose “Ace”");
        Assert.Equal("ABC", Assert.Single(await _catalog.GetSetsAsync("^Bloom", useRegex: true)).Code);
        Assert.Equal("DEF", Assert.Single(await _catalog.GetSetsAsync("-name:\"^Bl\"", useRegex: true)).Code);
        Assert.Equal("DEF", Assert.Single(await _catalog.GetSetsAsync("“Ace”", useRegex: true)).Code);
        Assert.Empty(await _catalog.GetSetsAsync("^Daw", useRegex: true));
        Assert.Equal("ABC", Assert.Single(await _catalog.GetSetsAsync("AW", matchCase: true)).Code);
        Assert.Equal("ABC", Assert.Single(await _catalog.GetSetsAsync("AW", matchWord: true)).Code);
        Assert.Equal("ABC", Assert.Single(await _catalog.GetSetsAsync("AW", useRegex: true)).Code);
    }

    [Fact]
    public async Task TheSetListKeepsOnlySetsWithACardOfTheAskedManaValue()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"cheap","set":"abc","set_name":"Dawn","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"dear","set":"def","set_name":"Dusk","image_uris":{"normal":"https://img.invalid/1"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"cheap","name":"Alpha Spark","type_line":"Instant","cmc":1}
            {"oracle_id":"dear","name":"Alpha Storm","type_line":"Instant","cmc":5}
            """);

        Assert.Equal(["ABC", "DEF"], (await _catalog.GetSetsAsync("alpha")).Select(s => s.Code).Order());
        Assert.Equal("DEF", Assert.Single(await _catalog.GetSetsAsync("alpha cmc>=5")).Code);
    }

    [Fact]
    public async Task PlainSearchAndSetListReadNoClock()
    {
        await LoadRegexCardsAsync("Angel", "Elf", "Wolf");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        Assert.Equal(["Angel"], await SearchNamesAsync(client, token, "Ang"));
        using var sets = await client.SendAsync(ApiFactory.Get("/api/cards/sets?q=Ang", token));
        sets.EnsureSuccessStatusCode();
        Assert.Equal(0, _clock.Reads);

        Assert.Equal(["Angel"], await SearchNamesAsync(client, token, "^ang", "&useRegex=true"));
        Assert.Equal(6, _clock.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task CancellationStopsTheScanEvenOnTheMatchThatExhaustsTheBudget(int cancelAt)
    {
        await LoadRegexCardsAsync([.. Enumerable.Range(0, 40).Select(i => $"Alpha {i}")]);
        using var leave = new CancellationTokenSource();
        _clock.Timestamp = read =>
        {
            if (read == cancelAt * 2 - 1)
                leave.Cancel();
            return read * 50L;
        };
        // Observe the action itself. Cancelling HttpClient could hide a server still scanning.
        var controller = new CardsController(_catalog, priceHistory: null!, cardHistory: null!);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.Search("^Al", useRegex: true, ct: leave.Token));
        Assert.Equal(leave.Token, error.CancellationToken);
        Assert.Equal(cancelAt * 2, _clock.Reads);
    }

    [Theory]
    [InlineData("s:abc r:rare", "1", "abc", "17", "promo")]
    [InlineData("r:mythic", "2", "abc", "3", "plain")]
    [InlineData("Amber", "2", "abc", "3", "plain")]
    [InlineData("s:abc s:xyz r:rare", "3", "xyz", "41", "recent")]
    public async Task SearchNamesTheExactPrintingShownInThePicker(
        string query, string variant, string set, string number, string image)
    {
        const string oracle = "00000000-0000-4000-8000-000000000001";
        const string prefix = "10000000-0000-4000-8000-00000000000";
        const string record = $$$"""
            {"oracle_id":"{{{oracle}}}","id":"{{{prefix}}}1","name":"Amber","type_line":"Instant","set":"abc","collector_number":"17","released_at":"2024-01-01","rarity":"rare","promo":true,"image_uris":{"normal":"promo"}}
            """;
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), $$$"""
            {{{record}}}
            {"oracle_id":"{{{oracle}}}","id":"{{{prefix}}}2","set":"abc","collector_number":"3","released_at":"2024-01-01","rarity":"mythic","image_uris":{"normal":"plain"}}
            {"oracle_id":"{{{oracle}}}","id":"{{{prefix}}}3","set":"xyz","collector_number":"41","released_at":"2025-01-01","rarity":"rare","promo":true,"image_uris":{"normal":"recent"}}
            """);
        await LoadSearchCardsAsync(record);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        var encoded = Uri.EscapeDataString(query);
        using var search = await client.SendAsync(ApiFactory.Get("/api/cards/search?q=" + encoded, token));
        search.EnsureSuccessStatusCode();
        var card = Assert.Single((await search.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        Assert.Equal(oracle, card.GetProperty("cardId").GetString());
        Assert.Equal(oracle, card.GetProperty("oracleId").GetString());
        var id = card.GetProperty("scryfallId").GetString();
        Assert.Equal(prefix + variant, id);

        using var picker = await client.SendAsync(ApiFactory.Get($"/api/cards/{oracle}/printings", token));
        picker.EnsureSuccessStatusCode();
        var prints = await picker.Content.ReadFromJsonAsync<JsonElement>();
        var chosen = Assert.Single(prints.EnumerateArray(), p => p.GetProperty("scryfallId").GetString() == id);
        var explore = await client.GetFromJsonAsync<JsonElement>("/api/explore/search?kind=card&q=" + encoded);
        var publicCard = Assert.Single(explore.EnumerateArray()).GetProperty("card");
        Assert.Equal(id, publicCard.GetProperty("scryfallId").GetString());
        foreach (var row in new[] { card, chosen, publicCard })
        {
            Assert.Equal(set, row.GetProperty("setCode").GetString());
            Assert.Equal(number, row.GetProperty("collectorNumber").GetString());
            Assert.Equal(image, row.GetProperty("imageUriNormal").GetString());
        }
    }

    private async Task LoadRarityCardsAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"a1","oracle_id":"a","set":"abc","released_at":"2024-01-01","rarity":"rare","image_uris":{"normal":"a-rare"}}
            {"id":"a2","oracle_id":"a","set":"xyz","released_at":"2025-01-01","rarity":"mythic","image_uris":{"normal":"a-mythic"}}
            {"id":"b1","oracle_id":"b","set":"abc","rarity":"mythic","image_uris":{"normal":"b-mythic"}}
            {"id":"b2","oracle_id":"b","set":"xyz","rarity":"rare","image_uris":{"normal":"b-rare"}}
            {"id":"c1","oracle_id":"c","set":"abc","rarity":"mythic","image_uris":{"normal":"c-plain"}}
            {"id":"c2","oracle_id":"c","set":"abc","rarity":"rare","promo":true,"image_uris":{"normal":"c-promo"}}
            {"id":"d1","oracle_id":"d","set":"def","set_name":"Delta","rarity":"common","image_uris":{"normal":"d-common"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"a","name":"Amber","type_line":"Instant","rarity":"mythic","legalities":{"commander":"legal"}}
            {"oracle_id":"b","name":"Blue","type_line":"Instant","rarity":"rare","legalities":{"commander":"legal"}}
            {"oracle_id":"c","name":"Copper","type_line":"Instant","rarity":"rare","image_uris":{"small":"old","normal":"c-promo"},"legalities":{"commander":"legal"}}
            {"oracle_id":"d","name":"Aardvark","type_line":"Instant","rarity":"rare","legalities":{"commander":"legal"}}
            """);
    }

    [Theory]
    [InlineData("s:ABC r:rare", "Amber:a-rare:rare,Copper:c-promo:rare")]
    [InlineData("r:mythic s:abc", "Blue:b-mythic:mythic,Copper:c-plain:mythic")]
    [InlineData("s:abc -r:rare", "Blue:b-mythic:mythic")]
    [InlineData("s:abc -r:mythic", "Amber:a-rare:rare")]
    [InlineData("s:abc r:rare -r:mythic", "Amber:a-rare:rare")]
    [InlineData("s:abc r:mythic -r:rare", "Blue:b-mythic:mythic")]
    public async Task SetRarityMatchesAnyVariantAndMinusRejectsTheWholeCard(string query, string expected)
    {
        await LoadRarityCardsAsync();
        var hits = await _catalog.SearchAsync(query);
        Assert.Equal(expected.Split(','), hits.Select(c => $"{c.Name}:{c.ImageUriNormal}:{c.Rarity}"));
    }

    [Fact]
    public async Task AMatchingVariantSuppliesTheImageEvenWhenTheMainRarityAlreadyMatches()
    {
        await LoadRarityCardsAsync();
        var hit = Assert.Single(await _catalog.SearchAsync("Copper s:abc r:rare"));
        Assert.Equal(("abc", "c-promo", "rare"), (hit.SetCode, hit.ImageUriNormal, hit.Rarity));
    }

    [Fact]
    public async Task RepeatedSetsUseTheNewestMatchingSetOnceAndExcludeAcrossAllOfThem()
    {
        await LoadRarityCardsAsync();
        var hits = await _catalog.SearchAsync("(s:ABC or s:\"xyz\") r:rare");
        Assert.Equal(["a-rare", "b-rare", "c-promo"], hits.Select(c => c.ImageUriNormal));
        Assert.Empty(await _catalog.SearchAsync("s:xyz s:abc -r:rare"));
        var later = await _catalog.SearchAsync("s:missing s:xyz s:abc r:rare");
        Assert.Equal(["a-rare", "b-rare", "c-promo"], later.Select(c => c.ImageUriNormal));
        var either = await _catalog.SearchAsync("s:abc s:xyz r:rare r:mythic");
        Assert.Equal(["a-mythic", "b-rare", "c-plain"], either.Select(c => c.ImageUriNormal));
    }

    [Fact]
    public async Task SetRarityPrefersAPricedVariantEvenWhenANewerSetMovesTheGlobalPriceWindow()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"a","set":"old","released_at":"2010-01-01","rarity":"rare","collector_number":"1","image_uris":{"normal":"first"}}
            {"id":"2","oracle_id":"a","set":"old","rarity":"rare","collector_number":"2","prices":{"usd":"1.00"},"image_uris":{"normal":"priced"}}
            {"id":"3","oracle_id":"a","set":"new","released_at":"2025-01-01","rarity":"mythic","image_uris":{"normal":"latest"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"a","name":"Amber","type_line":"Instant","rarity":"mythic"}
            """);
        var hit = Assert.Single(await _catalog.SearchAsync("s:old r:rare"));
        Assert.Equal(("priced", "2", "rare"), (hit.ImageUriNormal, hit.CollectorNumber, hit.Rarity));
    }

    [Theory]
    [InlineData("Copper", "c-plain")]
    [InlineData("r:rare", "b-rare")]
    [InlineData("-r:rare", "d-common,a-mythic,c-plain")]
    [InlineData("r:mythic", "a-mythic,c-plain")]
    public async Task WithoutASetTheUsualPrintingDeterminesBothRarityAndArt(string query, string expected)
    {
        await LoadRarityCardsAsync();
        Assert.Equal(expected.Split(','), (await _catalog.SearchAsync(query)).Select(c => c.ImageUriNormal));
    }

    [Fact]
    public async Task TheByNameFallbackStillShowsTheCardRecord()
    {
        await LoadRarityCardsAsync();
        var hit = Assert.Single(await _catalog.SearchAsync("Copper", literalName: true));
        Assert.Equal(("c-promo", "rare"), (hit.ImageUriNormal, hit.Rarity));
    }

    [Fact]
    public async Task PagingCountsOnlyDistinctCardsWithAMatchingPrinting()
    {
        await LoadRarityCardsAsync();
        // Aardvark sorts first but fails rarity. Amber and Blue each belong to two sets.
        const string query = "s:abc s:xyz s:def r:rare";
        Assert.Equal("a-rare", Assert.Single(await _catalog.SearchAsync(query, limit: 1)).ImageUriNormal);
        Assert.Equal("b-rare", Assert.Single(await _catalog.SearchAsync(query, limit: 1, offset: 1)).ImageUriNormal);
        Assert.Equal("c-promo", Assert.Single(await _catalog.SearchAsync(query, limit: 1, offset: 2)).ImageUriNormal);
        Assert.Empty(await _catalog.SearchAsync(query, limit: 1, offset: 3));
    }

    [Fact]
    public async Task SetPickerCountsMatchingCardsInEachSetEvenWhenTheSetNameMatches()
    {
        await LoadRarityCardsAsync();
        var sets = await _catalog.GetSetsAsync("r:rare");
        Assert.Equal([("XYZ", 1), ("ABC", 2)], sets.Select(s => (s.Code, s.CardCount)));
        Assert.Empty(await _catalog.GetSetsAsync("Delta r:rare"));
        var excluded = await _catalog.GetSetsAsync("-r:rare");
        Assert.Equal([("XYZ", 1), ("ABC", 1), ("DEF", 1)], excluded.Select(s => (s.Code, s.CardCount)));
    }

    [Fact]
    public async Task ASetNamedByTheTypedWordCountsOnlyWhatItsSearchKeeps()
    {
        await LoadRarityCardsAsync();
        Assert.Equal([("DEF", 0)], (await _catalog.GetSetsAsync("Delta r:common")).Select(s => (s.Code, s.CardCount)));
        Assert.Empty(await _catalog.SearchAsync("Delta s:def r:common"));
    }

    [Theory]
    [InlineData("goblin r:rare", 2)]
    [InlineData("-name:\"goblin\" r:rare", 1)]
    [InlineData("Goblin r:rare", 1, true)]
    [InlineData("Goblin r:rare", 1, false, true)]
    [InlineData("-name:\"^Gob\" r:rare", 2, false, true)]
    [InlineData("-name:\"Goblin\" r:rare", 2, true)]
    [InlineData("-name:\"guide\" r:rare", 3, false, false, true)]
    public async Task ARarityCountReadsSubtypesAsItsSearchDoes(
        string query,
        int expected,
        bool matchWord = false,
        bool useRegex = false,
        bool matchCase = false)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"g1","oracle_id":"g","set":"abc","rarity":"rare","image_uris":{"normal":"g"}}
            {"id":"h1","oracle_id":"h","set":"abc","rarity":"rare","image_uris":{"normal":"h"}}
            {"id":"i1","oracle_id":"i","set":"abc","rarity":"rare","image_uris":{"normal":"i"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"g","name":"Scout","type_line":"Creature — Goblin"}
            {"oracle_id":"h","name":"Goblin Guide","type_line":"Creature — Goblin Scout"}
            {"oracle_id":"i","name":"Elf","type_line":"Creature — Elf"}
            """);
        var sets = await _catalog.GetSetsAsync(query, matchCase: matchCase, matchWord: matchWord, useRegex: useRegex);
        var cards = await _catalog.SearchAsync($"{query} s:abc", matchCase: matchCase, matchWord: matchWord, useRegex: useRegex);
        Assert.Equal(expected, Assert.Single(sets).CardCount);
        Assert.Equal(expected, cards.Length);
    }

    [Fact]
    public async Task APrintingWithoutARarityTakesTheCardsRarity()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"n1","oracle_id":"n","set":"abc","image_uris":{"normal":"n"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"n","name":"Nameless","type_line":"Instant","rarity":"rare"}
            """);
        Assert.Equal("rare", Assert.Single(await _catalog.SearchAsync("s:abc r:rare")).Rarity);
        Assert.Single(await _catalog.SearchAsync("r:rare"));
        Assert.Empty(await _catalog.SearchAsync("s:abc -r:rare"));
        Assert.Equal(1, Assert.Single(await _catalog.GetSetsAsync("r:rare")).CardCount);
    }

    [Theory]
    [InlineData("s:abc -s:xyz r:rare", "c-promo")]
    [InlineData("-s:xyz r:mythic", "c-plain")]
    public async Task AnExcludedSetStillAppliesBesideARarity(string query, string expected)
    {
        await LoadRarityCardsAsync();
        Assert.Equal(expected, Assert.Single(await _catalog.SearchAsync(query)).ImageUriNormal);
    }

    [Fact]
    public async Task RecentNamesCheckAllNamedSetsBeforeDiscardingAReprint()
    {
        await LoadRarityCardsAsync();
        var rare = new HashSet<string> { "rare" };
        var sets = new HashSet<string> { "ABC", "def" };
        Assert.Equal(["Amber", "Copper"], await _catalog.GetRecentCardNamesAsync(sets, new HashSet<ManaColor>(), rare));
        sets.Add("xyz");
        var names = await _catalog.GetRecentCardNamesAsync(sets, new HashSet<ManaColor>(), rare);
        Assert.Equal(["Amber", "Blue", "Copper"], names.Order());
        Assert.Equal(["Amber", "Blue", "Copper", "Aardvark"], await _catalog.GetRecentCardNamesAsync(sets, new HashSet<ManaColor>()));
    }

    [Fact]
    public async Task AFilterAndItsNegativePartitionTheCatalogueBeforePaging()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"quest","set":"abc","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"quest","set":"def","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"door","set":"def","image_uris":{"normal":"https://img.invalid/3"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"quest","name":"Quest","layout":"adventure","type_line":"Legendary Creature — Goblin // Instant — Adventure","rarity":"rare","cmc":3,"color_identity":["R"],"oracle_text":"Draw a card.","legalities":{"modern":"legal"}}
            {"oracle_id":"door","name":"Door","layout":"modal_dfc","type_line":"Land // Instant — Adventure","cmc":0}
            {"oracle_id":"guide","name":"Guide","type_line":"Creature — Elf","rarity":"common","cmc":4,"color_identity":["R","G"]}
            {"oracle_id":"sage","name":"Sage","type_line":"Creature — Time Lord","cmc":2,"color_identity":["U"]}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q, string options = "") => SearchNamesAsync(client, token, q, options);

        string[] all = ["Door", "Guide", "Quest", "Sage"];
        string[] filters =
        [
            "t:land",
            "t:legendary",
            "t:goblin",
            "t:instant",
            "t:adventure",
            "T:\"Time Lord\",",
            "(t:goblin or t:elf)",
            "(t:goblin t:legendary)",
            "[(t:elf or t:adventure) -t:legendary]",
            "c:r",
            "c:m",
            "c:c",
            "r:rare",
            "cmc=3",
            "cmc<=3",
            "cmc>=3",
            "s:ABC",
            "f:modern",
            "format:modern",
            "o:\"draw a card\"",
            "name:\"Quest\"",
            "name:\"goblins\""
        ];
        foreach (var filter in filters)
        {
            var included = await Search(filter);
            var excluded = await Search("-" + filter);
            Assert.NotEmpty(included);
            Assert.NotEmpty(excluded);
            Assert.Equal(all, included.Concat(excluded).Order());
        }
        Assert.Equal(["Door", "Guide", "Sage"], await Search("-t:adventure"));
        Assert.Equal(["Door", "Guide", "Sage"], await Search("-(t:goblin t:legendary)"));
        Assert.Equal(["Guide", "Sage"], await Search("t:creature -t:instant"));
        Assert.Equal(["Guide", "Quest"], await Search("t:creature (t:elf or t:goblin)"));
        Assert.Equal(["Sage"], await Search("t:creature -(t:elf or t:goblin)"));
        Assert.Equal(["Door"], await Search("s:def -s:abc"));
        Assert.Equal(all, await Search("-s:missing"));
        Assert.Equal(["Door", "Sage"], await Search("-c:r", "&colorMode=includes"));
        Assert.Equal(["Guide"], await Search("t:creature -r:rare -cmc<=3"));
        Assert.Equal(["Guide"], await Search("t:creature -name:\"^Q\" -o:missing", "&useRegex=true&limit=1"));
        Assert.Equal(all, await Search("-name:\"Que\"", "&matchWord=true"));
        Assert.Equal(["Guide"], await Search("(name:\"Guide\" or o:draw) -r:rare"));
        Assert.Equal(["Sage"], await Search("-name:\"^Q\"", "&useRegex=true&offset=2"));
        Assert.Equal(all, await Search("-o:draw", "&matchCase=true"));
        // Only a plain name search reads a plural subtype, with a minus as without.
        Assert.Equal(all, await Search("-name:\"goblins\"", "&matchWord=true"));
        Assert.Equal(all, await Search("-name:\"goblins\"", "&useRegex=true"));
        // A quote before a comma closes for a type word right after a bracket and a minus.
        Assert.Equal(["Door", "Guide", "Sage"], await Search("(-t:\"goblin\",)"));
        Assert.Equal(["Door", "Guide", "Sage"], await Search("[-t:\"goblin\",]"));
        // Nothing starts with a small q, so a matched case leaves every card in.
        Assert.Equal(all, await Search("-name:\"^q\"", "&useRegex=true&matchCase=true"));
        // A comma after a format is dropped, as after a type or a rarity.
        Assert.Equal(["Quest"], await Search("f:modern,"));
        Assert.Equal(["Door", "Guide", "Sage"], await Search("-f:modern,"));
    }

    [Theory]
    [InlineData("c:r,t:goblin")]
    [InlineData("c:r,-t:goblin")]
    [InlineData("c:r-t:goblin")]
    [InlineData("t:elf,c:r")]
    [InlineData("r:rare;-c:r")]
    [InlineData("o:\"draw\"-t:land")]
    [InlineData("(t:goblin)r:rare")]
    [InlineData("name:\"Bolt\".cmc>=1")]
    [InlineData("--t:land")]
    [InlineData("'t:elf")]
    [InlineData("2’s:abc")]
    [InlineData("a'-t:elf")]
    [InlineData("c:r't:goblin")]
    [InlineData("s:lea’t:elf")]
    [InlineData("Urza's:lea")]
    [InlineData("goblin'cmc=3")]
    [InlineData("c:r's:lea")]
    [InlineData("-c:r't:goblin")]
    public async Task AFilterGluedToOtherTextIsRefusedNotLost(string query)
    {
        await LoadAsync("Lightning");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);

        foreach (var path in new[] { "search", "sets" })
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/{path}?q={Uri.EscapeDataString(query)}", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Put a space before each filter.", problem.GetProperty("detail").GetString());
        }
    }

    [Theory]
    [InlineData("Urza's: x")]
    [InlineData("don't: x")]
    [InlineData("Urza’s: x")]
    [InlineData("don’t: x")]
    [InlineData("Urza's:")]
    public async Task ApostrophesBetweenLettersKeepFilterLikeEndingsInTheName(string text)
    {
        await LoadRegexCardsAsync(text + " Z", "Other", text + " A");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);

        Assert.Equal([text + " A", text + " Z"], await SearchNamesAsync(client, token, text));
    }

    [Fact]
    public async Task LiteralBracketsAndValidShortPatternsStillReturnNoCards()
    {
        await LoadAsync("Alpha");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);

        Assert.Empty(await SearchNamesAsync(client, token, "((("));
        Assert.Empty(await SearchNamesAsync(client, token, ".", "&useRegex=true"));
        Assert.Equal(["Alpha A", "Alpha Z"], await SearchNamesAsync(client, token, "^A", "&useRegex=true"));
    }

    [Fact]
    public async Task FiltersHeldByABracketOrQuotedAreNotRefused()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"scout","name":"Scout","type_line":"Creature — Goblin Elf","color_identity":["G"]}
            {"oracle_id":"note","name":"Cost: a,t:land","type_line":"Land"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q, string options = "") => SearchNamesAsync(client, token, q, options);

        Assert.Equal(["Scout"], await Search("(t:goblin)t:elf"));
        Assert.Equal(["Scout"], await Search("(t:goblin)-c:r"));
        Assert.Equal(["Cost: a,t:land"], await Search("name:\"a,t:land\""));
        Assert.Equal(["Cost: a,t:land"], await Search("Cost:"));
        // One excluded word is enough to read a regex query's filters.
        Assert.Equal(["Scout"], await Search("^Sc -t:land", "&useRegex=true"));
        // A set of characters in a regex is not a filter.
        Assert.Equal(["Cost: a,t:land"], await Search("[,r:]", "&useRegex=true"));
    }

    [Fact]
    public async Task ExclusionsBesidesTypeWordsStopAtThirtyTwo()
    {
        await LoadAsync("Lightning");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        var most = string.Join(' ', Enumerable.Repeat("-o:zz", 32));

        Assert.Equal(["Lightning A", "Lightning Z"], await SearchNamesAsync(client, token, most + " -t:land"));
        foreach (var path in new[] { "search", "sets" })
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/{path}?q={Uri.EscapeDataString(most + " -r:rare")}", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Use at most 32 minus filters besides type words.", problem.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task HyphensInNamesAndSeparatedMinusStayLiteral()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"like","name":"Jace-like","type_line":"Land"}
            {"oracle_id":"jace","name":"Jace","type_line":"Land"}
            {"oracle_id":"wisp","name":"Will-o'-the-Wisp","type_line":"Creature"}
            {"oracle_id":"note","name":"Note -t:land -pow>3","type_line":"Instant"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q) => SearchNamesAsync(client, token, q);

        Assert.Empty(await Search("-"));
        Assert.Equal(["Jace-like"], await Search("- t:land"));
        Assert.Equal(["Jace-like"], await Search("-like"));
        Assert.Empty(await Search("-like -t:land"));
        // "id:" is refused only with a minus, and a minus alone makes no field of "foo".
        Assert.Empty(await Search("id:r"));
        Assert.Empty(await Search("-foo:bar"));
        Assert.Equal(["Jace-like"], await Search("Jace-like"));
        Assert.Equal(["Will-o'-the-Wisp"], await Search("will-o'-the-wisp"));
        Assert.Equal(["Note -t:land -pow>3"], await Search("\"-t:land -pow>3\""));
        Assert.Equal(["Note -t:land -pow>3"], await Search("(name:\"-t:land -pow>3\" or o:\"-t:land -pow>3\") -t:land"));
        // In regex mode "-(" opens no filter group: here it is inside a set of characters.
        Assert.Equal(["Jace-like", "Note -t:land -pow>3", "Will-o'-the-Wisp"],
            await SearchNamesAsync(client, token, "[-(]", "&useRegex=true"));
    }

    [Fact]
    public async Task PhoneQuotesAndStraySignsSelectTheSameWordWithEitherSign()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"doctor","name":"Doctor","type_line":"Creature — Time Lord"}
            {"oracle_id":"hill","name":"Hill","type_line":"Land"}
            {"oracle_id":"scout","name":"Scout","type_line":"Creature — Goblin","oracle_text":"Draw a card."}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q) => SearchNamesAsync(client, token, q);

        foreach (var filter in new[] { "t:“time lord”", "T:„Time Lord‟", "t:«time lord»" })
        {
            Assert.Equal(["Doctor"], await Search(filter));
            Assert.Equal(["Hill", "Scout"], await Search("-" + filter));
        }
        foreach (var filter in new[] { "t:“goblin”", "t:(goblin)", "t::goblin", "t:goblin!", "t:'goblin'", "o:draw\"", "(t:goblin!)" })
        {
            Assert.Equal(["Scout"], await Search(filter));
            Assert.Equal(["Doctor", "Hill"], await Search("-" + filter));
        }
        foreach (var filter in new[] { "t:‘goblin’", "t:(goblin) Scout", "t:(goblin)!" })
            Assert.Equal(["Scout"], await Search(filter));
        Assert.Equal(["Hill"], await Search("-t:(goblin) l"));
        Assert.Equal(["Doctor"], await Search("-(t:(land)) -t:(goblin)"));
        foreach (var filter in new[] { "s:zzzz", "t:goblni", "(t:”goblin)", "t:!", "t:'", "t:()", "t:\"“goblin\"", "t:(goblin)x", "t:(goblin or t:land)", "t:(goblin land)" })
            Assert.Empty(await Search(filter));
        foreach (var filter in new[] { "-s:zzzz", "-t:goblni" })
            Assert.Equal(["Doctor", "Hill", "Scout"], await Search(filter));
    }

    [Fact]
    public async Task RulesTextKeepsLiteralPunctuationInBothDirections()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"plain","name":"Plain","type_line":"Creature","oracle_text":"Go cant tap 11"}
            {"oracle_id":"signs","name":"Signs","type_line":"Artifact","oracle_text":"Go! Can't (tap): +1/+1"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        foreach (var value in new[] { "!", "'", "(", ")", ":", "+", "/", "Go! Can't (tap): +1/+1" })
        {
            Assert.Equal(["Signs"], await SearchNamesAsync(client, token, $"o:«{value}»"));
            Assert.Equal(["Plain"], await SearchNamesAsync(client, token, $"-o:\"{value}\""));
        }
        Assert.Equal(["Signs"], await SearchNamesAsync(client, token, "o:Go!"));
        Assert.Equal(["Plain"], await SearchNamesAsync(client, token, "-o:can't"));
        // A quote after a sign ends a quoted ability, so it stays part of the word.
        Assert.Empty(await SearchNamesAsync(client, token, "o:!\""));
        Assert.Equal(["Plain", "Signs"], await SearchNamesAsync(client, token, "-o:!\""));
        Assert.Equal(["Plain"], await SearchNamesAsync(client, token, "o:11\""));
    }

    [Fact]
    public async Task LiteralQuotesMatchStoredCardTextAndRankAnExactNameBeforeRulesText()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"mage","name":"Mage “Ace”","type_line":"Creature"}
            {"oracle_id":"book","name":"Book","type_line":"Artifact","oracle_text":"Find Mage „Ace‟."}
            {"oracle_id":"other","name":"Mage Ace","type_line":"Creature"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        const string query = "(name:\"Mage “Ace”\" or o:\"Mage “Ace”\")";
        Assert.Equal(["Mage “Ace”", "Book"], await SearchNamesAsync(client, token, query, "&matchCase=true"));
        Assert.Equal(["Book"], await SearchNamesAsync(client, token, "o:\"Find Mage „Ace‟.\""));
        Assert.Equal(["Book"], await SearchNamesAsync(client, token, "o:«Find Mage»"));
        Assert.Equal(["Book", "Mage Ace"], await SearchNamesAsync(client, token, "-name:\"Mage “Ace”\""));
        // Match case compares ordinally, so only folding the stored name finds the curly card.
        Assert.Equal(["Book", "Mage Ace"], await SearchNamesAsync(client, token, "-name:\"\"Ace\"\"", "&matchCase=true"));
    }

    [Fact]
    public async Task CurlyMarksInsideStraightQuotesAndTypedApostrophesStillFindTheCard()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"elf","name":"Elf","type_line":"Creature — Elf","oracle_text":"It has \"{T}: Add {G}.\""}
            {"oracle_id":"goblin","name":"Goblin","type_line":"Creature — Goblin","oracle_text":"It can't block."}
            {"oracle_id":"mine","name":"Mine","type_line":"Land — Urza’s Power-Plant","oracle_text":"x\"y\""}
            {"oracle_id":"tower","name":"Tower","type_line":"Land — Urza's Tower","oracle_text":"x\"y"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q) => SearchNamesAsync(client, token, q);

        Assert.Equal(["Elf"], await Search("o:\"has “{T}: Add\""));
        Assert.Equal(["Goblin", "Mine", "Tower"], await Search("-o:\"has “{T}: Add\""));
        foreach (var filter in new[] { "t:urza’s", "t:‘urza's", "(t:urza’s or t:pilot)" })
            Assert.Equal(["Mine", "Tower"], await Search(filter));
        Assert.Equal(["Elf", "Goblin"], await Search("-t:urza’s"));
        Assert.Equal(["Mine"], await Search("t:(power-plant)"));
        foreach (var filter in new[] { "o:can’t", "o:can‘t", "o:can’t t:goblin" })
            Assert.Equal(["Goblin"], await Search(filter));
        Assert.Equal(["Elf", "Mine", "Tower"], await Search("-o:can’t"));
        // Two quotes belong to the word; only a lone closing one is a stray.
        Assert.Equal(["Mine"], await Search("o:x\"y\""));
    }

    [Fact]
    public async Task RegexKeepsLiteralCurlyQuotesWhileFiltersAcceptPhoneQuotes()
    {
        await LoadRegexCardsAsync("Mage “Ace”", "Mage \"Ace\"", "Other");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = RegexClient(api);
        var token = await SignInAsync(api, client);
        Task<string[]> Search(string q) => SearchNamesAsync(client, token, q, "&useRegex=true");

        Assert.Equal(["Mage “Ace”"], await Search("^Mage “Ace”$"));
        Assert.Equal(["Mage “Ace”"], await Search("^Mage “Ace”$ t:«instant»"));
        Assert.Equal(["Mage “Ace”"], await Search("name:\"^Mage “Ace”$\""));
        Assert.Equal(["Mage \"Ace\"", "Other"], await Search("-name:\"^Mage “Ace”$\""));
        // The closing mark stands after a space and more marks: the pattern still ends there.
        Assert.Equal(["Mage “Ace”"], await Search("name:“^Mage “Ace”$”"));
        // A straight quote in a pattern is not a curly one, in the text or in an exclusion.
        Assert.Equal(["Mage \"Ace\""], await Search("^Mage \"Ace\"$"));
        Assert.Equal(["Mage “Ace”", "Other"], await Search("-name:\"^Mage.\"Ace\"$\""));
        // A pattern that opens with "-(" inside a set of characters holds no filter.
        Assert.Equal(["Mage “Ace”"], await Search("[-(]*“Ace”$"));
        Assert.Equal(["Other"], await Search("name:“^O”"));
        Assert.Equal(["Other"], await Search("name:«^O» -t:“land”"));
    }

    [Fact]
    public async Task UnsupportedMinusReturnsOneFixedDetail()
    {
        await LoadAsync("Lightning");
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        string[] queries =
        [
            "-pow>3",
            "-pow:3",
            "-mv<=3",
            "-cmc>3",
            "-id:r",
            "-identity:r",
            "t:land -tou=2",
            "-f:timeless",
            "-r:private",
            "-t:",
            "-t:\"goblin",
            "-t:\"time lord",
            "-(t:\"goblin)",
            "-t:!",
            "-t:'",
            "-(t:!)",
            "-(t:goblin or t:')",
            "-t:(goblin",
            "-t:(goblin or t:elf)",
            "-t:(goblin elf)",
            "-t:(goblin)x",
            "-t:\"“goblin\"",
            "-(t:\"“goblin\")",
            "-(t:”goblin)",
            "-t:„goblin",
            "-[t:goblin»]",
            "-[t:\"goblin]",
            "-(t:goblin or [t:\"elf])",
            "-t:goblin\"",
            "-(t:elf or t:gob\"lin)",
            "-name:\"bolt",
            "-o:\"draw",
            "-(t:goblin or pow>3)",
            "-(t:goblin or cmc>3)",
            "-(t:elf (c:r))",
            "-(r:rare or r:common)"
        ];
        foreach (var query in queries)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?q={Uri.EscapeDataString(query)}", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("A minus is not supported here.", problem.GetProperty("detail").GetString());
        }
    }

    [Theory]
    [InlineData("t:vehicle", "Cart,Flagship")]
    [InlineData("t:Background", "Heritage")]
    [InlineData("t:legendary t:vehicle", "Flagship")]
    [InlineData("(t:legendary OR t:snow) t:vehicle", "Cart,Flagship")]
    [InlineData("t:creature t:goblin", "Scout")]
    [InlineData("t:goblni", "")]
    [InlineData("t:elf", "")]
    [InlineData("t:\"Time Lord\"", "Doctor")]
    [InlineData("t:lord", "")]
    [InlineData("t:assembly-worker", "Builder")]
    [InlineData("t:vehicle -t:artifact", "")]
    [InlineData("type:creature OR t:vehicle", "Cart,Flagship")]
    [InlineData("[t:creature OR t:instant] t:goblin", "Scout,Trick")]
    [InlineData("(t:goblin OR t:warrior)", "Builder,Rite,Scout,Trick")]
    [InlineData("t:kindred", "Rite,Trick")]
    [InlineData("t:tribal", "Rite,Trick")]
    [InlineData("t:instant", "Trick")]
    [InlineData("t:goblin", "Rite,Scout,Trick")]
    [InlineData("t:kindred t:instant t:goblin", "Trick")]
    [InlineData("t:artifact t:creature", "Builder")]
    [InlineData("t:pilot", "Driver // Ship")]
    [InlineData("t:creature, t:goblin;", "Scout")]
    [InlineData("t:\"vehicle\",", "Cart,Flagship")]
    [InlineData("t:\"creature\", t:goblin", "Scout")]
    [InlineData("t:\"Time Lord\",", "Doctor")]
    [InlineData("t:\"vehicle", "")]
    [InlineData("t:\"creature", "")]
    public async Task TypeWordsMatchWholeValuesAndKeepGroupedAlternatives(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"cart","name":"Cart","type_line":"Snow Artifact — Vehicle"}
            {"oracle_id":"ship","name":"Flagship","type_line":"Legendary Artifact — Vehicle"}
            {"oracle_id":"background","name":"Heritage","type_line":"Legendary Enchantment — Background"}
            {"oracle_id":"scout","name":"Scout","type_line":"Creature — Goblin Warrior"}
            {"oracle_id":"spell","name":"Trick","type_line":"Kindred Instant — Goblin"}
            {"oracle_id":"rite","name":"Rite","type_line":"Kindred Enchantment — Goblin"}
            {"oracle_id":"shelf","name":"Shelf","type_line":"Artifact — Shelf"}
            {"oracle_id":"doctor","name":"Doctor","type_line":"Legendary Snow Creature — Time Lord Doctor"}
            {"oracle_id":"builder","name":"Builder","type_line":"Artifact Creature — Assembly-Worker Warrior"}
            {"oracle_id":"driver","name":"Driver // Ship","type_line":"Creature — Human Pilot // Artifact — Vehicle"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);

        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), await SearchNamesAsync(client, token, query));
    }

    [Theory]
    [InlineData("(t:goblin or t:elf)", "Both,Guide,Scout")]
    [InlineData("t:goblin or t:elf", "Both,Guide,Scout")]
    [InlineData("t:goblin t:elf", "Both")]
    [InlineData("[t:goblin]t:elf", "Both")]
    [InlineData("(t:\"goblin)", "")]
    [InlineData("t:goblin or (t:\"elf)", "Both,Scout")]
    [InlineData("-(t:\"goblin\")", "Castle,Charm,Flash,Guide,Hill,Ice,Walker")]
    [InlineData("-(t:elf or t:\"\")", "Castle,Charm,Flash,Hill,Ice,Scout,Walker")]
    [InlineData("(t:instant or t:aura)", "Charm,Flash")]
    [InlineData("(t:legendary or t:snow) t:land", "Castle,Ice")]
    [InlineData("(t:goblni or t:elf)", "Both,Guide")]
    [InlineData("t:elf or t:goblni", "Both,Guide")]
    [InlineData("t:goblin or t:elf t:legendary", "Both,Guide,Scout")]
    [InlineData("t:goblin (r:rare or r:common) t:elf", "Both")]
    [InlineData("t:goblin or (c:r) t:elf", "Guide,Scout")]
    // A bracket splits a word anywhere, and punctuation after it changes nothing.
    [InlineData("r:rare(t:goblin)", "Both")]
    [InlineData("r:common(t:elf)", "Guide")]
    [InlineData("(t:legendary t:elf), c:r", "Guide")]
    [InlineData("(t:goblin t:elf). or t:aura", "Both,Charm")]
    [InlineData("(t:instant), or t:aura", "Charm,Flash")]
    [InlineData("t:(goblin or elf)", "")]
    [InlineData("-t:land", "Both,Charm,Flash,Guide,Scout,Walker")]
    [InlineData("-t:legendary", "Both,Charm,Flash,Hill,Ice,Scout")]
    [InlineData("-t:goblin", "Castle,Charm,Flash,Guide,Hill,Ice,Walker")]
    [InlineData("-(t:goblin or t:elf)", "Castle,Charm,Flash,Hill,Ice,Walker")]
    [InlineData("-[(t:goblin)]", "Castle,Charm,Flash,Guide,Hill,Ice,Walker")]
    [InlineData("-( t:goblin ) or t:warrior", "Castle,Charm,Flash,Guide,Hill,Ice,Scout,Walker")]
    [InlineData("t:creature -t:goblin", "Guide")]
    [InlineData("t:elf or -t:creature", "Both,Castle,Charm,Flash,Guide,Hill,Ice,Walker")]
    [InlineData("-(t:goblin t:legendary)", "Both,Castle,Charm,Flash,Guide,Hill,Ice,Scout,Walker")]
    [InlineData("-(-t:goblin)", "Both,Scout")]
    [InlineData("c:r -(t:goblin or -t:creature)", "Guide")]
    // "or" joins the type words around it, wherever the other filters stand.
    [InlineData("t:goblin c:r or t:elf", "Guide,Scout")]
    [InlineData("t:goblin or t:elf c:r", "Guide,Scout")]
    [InlineData("t:goblin or r:rare or t:elf", "Both")]
    [InlineData("or t:aura", "Charm")]
    [InlineData("t:goblin) t:elf", "Both")]
    [InlineData("t:goblni or t:aura or t:legendary or t:land or t:aura", "Castle,Charm,Guide,Hill,Ice,Walker")]
    [InlineData("(t:aura or t:goblin t:elf)", "Both,Charm")]
    [InlineData("(name:\"Scout\" or o:\"Guide\") (t:goblin or t:elf)", "Scout,Guide")]
    [InlineData("(t:goblin or t:elf) -t:legendary", "Both,Scout")]
    [InlineData("(t:goblin or t:elf) c:r", "Guide,Scout")]
    [InlineData("Scout (t:goblin or t:elf)", "Scout")]
    [InlineData("((t:goblin or t:elf) t:legendary or t:aura)", "Charm,Guide")]
    [InlineData("((t:legendary t:land) or (t:creature t:warrior))", "Castle,Scout")]
    [InlineData("((t:goblin or t:elf))", "Both,Guide,Scout")]
    [InlineData("(t:goblin or t:elf) (t:legendary or t:warrior)", "Guide,Scout")]
    [InlineData("t:legendary (t:creature OR t:planeswalker)", "Guide,Walker")]
    public async Task TypeAlternativesStayInsideTheirGroupAndOtherFiltersStillApply(string query, string expected)
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"both","name":"Both","type_line":"Creature — Goblin Elf","rarity":"rare"}
            {"oracle_id":"guide","name":"Guide","type_line":"Legendary Creature — Elf","color_identity":["R"],"oracle_text":"Guide","rarity":"common"}
            {"oracle_id":"scout","name":"Scout","type_line":"Creature — Goblin Warrior","color_identity":["R"]}
            {"oracle_id":"flash","name":"Flash","type_line":"Instant","color_identity":["R"]}
            {"oracle_id":"charm","name":"Charm","type_line":"Enchantment — Aura"}
            {"oracle_id":"castle","name":"Castle","type_line":"Legendary Land"}
            {"oracle_id":"ice","name":"Ice","type_line":"Snow Land"}
            {"oracle_id":"hill","name":"Hill","type_line":"Land"}
            {"oracle_id":"walker","name":"Walker","type_line":"Legendary Planeswalker"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);

        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), await SearchNamesAsync(client, token, query));
    }

    // A query that loses its type filter lists the whole catalogue. The oracle is the
    // reader before grouping: "t:" or "-t:" at the start, after a space or after an opening bracket,
    // outside quotes, with something left of the word once closers and punctuation go.
    [Fact]
    public void EveryQueryWithATypeWordKeepsATypeFilter()
    {
        string[] pieces = ["t:goblin", "t:elf", "t:", "-", "(", ")", "[", "]", ",", ".", ";", " ", " ", "or", "r:rare", "c:r", "x", "-t:land", " o:\"(t:elf) x\" ", " t:\"Time Lord\" ", "-t:goblin", "-(", "-["];
        var random = new Random(1117);
        var queries = new List<string> { "-(t:goblin or pow>3)", "r:mythic(t:goblin)", "-(t:goblin or t:elf)", "t:(goblin", "t:)x", "(t:creature).", "x t:[elf]" };
        for (var i = 0; i < 600; i++)
            queries.Add(string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => pieces[random.Next(pieces.Length)])));

        var expected = queries.Where(q => Regex.IsMatch(
            Regex.Replace(q.Replace("t:\"Time Lord\"", "t:Q"), "\"[^\"]*\"", "Q"),
            @"(?<![^\s(\[])-?t:(?=\S*[^\s)\],;.])", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))).ToArray();

        Assert.True(expected.Length > 200, $"Only {expected.Length} queries carry a type word.");
        Assert.Equal("", string.Join(" | ", expected.Where(q => CardQuery.ParseTypes(q).Empty)));
    }

    [Fact]
    public async Task TypeSearchRejectsExcessDepthAndTermsWithinTheQueryLengthLimit()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"hill","name":"Hill","type_line":"Land"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);

        async Task Reject(string query, string detail)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/search?q={Uri.EscapeDataString(query)}", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(detail, problem.GetProperty("detail").GetString());
        }

        var deep = new string('(', 32) + "t:land" + new string(')', 32);
        Assert.Equal(["Hill"], await SearchNamesAsync(client, token, deep));
        await Reject($"({deep})", "Use at most 32 levels of brackets in a type search.");
        var many = string.Concat(Enumerable.Repeat("t: ", 255)) + "t:land";
        Assert.Equal(["Hill"], await SearchNamesAsync(client, token, many));
        await Reject(many + " t:", "Use at most 256 type words.");
        Assert.Equal(["Hill"], await SearchNamesAsync(client, token, "-" + deep.Replace("t:land", "-t:land")));
        await Reject($"-({deep})", "Use at most 32 levels of brackets in a type search.");
        await Reject(many + " -t:land", "Use at most 256 type words.");
    }

    [Fact]
    public async Task SearchReadsAllPartsOnOneSideButReturnsOnlyFrontCharacteristics()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"quest","name":"Quest","layout":"adventure","type_line":"Creature — Giant // Instant — Adventure"}
            {"oracle_id":"lord","name":"Lord","layout":"adventure","type_line":"Legendary Creature — Giant // Instant — Adventure"}
            {"oracle_id":"sign","name":"Sign","layout":"adventure","type_line":"Creature — Dragon","card_faces":[{"type_line":"Creature — Dragon"},{"type_line":"Sorcery — Omen"}]}
            {"oracle_id":"cook","name":"Cook","layout":"prepare","type_line":"Creature — Warlock // Sorcery — Lesson"}
            {"oracle_id":"pair","name":"Pair","layout":"split","type_line":"Sorcery // Instant — Arcane"}
            {"oracle_id":"sage","name":"Sage","layout":"flip","type_line":"Creature — Human // Legendary Enchantment — Aura"}
            {"oracle_id":"day","name":"Day","layout":"transform","type_line":"Creature — Human // Legendary Enchantment — Aura"}
            {"oracle_id":"door","name":"Door","layout":"modal_dfc","type_line":"Land // Instant — Arcane"}
            {"oracle_id":"trick","name":"Trick","type_line":"Kindred Instant — Goblin"}
            {"oracle_id":"rite","name":"Rite","type_line":"Tribal Sorcery — Elf"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);

        Assert.Equal(["Lord", "Quest"], await SearchNamesAsync(client, token, "t:adventure"));
        // The front part keeps its own supertype beside the words of the other part.
        Assert.Equal(["Lord"], await SearchNamesAsync(client, token, "t:legendary t:instant"));
        Assert.Equal(["Sign"], await SearchNamesAsync(client, token, "t:omen"));
        Assert.Equal(["Sign"], await SearchNamesAsync(client, token, "t:omen t:dragon"));
        Assert.Equal(["Lord", "Pair", "Quest", "Trick"], await SearchNamesAsync(client, token, "t:instant"));
        Assert.Equal(["Pair"], await SearchNamesAsync(client, token, "t:arcane"));
        Assert.Equal(["Cook"], await SearchNamesAsync(client, token, "t:lesson t:warlock"));
        Assert.Equal(["Sage"], await SearchNamesAsync(client, token, "t:legendary t:aura t:enchantment"));
        Assert.Equal(["Rite", "Trick"], await SearchNamesAsync(client, token, "t:Kindred"));

        using var response = await client.SendAsync(ApiFactory.Get("/api/cards/search?q=t%3Ainstant", token));
        response.EnsureSuccessStatusCode();
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        var types = rows.EnumerateArray().ToDictionary(
            row => row.GetProperty("name").GetString()!,
            row => Assert.Single(row.GetProperty("cardTypes").EnumerateArray()).GetString());
        Assert.Equal("Instant", types["Trick"]);
        Assert.Equal("Creature", types["Quest"]);
        Assert.Equal("Sorcery", types["Pair"]);
    }

    [Fact]
    public async Task ExploreCardSearchRejectsAnUnknownSubtypeEvenBesideAKnownType()
    {
        await LoadSearchCardsAsync("""
            {"oracle_id":"scout","name":"Scout","type_line":"Creature — Goblin Warrior"}
            {"oracle_id":"guide","name":"Guide","type_line":"Creature — Elf"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();

        const string url = "/api/explore/search?kind=card&q=t%3Acreature%20t%3A";
        var hits = await client.GetFromJsonAsync<JsonElement>(url + "goblin");
        Assert.Equal("Scout", Assert.Single(hits.EnumerateArray()).GetProperty("name").GetString());
        var misses = await client.GetFromJsonAsync<JsonElement>(url + "goblni");
        Assert.Empty(misses.EnumerateArray());
        var either = await client.GetFromJsonAsync<JsonElement>("/api/explore/search?kind=card&q=t%3Agoblin%20or%20t%3Aelf");
        Assert.Equal(["Guide", "Scout"], either.EnumerateArray().Select(row => row.GetProperty("name").GetString()));
        var excluded = await client.GetFromJsonAsync<JsonElement>("/api/explore/search?kind=card&q=-t%3Agoblin");
        Assert.Equal("Guide", Assert.Single(excluded.EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task SetNameMatchesStillRequireAPrintingWithTheRequestedTypes()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), """
            {"id":"1","oracle_id":"sword","set":"abc","set_name":"Dawn","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"charm","set":"def","set_name":"Dawn Again","image_uris":{"normal":"https://img.invalid/2"}}
            {"id":"3","oracle_id":"sword","set":"ghi","set_name":"Dusk","image_uris":{"normal":"https://img.invalid/3"}}
            {"id":"4","oracle_id":"hill","set":"jkl","set_name":"Dawn Land","image_uris":{"normal":"https://img.invalid/4"}}
            """);
        await LoadSearchCardsAsync("""
            {"oracle_id":"sword","name":"Sword","type_line":"Artifact — Equipment"}
            {"oracle_id":"charm","name":"Charm","type_line":"Enchantment — Aura"}
            {"oracle_id":"hill","name":"Hill","type_line":"Land"}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        async Task<string[]> Sets(string query)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/cards/sets?q={Uri.EscapeDataString(query)}", token));
            response.EnsureSuccessStatusCode();
            var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
            return [.. rows.EnumerateArray().Select(row => row.GetProperty("code").GetString()!)];
        }

        Assert.Equal(["ABC"], await Sets("Dawn t:equipment"));
        Assert.Equal(["ABC"], await Sets("Dawn t:«equipment»"));
        Assert.Equal(["DEF", "JKL"], await Sets("Dawn -t:“equipment”"));
        // A card type alone does not ask a set matching by name for a printing.
        Assert.Equal(["ABC", "DEF", "JKL"], await Sets("Dawn t:artifact"));
        // One side of a group that names a subtype is enough to ask for a printing.
        Assert.Equal(["ABC", "DEF"], await Sets("Dawn (t:artifact or t:aura)"));
        Assert.Equal(["ABC", "JKL"], await Sets("Dawn (t:artifact t:equipment or t:land)"));
        Assert.Equal(["DEF"], await Sets("Dawn (t:equipment t:aura or t:aura)"));
        Assert.Equal(["DEF"], await Sets("t:aura"));
        Assert.Empty(await Sets("Dawn t:goblni"));
        Assert.Equal(["DEF"], await Sets("Dawn (t:goblni or t:aura)"));
        Assert.Equal(["DEF", "JKL"], await Sets("Dawn -t:equipment"));
        Assert.Equal(["ABC", "DEF"], await Sets("Dawn -t:land"));
        Assert.Equal(["DEF", "JKL"], await Sets("Dawn -s:abc"));
        Assert.Equal(["ABC", "DEF", "GHI"], await Sets("-t:land"));
        Assert.Equal(["DEF", "JKL"], await Sets("-s:abc"));
        // An exclusion inside one side of an OR asks a set matching by name for a printing too.
        Assert.Equal(["ABC", "JKL"], await Sets("Dawn (t:land or t:artifact -t:creature)"));
        // The set list reads no plural subtype out of a name.
        Assert.Equal(["ABC", "DEF", "JKL"], await Sets("Dawn -name:\"equipments\""));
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

    // Oracle rows reduced to the characteristics and ability lines under test. Force even the
    // token into the Commander pool and omit layout so the token check itself has to reject it.
    private const string Leaders = """
        {"oracle_id":"50b14338-9318-4327-a1dd-c0ef38903cc4","name":"Skysovereign, Consul Flagship","type_line":"Legendary Artifact — Vehicle","power":"6","toughness":"5","legalities":{"commander":"legal"}}
        {"oracle_id":"8d6f82d9-5c5b-4c41-8857-c0936f2d894c","name":"Hearthhull, the Worldseed","type_line":"Legendary Artifact — Spacecraft","power":"6","toughness":"7","legalities":{"commander":"legal"}}
        {"oracle_id":"11323af4-b8b8-4ca9-932f-377c7fd77dea","name":"The Eternity Elevator","type_line":"Legendary Artifact — Spacecraft","legalities":{"commander":"legal"}}
        {"oracle_id":"07d0b06b-80cb-4518-92c9-84ea87a7e08a","name":"Teferi, Temporal Archmage","type_line":"Legendary Planeswalker — Teferi","oracle_text":"Teferi, Temporal Archmage can be your commander.","legalities":{"commander":"legal"}}
        {"oracle_id":"7f77a84e-5a4b-4834-aefa-3cecc175ae8e","name":"Jace, the Mind Sculptor","type_line":"Legendary Planeswalker — Jace","legalities":{"commander":"legal"}}
        {"oracle_id":"04eeb9ad-5c59-411b-8809-db8349838588","name":"Westvale Abbey // Ormendahl, Profane Prince","type_line":"Land // Legendary Creature — Demon","card_faces":[{"oracle_text":"{T}: Add {C}.\n{5}, {T}, Pay 1 life: Create a 1/1 white and black Human Cleric creature token.\n{5}, {T}, Sacrifice five creatures: Transform this land, then untap it."},{"oracle_text":"Flying, lifelink, indestructible, haste"}],"legalities":{"commander":"legal"}}
        {"oracle_id":"48e9147e-59f7-4693-83d7-7f514be871bc","name":"Marit Lage","type_line":"Token Legendary Creature — Avatar","power":"20","toughness":"20","legalities":{"commander":"legal"}}
        {"oracle_id":"3d867016-2601-4a37-a73d-308898d3bd37","name":"Thrasios, Triton Hero","type_line":"Legendary Creature — Merfolk Wizard","power":"1","toughness":"3","oracle_text":"Partner (You can have two commanders if both have partner.)","legalities":{"commander":"legal"}}
        {"oracle_id":"d15642e4-e61c-4d29-af48-de837991245e","name":"Tymna the Weaver","type_line":"Legendary Creature — Human Cleric","power":"2","toughness":"2","oracle_text":"Partner (You can have two commanders if both have partner.)","legalities":{"commander":"legal"}}
        {"oracle_id":"d2766fd7-5cf9-4037-9f34-9ae3982c613a","name":"Wilson, Refined Grizzly","type_line":"Legendary Creature — Bear Warrior","power":"2","toughness":"2","oracle_text":"Choose a Background (You can have a Background as a second commander.)","legalities":{"commander":"legal"}}
        {"oracle_id":"2e342aa3-2590-4b59-852a-9adb31bafe5c","name":"Noble Heritage","type_line":"Legendary Enchantment — Background","legalities":{"commander":"legal"}}
        {"oracle_id":"542eae01-058d-4959-92a8-49d6b1e33ecd","name":"Clara Oswald","type_line":"Legendary Creature — Human Advisor","power":"2","toughness":"6","oracle_text":"Doctor's companion (You can have two commanders if the other is the Doctor.)","legalities":{"commander":"legal"}}
        {"oracle_id":"23af0a0a-1d12-47c7-b191-2bd3f84eea93","name":"The Tenth Doctor","type_line":"Legendary Creature — Time Lord Doctor","power":"3","toughness":"5","legalities":{"commander":"legal"}}
        {"oracle_id":"7683c2b2-a06f-4691-9cc5-1968dc032885","name":"Pir, Imaginative Rascal","type_line":"Legendary Creature — Human","power":"1","toughness":"1","oracle_text":"Partner with Toothy, Imaginary Friend (When this creature enters, target player may put Toothy into their hand from their library, then shuffle.)","legalities":{"commander":"legal"}}
        {"oracle_id":"41d6cce0-b852-4d0e-aee2-081df13dd9b8","name":"Toothy, Imaginary Friend","type_line":"Legendary Creature — Illusion","power":"1","toughness":"1","oracle_text":"Partner with Pir, Imaginative Rascal (When this creature enters, target player may put Pir into their hand from their library, then shuffle.)","legalities":{"commander":"legal"}}
        {"oracle_id":"ef220170-c01a-4ca5-b887-f248c50227ee","name":"Faceless One","type_line":"Legendary Enchantment Creature — Background","power":"3","toughness":"3","oracle_text":"Choose a Background (You can have a Background as a second commander.)","legalities":{"commander":"legal"}}
        {"oracle_id":"5f694f2d-9349-4988-b2b4-788136d4293e","name":"Kraum, Ludevic's Opus","type_line":"Legendary Creature — Zombie Horror","power":"4","toughness":"4","oracle_text":"Partner (You can have two commanders if both have partner.)","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000001","name":"Blank // Leader","type_line":"Artifact // Legendary Creature","card_faces":[{"oracle_text":""},{"oracle_text":"Leader can be your commander."}],"legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000002","name":"Front // Back","type_line":"Legendary Creature // Creature","card_faces":[{"oracle_text":"Flying"},{"oracle_text":"Partner"}],"legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000003","name":"Walker","type_line":"Legendary Planeswalker","oracle_text":"Partner","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000005","name":"Variable","type_line":"Legendary Artifact — Spacecraft","power":"*","toughness":"*","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000006","name":"Both","type_line":"Legendary Creature","oracle_text":"Partner—Survivors\nPartner with Zed","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000007","name":"Zed","type_line":"Legendary Creature","oracle_text":"Partner with Both","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000008","name":"Alpha","type_line":"Legendary Creature","oracle_text":"Partner—Survivors","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000009","name":"Pretender","type_line":"Legendary Creature","oracle_text":"Partner with Both","legalities":{"commander":"legal"}}
        {"oracle_id":"10000000-0000-0000-0000-000000000004","name":"Artifact","type_line":"Legendary Artifact","oracle_text":"Partner","legalities":{"commander":"legal"}}
        {"oracle_id":"0efb0d7e-dea0-4817-a243-15066e9ef333","name":"Grist, the Hunger Tide","type_line":"Legendary Planeswalker — Grist","oracle_text":"As long as Grist isn't on the battlefield, it's a 1/1 Insect creature in addition to its other types.","legalities":{"commander":"legal"}}
        """;

    // Every row joins Brawl's pool except Kraum, which stays a Commander-only card.
    private static readonly string Pooled = string.Join('\n', Leaders.Split('\n').Select(row =>
        row.Contains("Kraum", StringComparison.Ordinal)
            ? row
            : row.Replace("\"commander\":\"legal\"", "\"commander\":\"legal\",\"standardbrawl\":\"legal\"", StringComparison.Ordinal)));

    [Fact]
    public async Task Search_reports_the_front_faces_formats_and_only_commander_leaders_enter_the_list()
    {
        // Exercise the printing overlay too: neither the empty front nor a nonnumeric box can be lost.
        await File.WriteAllTextAsync(
            Path.Combine(_dir, "default_cards.json"),
            """
            {"id":"1","oracle_id":"10000000-0000-0000-0000-000000000001","set":"abc","image_uris":{"normal":"https://img.invalid/1"}}
            {"id":"2","oracle_id":"10000000-0000-0000-0000-000000000005","set":"abc","image_uris":{"normal":"https://img.invalid/2"}}
            """);
        await LoadSearchCardsAsync(Pooled);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        using var response = await client.SendAsync(ApiFactory.Get("/api/cards/search?q=cmc%3E%3D0", token));
        response.EnsureSuccessStatusCode();
        var cards = await response.Content.ReadFromJsonAsync<JsonElement>();
        var formats = cards.EnumerateArray().ToDictionary(
            row => row.GetProperty("name").GetString()!,
            row => row.GetProperty("commanderFormats").EnumerateArray().Select(f => f.GetString()!).ToArray());
        Assert.Equal(["commander", "brawl"], formats["Skysovereign, Consul Flagship"]);
        Assert.Equal(["commander", "brawl"], formats["Hearthhull, the Worldseed"]);
        Assert.Empty(formats["The Eternity Elevator"]);
        Assert.Equal(["commander", "brawl"], formats["Variable"]);
        Assert.Equal(["commander", "brawl"], formats["Teferi, Temporal Archmage"]);
        Assert.Equal(["brawl"], formats["Jace, the Mind Sculptor"]);
        Assert.Empty(formats["Westvale Abbey // Ormendahl, Profane Prince"]);
        Assert.Empty(formats["Blank // Leader"]);
        var blank = cards.EnumerateArray().Single(row => row.GetProperty("name").GetString() == "Blank // Leader");
        Assert.Equal("Leader can be your commander.", blank.GetProperty("oracleText").GetString());
        Assert.Equal("https://img.invalid/1", blank.GetProperty("imageUriNormal").GetString());
        Assert.DoesNotContain("Marit Lage", formats.Keys); // a token is no card at all (#1123)
        Assert.Empty(formats["Noble Heritage"]);
        Assert.Equal(["commander", "brawl"], formats["Faceless One"]); // a legendary creature too
        Assert.Equal(["commander", "brawl"], formats["Grist, the Hunger Tide"]);
        Assert.Equal(["commander"], formats["Kraum, Ludevic's Opus"]); // outside Brawl's pool
        Assert.Equal(["commander", "brawl"], formats["Thrasios, Triton Hero"]);
        var list = await _catalog.SearchCommandersAsync(null);
        Assert.Equal(
            formats.Where(pair => pair.Value.Contains("commander")).Select(pair => pair.Key).Order(),
            list.Select(c => c.Name).Order());
        using var single = await client.SendAsync(ApiFactory.Get("/api/cards/50b14338-9318-4327-a1dd-c0ef38903cc4", token));
        single.EnsureSuccessStatusCode();
        Assert.False((await single.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("commanderFormats", out _));
    }

    [Fact] // CR 712.4b, 903.3: a meld result is no card of a deck, so it cannot be a commander.
    public async Task A_meld_result_is_no_commander_and_its_part_still_is()
    {
        // all_parts may carry another printing's id, so only the name says which part this card is.
        const string parts = """
            "layout":"meld","all_parts":[{"id":"90000000-0000-0000-0000-000000000001","component":"meld_part","name":"Gisela, the Broken Blade"},{"id":"90000000-0000-0000-0000-000000000002","component":"meld_result","name":"Brisela, Voice of Nightmares"}],"legalities":{"commander":"legal","standardbrawl":"legal"}
            """;
        await File.WriteAllTextAsync(
            Path.Combine(_dir, "default_cards.json"),
            """
            {"id":"1","oracle_id":"20000000-0000-0000-0000-000000000001","set":"abc","image_uris":{"normal":"https://img.invalid/brisela"}}
            """);
        await LoadSearchCardsAsync(
            $$"""
            {"oracle_id":"20000000-0000-0000-0000-000000000001","name":"Brisela, Voice of Nightmares","type_line":"Legendary Creature — Eldrazi Angel","power":"9","toughness":"10",{{parts}}}
            {"oracle_id":"20000000-0000-0000-0000-000000000002","name":"Gisela, the Broken Blade","type_line":"Legendary Creature — Angel Horror","power":"4","toughness":"3",{{parts}}}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        using var response = await client.SendAsync(ApiFactory.Get("/api/cards/search?q=cmc%3E%3D0", token));
        response.EnsureSuccessStatusCode();
        var cards = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .ToDictionary(row => row.GetProperty("name").GetString()!);
        var result = cards["Brisela, Voice of Nightmares"];
        Assert.Equal("https://img.invalid/brisela", result.GetProperty("imageUriNormal").GetString());
        Assert.Empty(result.GetProperty("commanderFormats").EnumerateArray());
        Assert.Equal(2, cards["Gisela, the Broken Blade"].GetProperty("commanderFormats").GetArrayLength());
        Assert.Equal("Gisela, the Broken Blade", Assert.Single(await _catalog.SearchCommandersAsync(null)).Name);
    }

    [Fact]
    public async Task Partner_search_matches_a_name_without_its_accents()
    {
        await LoadSearchCardsAsync(
            """
            {"oracle_id":"30000000-0000-0000-0000-000000000001","name":"Leader","type_line":"Legendary Creature","oracle_text":"Partner","legalities":{"commander":"legal"}}
            {"oracle_id":"30000000-0000-0000-0000-000000000002","name":"Séance Keeper","type_line":"Legendary Creature","oracle_text":"Partner","legalities":{"commander":"legal"}}
            """);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        using var response = await client.SendAsync(ApiFactory.Get(
            "/api/commanders/30000000-0000-0000-0000-000000000001/partners?format=commander&q=seance", token));
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Séance Keeper", Assert.Single(page.GetProperty("cards").EnumerateArray()).GetProperty("name").GetString());
    }

    private const string Thrasios = "3d867016-2601-4a37-a73d-308898d3bd37";

    [Theory]
    [InlineData("commander")]
    [InlineData("brawl")]
    public async Task Partner_search_uses_the_same_pairs_as_designation_and_flags_no_matches_separately(string format)
    {
        await LoadSearchCardsAsync(Pooled);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        var catalog = api.Services.GetRequiredService<BulkDataService>();
        await catalog.RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        async Task Check(string id, string query, bool canPair, int total, params string[] names)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"/api/commanders/{id}/partners?format={format}{query}", token));
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(canPair, page.GetProperty("canPair").GetBoolean());
            Assert.Equal(total, page.GetProperty("total").GetInt32());
            Assert.Equal(names, page.GetProperty("cards").EnumerateArray().Select(c => c.GetProperty("name").GetString()!));
        }

        await Check("d2766fd7-5cf9-4037-9f34-9ae3982c613a", "", true, 2, "Faceless One", "Noble Heritage");
        await Check("2e342aa3-2590-4b59-852a-9adb31bafe5c", "", true, 2, "Faceless One", "Wilson, Refined Grizzly");
        // Faceless One chooses a Background and is one.
        await Check("ef220170-c01a-4ca5-b887-f248c50227ee", "", true, 2, "Wilson, Refined Grizzly", "Noble Heritage");
        await Check("7683c2b2-a06f-4691-9cc5-1968dc032885", "", true, 1, "Toothy, Imaginary Friend");
        await Check("10000000-0000-0000-0000-000000000006", "", true, 2, "Zed", "Alpha");
        await Check("23af0a0a-1d12-47c7-b191-2bd3f84eea93", "", true, 1, "Clara Oswald");
        await Check("542eae01-058d-4959-92a8-49d6b1e33ecd", "", true, 1, "The Tenth Doctor");
        await Check("50b14338-9318-4327-a1dd-c0ef38903cc4", "", false, 0);
        // Kraum is outside Brawl's pool, so it gets no partner there.
        string[] withKraum = format == "brawl" ? [] : ["Thrasios, Triton Hero", "Tymna the Weaver"];
        await Check("5f694f2d-9349-4988-b2b4-788136d4293e", "", withKraum.Length > 0, withKraum.Length, withKraum);
        await Check(Thrasios, "&q=nobody", true, 0);
        await Check(Thrasios, "&q=TYM", true, 1, "Tymna the Weaver");
        // Kraum is outside Brawl's pool; a planeswalker with Partner leads only in Brawl.
        string[] partners = format == "brawl"
            ? ["Tymna the Weaver", "Walker"]
            : ["Kraum, Ludevic's Opus", "Tymna the Weaver"];
        await Check(Thrasios, "&limit=1&offset=1", true, 2, partners[1]);
        await Check(Thrasios.ToUpperInvariant(), "", true, partners.Length, partners);

        // Change the candidate, leaving the leader alone: an index left behind would still offer Tymna.
        const string tymna = "d15642e4-e61c-4d29-af48-de837991245e";
        Assert.Contains(await catalog.SearchCommandersAsync(null), c => c.OracleId == tymna);
        await LoadSearchCardsAsync(Pooled.Replace("Legendary Creature — Human Cleric", "Artifact", StringComparison.Ordinal));
        await catalog.RebuildIndexesAsync();
        await Check(Thrasios, "&q=tym", true, 0);
        Assert.DoesNotContain(await catalog.SearchCommandersAsync(null), c => c.OracleId == tymna);
    }

    [Fact]
    public async Task Partner_search_rejects_bad_filters_and_a_local_miss_never_reaches_Scryfall()
    {
        await LoadSearchCardsAsync(Pooled);
        using var api = new ApiFactory(("BulkData:Directory", _dir));
        using var client = api.Client();
        await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
        var token = await SignInAsync(api, client);
        var path = $"/api/commanders/{Thrasios}/partners";
        using var anonymous = await client.GetAsync($"{path}?format=commander");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        string[] invalid =
        [
            "",
            "format=modern",
            "format=brawl&limit=61",
            "format=brawl&limit=0",
            "format=brawl&offset=-1",
            "format=brawl&offset=10001",
            "format=brawl&q=" + new string('a', 201),
        ];
        foreach (var query in invalid)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"{path}?{query}", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        (string Field, string Reason)[] malformed =
        [
            ("offset", "Choose an offset from 0 to 10000."),
            ("limit", "Choose a limit from 1 to 60."),
        ];
        foreach (var (field, reason) in malformed)
        {
            using var response = await client.SendAsync(ApiFactory.Get($"{path}?format=brawl&{field}=xx", token));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(reason, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        }
        // Too long to reach the parser: still the fixed text, never the framework's.
        using var overlong = await client.SendAsync(ApiFactory.Get($"{path}?format=brawl&limit=100", token));
        Assert.Contains("Choose a limit from 1 to 60.", await overlong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var max = await client.SendAsync(ApiFactory.Get($"{path}?format=brawl&limit=60&offset=10000&q={new string('a', 200)}", token));
        max.EnsureSuccessStatusCode();
        using var missing = await client.SendAsync(ApiFactory.Get($"/api/commanders/{Guid.Empty}/partners?format=brawl", token));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var problem = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Card not found.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task OpenApi_describes_the_partner_page_and_search_mark()
    {
        using var api = new ApiFactory();
        using var host = api.WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var spec = await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
        var action = spec.GetProperty("paths").GetProperty("/api/commanders/{oracleId}/partners").GetProperty("get");
        var parameters = action.GetProperty("parameters").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        Assert.Equal(200, parameters["q"].GetProperty("schema").GetProperty("maxLength").GetInt32());
        var choices = parameters["format"].GetProperty("schema").GetProperty("enum");
        Assert.Equal(["commander", "brawl"], choices.EnumerateArray().Select(value => value.GetString()));
        var limit = parameters["limit"].GetProperty("schema");
        Assert.Equal(20, limit.GetProperty("default").GetInt32());
        Assert.Equal(60, limit.GetProperty("maximum").GetInt32());
        Assert.Equal(10000, parameters["offset"].GetProperty("schema").GetProperty("maximum").GetInt32());
        var schemas = spec.GetProperty("components").GetProperty("schemas");
        var page = schemas.GetProperty("CommanderPartnersDto").GetProperty("properties");
        Assert.Equal("boolean", page.GetProperty("canPair").GetProperty("type").GetString());
        Assert.Equal("#/components/schemas/CardDto", page.GetProperty("cards").GetProperty("items").GetProperty("$ref").GetString());
        var formats = schemas.GetProperty("CardDto").GetProperty("properties").GetProperty("commanderFormats");
        Assert.Equal("string", formats.GetProperty("items").GetProperty("type").GetString());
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
            Assert.Contains("Unsupported exclusions return 400", description);
            Assert.Contains("“ ” „ ‟ « »", description);
            Assert.Contains("t:(goblin)", description);
            Assert.Contains("A minus is not supported here.", description);
            if (path is "/api/cards/search" or "/api/cards/sets")
            {
                if (path == "/api/cards/sets")
                    Assert.Contains("Set names and codes always match literal text ignoring case.", description);
                Assert.Contains("This pattern is not valid. Check its brackets and symbols.", description);
                Assert.Contains("This pattern is too slow. Try a simpler one.", description);
                var responses = paths[path].GetProperty("get").GetProperty("responses");
                Assert.True(responses.TryGetProperty("200", out _));
                var content = responses.GetProperty("400").GetProperty("content");
                Assert.Contains(content.EnumerateObject(), media =>
                    media.Value.GetProperty("schema").GetProperty("$ref").GetString() == "#/components/schemas/ProblemDetails");
            }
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

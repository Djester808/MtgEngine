using System.Text.RegularExpressions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// ParseName decides whether a query is a plain name search or structured syntax.
/// Getting this wrong in the permissive direction once made "foo:bar" match the
/// entire corpus: any colon suppressed the name filter, but no structured filter
/// was produced either.
/// </summary>
public class CardQueryParseNameTests
{
    [Theory]
    [InlineData("goblin", "goblin")]
    [InlineData("  Sol Ring  ", "Sol Ring")]
    [InlineData("  Sol  Ring  ", "Sol  Ring")]
    [InlineData("( ) [ ]", "( ) [ ]")]
    [InlineData("(((", "(((")]
    [InlineData("x>y", "x>y")]
    [InlineData("a=b t:land", "a=b")]
    [InlineData("(goblin) t:creature", "goblin")]
    [InlineData("( goblin ) t:creature", "goblin")]
    [InlineData("(\"Sol Ring\") t:artifact", "Sol Ring")]
    [InlineData("t:artifact [Sol Ring]", "Sol Ring")]
    [InlineData("t:creature \"Brims\" Bar", "\"Brims\" Bar")]
    [InlineData("Henzie \"Toolbox\" T t:creature", "Henzie \"Toolbox\" T")]
    [InlineData("\"one\" \"two\" t:instant", "\"one\" \"two\"")]
    [InlineData("goblins t:creature", "goblins")]
    [InlineData("t:instant Fact or Fiction", "Fact or Fiction")]
    [InlineData("t:instant And They Shall Know No Fear", "They Shall Know No Fear")]
    [InlineData("t:creature and goblin", "goblin")]
    [InlineData("(t:creature or t:instant) and goblin", "goblin")]
    [InlineData("name:\"Miles \"Tai\"", "Miles \"Tai")]
    [InlineData("name:\"Sol Ring\" t:artifact", "Sol Ring")]
    [InlineData("c:r \"Lightning Bolt\" cmc<=3", "Lightning Bolt")]
    [InlineData("cmc>=2 foo:bar r:rare", "foo:bar")]
    [InlineData("Fact OR Fiction t:instant", "Fact OR Fiction")]
    [InlineData("t:sorcery Rise AND Shine", "Rise AND Shine")]
    [InlineData("Erase (Not the Urza's Legacy One) t:instant", "Erase (Not the Urza's Legacy One)")]
    [InlineData("(Erase (Not the Urza's Legacy One) t:instant)", "Erase (Not the Urza's Legacy One)")]
    [InlineData("(\"Goblin Scout\" t:creature)", "Goblin Scout")]
    [InlineData("(goblin t:creature)", "goblin")]
    [InlineData("[t:creature goblin]", "goblin")]
    [InlineData("goblin and ( t:creature OR t:instant )", "goblin")]
    [InlineData("goblin (t:creature or t:instant)", "goblin")]
    [InlineData("goblin cmc>3 mv<=3 -t:land", "goblin")]
    [InlineData("goblin MV<=3", "goblin")]
    [InlineData("\"cmc>3\" t:land", "cmc>3")]
    public void PlainText_IsANameFilter(string query, string expected) =>
        Assert.Equal(expected, CardQuery.ParseName(query));

    [Theory]
    [InlineData("t:creature")]
    [InlineData("o:draw")]
    [InlineData("o:\"draw a card\" t:creature")]
    [InlineData("cmc<=3")]
    [InlineData("r:mythic s:m21")]
    [InlineData("c:rg")]
    [InlineData("pow>1 tou<2 loy=3 usd<4 eur=5 year>2000")]
    [InlineData("t=land r>rare c=g o=draw s=abc f=modern")]
    [InlineData("name=bird format=modern")]
    [InlineData("( t:creature or t:instant )")]
    [InlineData("t:creature AND c:g")]
    [InlineData("goblin or t:creature")]
    [InlineData("t:creature OR goblin")]
    [InlineData("cmc>3")]
    [InlineData("mv<=3")]
    [InlineData("-t:land")]
    public void FiltersAlone_HaveNoNameFilter(string query) =>
        Assert.Null(CardQuery.ParseName(query));

    [Theory]
    [InlineData("foo:bar")]       // unknown token — but "foo:" contains "o:"
    [InlineData("burrito:x")]     // ditto, mid-word "o:"
    [InlineData("act:something")] // mid-word "t:"
    [InlineData("cmcguffin")]     // "cmc" with no operator is just a word
    public void UnrecognisedColonToken_IsStillANameFilter(string query) =>
        Assert.Equal(query, CardQuery.ParseName(query));

    [Fact]
    public void MidWordToken_ProducesNoStructuredFilters()
    {
        // SearchAsync ORs the name and oracle filters, so a phantom oracle filter
        // from mid-word "o:" would quietly widen an unrecognised query's results.
        Assert.Null(CardQuery.ParseOracleText("foo:bar"));
        Assert.Equal(Domain.Enums.CardType.None, CardQuery.ParseTypes("act:creature").Flags);
        Assert.Null(CardQuery.ParseSet("les:m21"));
        Assert.Empty(CardQuery.ParseRarities("centaur:mythic"));
        Assert.False(CardQuery.ParseColors("epic:rg").HasFilter);
        Assert.Null(CardQuery.ParseCmc("acmc<=3").Op);
    }

    [Fact]
    public void BoundaryToken_StillParses()
    {
        Assert.Equal("draw", CardQuery.ParseOracleText("goblin o:draw"));
        Assert.Equal(Domain.Enums.CardType.Creature, CardQuery.ParseTypes("t:creature").Flags);
        Assert.Equal("<=", CardQuery.ParseCmc("cmc<=3").Op);
    }

    [Fact]
    public void QuotedFilterValuesKeepTheirOwnMeaning()
    {
        Assert.Equal(Domain.Enums.CardType.Creature, CardQuery.ParseTypes("t:\"creature\"").Flags);
        Assert.Equal("legendary", Assert.Single(CardQuery.ParseTypes("t:\"legendary\"").Supertypes));
        Assert.Equal("m21", CardQuery.ParseSet("s:\"m21\""));
        Assert.Equal("rare", Assert.Single(CardQuery.ParseRarities("r:\"rare\"")));
        Assert.Equal(Domain.Enums.ManaColor.Green, Assert.Single(CardQuery.ParseColors("c:\"g\"").Colors));
        Assert.Equal(("<=", 3), CardQuery.ParseCmc("cmc<=\"3\""));
        Assert.Equal("draw", CardQuery.ParseOracleText("(o:draw)"));
    }

    [Theory]
    [InlineData("t:\"land")]
    [InlineData("t:\"land card\"")]
    [InlineData("o:\"find a t:land card\"")]
    [InlineData("\"Note t:land\"")]
    public void PartialValuesAndWordsInsidePhrasesDoNotAddTypes(string query) =>
        Assert.Equal(Domain.Enums.CardType.None, CardQuery.ParseTypes(query).Flags);

    [Theory]
    [InlineData("(a=b)", "(a=b)")]
    [InlineData("(gob.* t:creature)", "gob.*")]
    [InlineData("(gob|elf) t:creature", "(gob|elf)")]
    [InlineData("t:creature [a-z]+", "[a-z]+")]
    [InlineData("cmc>3", "cmc>3")]
    public void RawRegexKeepsComparisonCharactersAndGrouping(string query, string expected) =>
        Assert.Equal(expected, CardQuery.ParseName(query, useRegex: true));

    [Theory]
    [InlineData("goblin\"")]
    [InlineData("Dr. Leonard \"Bo")]
    [InlineData("Kongming, \"Sleeping Dr")]
    [InlineData("\"Brims")]
    [InlineData("Miles \"Tai")]
    public void UnclosedQuoteStaysInTheNameWithoutHidingTheType(string text)
    {
        Assert.Equal(text, CardQuery.ParseName(text));
        Assert.Equal(text, CardQuery.ParseName($"t:creature {text}"));
        Assert.Equal(text, CardQuery.ParseName($"{text} t:creature"));
        Assert.Equal(Domain.Enums.CardType.Creature, CardQuery.ParseTypes($"{text} t:creature").Flags);
        Assert.Equal(Domain.Enums.CardType.Creature, CardQuery.ParseTypes($"{text} t:\"creature\"").Flags);
    }

    [Theory]
    [InlineData("(name:\"unfinished or o:\"draw\")", "", "draw")]
    [InlineData("(name:\"Goblin\" or o:\"unfinished)", "Goblin", "")]
    [InlineData("name:word o:draw", "", "draw")]
    [InlineData("(name:\"\" or o:\"\")", "", "")]
    public void UnreadableTextFailsOnlyItsOwnHalf(string query, string name, string rules)
    {
        Assert.Equal(name, CardQuery.ParseName(query));
        Assert.Equal(rules, CardQuery.ParseOracleText(query));
    }

    [Fact]
    public void EmptyNameCannotPromoteARulesOnlyHit() =>
        Assert.Equal(CardQuery.NameMatch.Other, CardQuery.RankName("Scribe", ""));

    [Fact]
    public void ClientQuotesDoNotExposeFilterWordsInEitherCopyOfTheText()
    {
        const string query = "(name:\"\"Bo t:land f:modern\" or o:\"\"Bo t:land f:modern\") t:creature";
        Assert.Equal("\"Bo t:land f:modern", CardQuery.ParseName(query));
        Assert.Equal("\"Bo t:land f:modern", CardQuery.ParseOracleText(query));
        Assert.Equal(Domain.Enums.CardType.Creature, CardQuery.ParseTypes(query).Flags);
        Assert.Empty(CardQuery.ParseFormats(query));
    }

    [Fact]
    public void AWordLaterInTheNameDoesNotDemoteAPrefix() =>
        Assert.Equal(CardQuery.NameMatch.Prefix, CardQuery.RankName("Forestwalk in the Forest", "Forest"));

    [Fact]
    public void QuotedNameToken_ExtractsTheQuotedText() =>
        Assert.Equal("Krenko, Mob Boss", CardQuery.ParseName("name:\"Krenko, Mob Boss\" t:creature"));

    /// <summary>
    /// The shape the client actually sends for every text search. A token right after an
    /// opening bracket is at a word boundary; treating only whitespace as one dropped the
    /// name filter here and silently degraded the search to oracle text alone — so a card
    /// whose rules text does not repeat its own name (Llanowar Elves: "{T}: Add {G}")
    /// could not be found by name at all.
    /// </summary>
    [Fact]
    public void BracketedClause_KeepsBothTheNameAndOracleFilters()
    {
        const string q = "(name:\"llanowar elves\" or o:\"llanowar elves\")";
        Assert.Equal("llanowar elves", CardQuery.ParseName(q));
        Assert.Equal("llanowar elves", CardQuery.ParseOracleText(q));
        Assert.Equal("draw", CardQuery.ParseOracleText("(name:\"bird\" or o:\"draw\" ) t:creature"));
    }

    [Fact]
    public void BracketedClause_WithTrailingFilters_StillParsesTheName()
    {
        const string q = "(name:\"sol ring\" or o:\"sol ring\") t:artifact";
        Assert.Equal("sol ring", CardQuery.ParseName(q));
        Assert.Equal(Domain.Enums.CardType.Artifact, CardQuery.ParseTypes(q).Flags);
    }

    [Fact]
    public void BracketIsNotAnExcuseForMidWordTokens() =>
        // The boundary widened to brackets, not to everything: "(foo:bar" still has its
        // "o:" mid-word and must not become an oracle filter.
        Assert.Null(CardQuery.ParseOracleText("(foo:bar)"));

    // ---- regex name matching (ReDoS-guarded) ----

    private readonly RegexSearch _search = new(TimeProvider.System, default);

    [Fact]
    public void CompileNameRegex_ReturnsNullForInvalidPattern() =>
        Assert.Null(_search.Compile("(unclosed", matchCase: false));

    [Fact]
    public void MatchesName_InvalidRegex_IsNoMatch() =>
        // useRegex with a pattern that failed to compile (null) must match nothing, not
        // fall through to a substring match.
        Assert.False(CardQuery.MatchesName("Anything", "(unclosed", false, false, true, null));

    [Fact]
    public void MatchesName_CompiledRegex_MatchesAndRespectsCase()
    {
        var ci = _search.Compile("go+blin", matchCase: false);
        Assert.True(CardQuery.MatchesName("GOOBLIN", "go+blin", false, false, true, ci));

        var cs = _search.Compile("go+blin", matchCase: true);
        Assert.False(CardQuery.MatchesName("GOOBLIN", "go+blin", true, false, true, cs));
    }

    [Fact]
    public void MatchesName_CatastrophicPattern_IsRefused()
    {
        // (a+)+$ against a long non-matching run backtracks catastrophically, on both tries.
        var rx = _search.Compile("(a+)+$", matchCase: false);
        var evil = new string('a', 40) + "!";
        var error = Assert.Throws<InvalidRequestException>(
            () => CardQuery.MatchesName(evil, "(a+)+$", false, false, true, rx));
        Assert.Equal("This pattern is too slow. Try a simpler one.", error.Message);
    }

    // ---- a name that reaches the engine's limit is tried once more ----

    /// <summary>An engine whose first try of every name is interrupted, as by a pause of the computer.</summary>
    private static Func<Regex, string, bool> PausedOnce(List<string> tries) => (regex, name) =>
    {
        tries.Add(name);
        if (tries.Count(t => t == name) == 1)
            throw new RegexMatchTimeoutException();
        return regex.IsMatch(name);
    };

    [Fact]
    public void APauseIsNotASlowPattern_TheSecondTryAnswers()
    {
        List<string> tries = [];
        var rx = new RegexSearch(TimeProvider.System, default, PausedOnce(tries)).Compile("^a", matchCase: false)!;
        string[] names = ["ab", "cd", "ae", "af"];
        Assert.Equal(["ab", "ae", "af"], names.Where(rx));
        Assert.Equal(["ab", "ab", "cd", "cd", "ae", "ae", "af", "af"], tries);
    }

    private sealed class SteppingClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now += 50;
    }

    [Fact]
    public void BothTriesOfANameCountAgainstTheBudget()
    {
        List<string> tries = [];
        var rx = new RegexSearch(new SteppingClock(), default, PausedOnce(tries)).Compile("x", matchCase: false)!;
        var answered = 0;
        Assert.Throws<InvalidRequestException>(() =>
        {
            for (var i = 0; i < 100; i++, answered++)
                rx($"name {i}");
        });
        // 2 s is 40 tries of 50 ms: the 20th name spends the last of it.
        Assert.Equal(19, answered);
        Assert.Equal(40, tries.Count);
    }

    [Fact]
    public void ACancelledSearchIsNotTriedAgain()
    {
        using var leave = new CancellationTokenSource();
        var tries = 0;
        var rx = new RegexSearch(TimeProvider.System, leave.Token, (_, _) =>
        {
            tries++;
            leave.Cancel();
            throw new RegexMatchTimeoutException();
        }).Compile("a", matchCase: false)!;
        Assert.Throws<OperationCanceledException>(() => rx("aa"));
        Assert.Equal(1, tries);
    }
}

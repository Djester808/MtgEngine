using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Every AI role runs on the model configured for it, at the effort chosen for it, with
/// no <c>temperature</c> — and every cache turns over when a model behind it changes.
/// </summary>
/// <remarks>
/// The ids used to be literals in seven files, with the cache versions repeating them by
/// hand. These tests drive each service through its public surface with fake ids, faking
/// only the Anthropic client and the card data, so a literal left behind, or two roles
/// crossed, shows up as the wrong id on the wire.
/// <para>
/// The small routes that moved off non-thinking models are held to a ceiling with room for
/// thinking: the 5.5 models think by default and bill it out of <c>max_tokens</c>, so the
/// old 128- and 256-token caps would be spent before the first character of the answer.
/// </para>
/// </remarks>
public sealed class AnthropicModelRoutingTests : IDisposable
{
    /// <summary>Smallest ceiling any route may have now that every model thinks.</summary>
    private const int ThinkingFloor = 2048;

    /// <summary>The <c>ModelVersion</c> column is <c>HasMaxLength(64)</c>.</summary>
    private const int VersionColumnLength = 64;

    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public AnthropicModelRoutingTests() => _conn.Open();

    public void Dispose() => _conn.Dispose();

    private MtgEngineDbContext Db()
    {
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static void AssertRoute(AnthropicRequest? request, string model, string effort)
    {
        TestModels.AssertShape(request, model, effort);
        Assert.True(request!.MaxTokens >= ThinkingFloor,
            $"{request.Operation}: max_tokens {request.MaxTokens} leaves no room for thinking");
    }

    // ---- Request shape, per role ---------------------------------------------

    [Fact]
    public async Task Commander_analysis_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        var sut = new CommanderAnalysis(new PassThroughCache(), model, TestModels.Options,
            NullLogger<CommanderAnalysis>.Instance);

        await sut.AnalyseAsync(Card("cmd", "Whenever you attack with a creature with power 4 or greater, draw a card."), CancellationToken.None);

        AssertRoute(model.Last, "fake-cmdr-analysis", "low");
    }

    [Fact]
    public async Task Commander_analysis_stores_requirements_under_the_commander_reqs_cache_kind()
    {
        using var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        var sut = new CommanderAnalysis(cache, new Recorder(), TestModels.Options, NullLogger<CommanderAnalysis>.Instance);

        await sut.AnalyseAsync(Card("cmd", "Flying."), CancellationToken.None);

        Assert.Equal("commander-reqs", await db.AiResponseCache.Select(row => row.Kind).SingleAsync());
    }

    [Fact]
    public async Task Card_vision_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        var sut = new CardVisionService(model, TestModels.Options, new Cards(),
            NullLogger<CardVisionService>.Instance);

        await sut.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);

        AssertRoute(model.Last, "fake-vision", "low");
    }

    [Fact]
    public async Task Mana_tune_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        var sut = new ManaFineTuneService(model, TestModels.Options, new Doctrine(), new PassThroughCache(),
            new Cards(), NullLogger<ManaFineTuneService>.Instance);

        await sut.GetFineTuneAsync(new ManaFineTuneRequest());

        AssertRoute(model.Last, "fake-mana-tune", "low");
    }

    [Fact]
    public async Task Single_card_synergy_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        using var db = Db();

        await Synergy(model, TestModels.Options, db)
            .GetSynergyAsync(new SynergyRequest { CommanderOracleId = "cmd", CardOracleId = "card" });

        AssertRoute(model.Last, "fake-synergy", "low");
    }

    [Fact]
    public async Task Batched_synergy_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        using var db = Db();

        await Synergy(model, TestModels.Options, db).ScoreCardsAsync("cmd", ["card"]);

        AssertRoute(Assert.Single(model.Requests), "fake-synergy", "low");
    }

    [Fact]
    public async Task Suggestion_reasons_run_on_their_role_at_low_effort_and_the_judge_on_its_own_at_medium()
    {
        // The judge is the correctness gate: it must catch a restricted ability credited to a
        // card that lacks the restriction, so it does not get the reason writer's model.
        var model = new Recorder();

        await Suggestions(model, new PassThroughCache(), TestModels.Options)
            .GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });

        Assert.Equal(2, model.Requests.Count);
        AssertRoute(model.Requests[0], "fake-deck-reasons", "low");
        AssertRoute(model.Requests[1], "fake-judge", "medium");
        Assert.Null(model.Requests[0].System);
        Assert.Contains("DOCTRINE", JsonSerializer.Serialize(model.Requests[1].System), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("analysis", "end_turn", "{broken")]
    [InlineData("mana", "end_turn", "{broken")]
    [InlineData("single", "end_turn", "{broken")]
    [InlineData("single", "end_turn", "{}")]
    [InlineData("batch", "end_turn", "{broken")]
    // These bodies would be stored if the client ignored the stop reason.
    [InlineData("analysis", "refusal", "{}")]
    [InlineData("analysis", "max_tokens", "{}")]
    [InlineData("mana", "refusal", "{}")]
    [InlineData("mana", "max_tokens", "{}")]
    [InlineData("single", "refusal", """{"score":70,"reason":"Draws."}""")]
    [InlineData("single", "max_tokens", """{"score":70,"reason":"Draws."}""")]
    [InlineData("batch", "refusal", """{"scores":[{"name":"card","score":70,"reason":"Draws."}]}""")]
    [InlineData("batch", "max_tokens", """{"scores":[{"name":"card","score":70,"reason":"Draws."}]}""")]
    public async Task An_unusable_required_answer_fails_before_any_cache_write(string pass, string stop, string text)
    {
        var client = AnthropicStopReasonTests.Answer(Reply(text, stop));
        using var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        var options = TestModels.Options;
        Task Call() => pass switch
        {
            "analysis" => new CommanderAnalysis(cache, client, options, NullLogger<CommanderAnalysis>.Instance)
                .AnalyseAsync(Card("cmd"), CancellationToken.None),
            "mana" => new ManaFineTuneService(
                client,
                options,
                new Doctrine(),
                cache,
                new Cards(),
                NullLogger<ManaFineTuneService>.Instance).GetFineTuneAsync(new ManaFineTuneRequest()),
            "single" => Synergy(client, options, db)
                .GetSynergyAsync(new SynergyRequest { CommanderOracleId = "cmd", CardOracleId = "card" }),
            _ => Synergy(client, options, db).ScoreCardsAsync("cmd", ["card"]),
        };

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(Call);
        if (stop != "end_turn")
            Assert.Equal(stop, failure.UpstreamBody);
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Empty(await db.AiResponseCache.ToListAsync());
        Assert.Empty(await db.CardSynergyScores.ToListAsync());
    }

    private static string Reply(string text, string stop = "end_turn") =>
        JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "text", text } },
            stop_reason = stop,
        });

    [Theory]
    [InlineData(false, "busy")]
    [InlineData(true, "busy")]
    [InlineData(false, "refusal")]
    [InlineData(false, "max_tokens")]
    [InlineData(false, "end_turn")]
    [InlineData(true, "refusal")]
    [InlineData(true, "max_tokens")]
    [InlineData(true, "end_turn")]
    public async Task Failed_optional_pass_preserves_ranked_cards_and_retries_until_cached(bool judge, string stop)
    {
        var grounded = Reply("""
            {"reasons":[{"name":"Pick","reason":"Draws.","cardQuote":"Draw a card for each creature"}]}
            """);
        var failure = Reply(stop == "end_turn" ? "{broken" : "{}", stop);
        var client = stop == "busy"
            ? AnthropicStopReasonTests.OverloadedAfter(judge ? grounded : null)
            : AnthropicStopReasonTests.Answer(judge ? grounded : failure, failure);
        using var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        var request = new DeckSuggestionsRequest { CommanderOracleId = "cmd" };
        // This action takes the suggestions service directly. It never edits a collection.
        var controller = new DecksController(new NoCollections(), changes: null!);
        var response = await controller.GetSuggestions(request, Suggestions(client, cache, TestModels.Options), CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        Assert.Equal(200, ok.StatusCode);
        var result = Assert.IsType<DeckSuggestionsDto>(ok.Value);

        var pick = Assert.Single(result.TopSynergy);
        Assert.Equal("Pick", pick.Name);
        Assert.Equal(80, pick.Score);
        Assert.Equal(judge ? "Draws." : "r", pick.Reason);
        Assert.Equal(1, result.Diagnostics.Accepted);
        Assert.Empty(result.Diagnostics.Rejected);
        Assert.Empty(await db.AiResponseCache.ToListAsync());

        var retry = new Recorder();
        var service = Suggestions(retry, cache, TestModels.Options);
        Assert.Equal("Draws.", Assert.Single((await service.GetSuggestionsAsync(request)).TopSynergy).Reason);
        Assert.Equal("suggestions", (await db.AiResponseCache.SingleAsync()).Kind);
        Assert.Equal("Draws.", Assert.Single((await service.GetSuggestionsAsync(request)).TopSynergy).Reason);
        Assert.Equal(2, retry.Requests.Count);
    }

    [Fact]
    public async Task Missing_analysis_still_scores_but_neither_scores_nor_suggestions_are_cached()
    {
        using var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        var options = TestModels.Options;
        var analysis = new CommanderAnalysis(
            cache,
            AnthropicStopReasonTests.Answer(Reply("{}", "refusal")),
            options,
            NullLogger<CommanderAnalysis>.Instance);
        var model = new Recorder();
        var cards = new SuggestionCards();
        var synergy = new SynergyService(
            db,
            new NoCollections(),
            CommanderAndCard(),
            model,
            options,
            new Doctrine(),
            analysis,
            new UnansweredCards(TimeProvider.System),
            NullLogger<SynergyService>.Instance);
        var service = new DeckSuggestionsService(
            cards,
            model,
            options,
            cache,
            synergy,
            new CandidateRanking(cards, synergy, NullLogger<CandidateRanking>.Instance),
            new Doctrine(),
            new NoEdhrec(),
            NullLogger<DeckSuggestionsService>.Instance);

        var result = await service.GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });

        var pick = Assert.Single(result.TopSynergy);
        Assert.Equal("card", pick.Name);
        Assert.Equal(70, pick.Score);
        Assert.Equal("r", pick.Reason);
        Assert.Empty(await db.CardSynergyScores.ToListAsync());
        Assert.Empty(await db.AiResponseCache.ToListAsync());
    }

    private sealed class DeckWithOneCard : StubCollectionService
    {
        public override Task<DeckDetailDto?> GetDeckAsync(Guid deckId, string userId, CancellationToken ct = default) =>
            Task.FromResult<DeckDetailDto?>(new DeckDetailDto
            {
                Id = deckId,
                CommanderOracleId = "cmd",
                Cards =
                [
                    new CollectionCardDto
                    {
                        OracleId = "card",
                        Quantity = 1,
                        CardDetails = new CardDto { OracleId = "card", Name = "card" },
                    },
                ],
            });
    }

    [Fact]
    public async Task Deck_score_without_analysis_is_visible_but_only_a_successful_retry_writes_scores()
    {
        using var db = Db();
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights());
        var options = TestModels.Options;
        var analysis = new CommanderAnalysis(
            cache,
            AnthropicStopReasonTests.Answer(Reply("{cut"), Reply("""{"keywords":["Flying"]}""")),
            options,
            NullLogger<CommanderAnalysis>.Instance);
        var service = new SynergyService(
            db,
            new DeckWithOneCard(),
            CommanderAndCard(),
            new Recorder(),
            options,
            new Doctrine(),
            analysis,
            new UnansweredCards(TimeProvider.System),
            NullLogger<SynergyService>.Instance);
        var deck = Guid.NewGuid();

        var result = await service.ScoreDeckAsync(deck, "user");
        Assert.Equal(70, result.AverageScore);
        Assert.Equal("card", Assert.Single(result.Cards).Name);
        Assert.Empty(await db.AiResponseCache.ToListAsync());
        Assert.Empty(await db.CardSynergyScores.ToListAsync());

        Assert.Equal(70, (await service.ScoreDeckAsync(deck, "user")).AverageScore);
        Assert.Equal("commander-reqs", (await db.AiResponseCache.SingleAsync()).Kind);
        Assert.Equal(70, (await db.CardSynergyScores.SingleAsync()).Score);
    }

    [Fact]
    public async Task Requirements_keep_only_usable_thresholds_tribes_and_keywords()
    {
        const string text = """
            {"thresholds":[null,{"attribute":"power","value":{}},{"attribute":"power","value":4,"orGreater":true}],
             "tribes":["Wolf",null,5],"keywords":[[],"Flying",null],"extra":true}
            """;
        var analysis = new CommanderAnalysis(
            new PassThroughCache(),
            AnthropicStopReasonTests.Answer(Reply(text)),
            TestModels.Options,
            NullLogger<CommanderAnalysis>.Instance);

        var result = await analysis.AnalyseAsync(Card("cmd", "Create a Wolf token."), CancellationToken.None);

        Assert.Equal(new Threshold("power", 4, true), Assert.Single(result.Thresholds));
        Assert.Equal(["Wolf"], result.Tribes);
        Assert.Equal(["Flying"], result.NamedKeywords);
    }

    [Theory]
    [InlineData("123", "null", "123")]
    [InlineData("\"00123a\"", "false", "00123")]
    [InlineData("{}", "null", null)]
    [InlineData("null", "[]", null)]
    public async Task Scan_keeps_a_verified_name_and_reads_numeric_or_printed_numbers(
        string number, string set, string? expected)
    {
        var text = $$"""{"cardName":" CARD ","collectorNumber":{{number}},"setName":{{set}},"extra":1}""";
        var scan = new CardVisionService(
            AnthropicStopReasonTests.Answer(Reply(text)),
            TestModels.Options,
            CommanderAndCard(),
            NullLogger<CardVisionService>.Instance);

        var result = await scan.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);

        Assert.True(result.Verified);
        Assert.Equal("card", result.CardName);
        Assert.Equal(expected, result.CollectorNumber);
        Assert.Null(result.SetName);
    }

    [Fact]
    public async Task Bad_land_entries_do_not_erase_usable_mana_advice()
    {
        const string text = """{"advice":[false,null,"Add a land."],"landSuggestions":[null,{"name":[]}]}""";
        var service = new ManaFineTuneService(
            AnthropicStopReasonTests.Answer(Reply(text)),
            TestModels.Options,
            new Doctrine(),
            new PassThroughCache(),
            new Cards(),
            NullLogger<ManaFineTuneService>.Instance);

        var result = await service.GetFineTuneAsync(new ManaFineTuneRequest());

        Assert.Equal(["Add a land."], result.Advice);
        Assert.Empty(result.LandSuggestions);
    }

    [Fact]
    public async Task A_bad_batch_entry_does_not_erase_a_valid_score_with_a_bad_reason()
    {
        const string text = """
            {"scores":[null,{"name":"other","score":true},{"name":"card","score":81,"reason":{},"extra":true}]}
            """;
        using var db = Db();
        var service = Synergy(AnthropicStopReasonTests.Answer(Reply(text)), TestModels.Options, db);

        var card = Assert.Single(await service.ScoreCardsAsync("cmd", ["card"]));

        Assert.Equal(81, card.Score);
        Assert.Empty(card.Reason);
        Assert.Equal(81, (await db.CardSynergyScores.SingleAsync()).Score);
    }

    [Theory]
    [InlineData("""{"content":[{"type":"text","text":"{\"cardName\":\"Partial\"}"}],"stop_reason":"max_tokens"}""")]
    [InlineData("""{"content":[{"type":"text","text":"{\"cardName\":"}],"stop_reason":"end_turn"}""")]
    [InlineData("<html>gateway failed</html>")]
    public async Task A_broken_scan_is_a_provider_failure(string body)
    {
        var scan = new CardVisionService(
            AnthropicStopReasonTests.Answer(body),
            TestModels.Options,
            new Cards(),
            NullLogger<CardVisionService>.Instance);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            scan.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
    }

    [Fact]
    public async Task A_completed_thinking_only_scan_returns_no_card()
    {
        const string body = """{"content":[{"type":"thinking","thinking":"private"}],"stop_reason":"end_turn"}""";
        var scan = new CardVisionService(
            AnthropicStopReasonTests.Answer(body),
            TestModels.Options,
            new Cards(),
            NullLogger<CardVisionService>.Instance);
        Assert.Equal(new CardVisionResult(), await scan.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None));
    }

    // ---- Cache versions follow every model behind the answer --------------------

    /// <summary>
    /// The cache version each cached service writes under, observed through its public
    /// surface, and every role whose model shapes the cached answer.
    /// </summary>
    /// <remarks>
    /// Suggestions carry synergy scores from the ranking, and synergy prompts carry the
    /// commander analysis, so those roles reach the suggestions cache too.
    /// </remarks>
    private static readonly Dictionary<string, (Func<AnthropicModels, Task<string>> Version, string[] Roles)> Caches = new()
    {
        ["CommanderAnalysis"] = (async models =>
        {
            var cache = new PassThroughCache();
            await new CommanderAnalysis(cache, new Recorder(), Options.Create(models),
                NullLogger<CommanderAnalysis>.Instance).AnalyseAsync(Card("cmd", "Flying."), CancellationToken.None);
            return Assert.Single(cache.Versions);
        }, [nameof(AnthropicModels.CommanderAnalysis)]),

        ["ManaTune"] = (async models =>
        {
            var cache = new PassThroughCache();
            await new ManaFineTuneService(new Recorder(), Options.Create(models), new Doctrine(), cache,
                new Cards(), NullLogger<ManaFineTuneService>.Instance).GetFineTuneAsync(new ManaFineTuneRequest());
            return Assert.Single(cache.Versions);
        }, [nameof(AnthropicModels.ManaTune)]),

        ["Synergy"] = (async models =>
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            using var db = new MtgEngineDbContext(
                new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
            db.Database.EnsureCreated();
            await new SynergyService(db, new NoCollections(), CommanderAndCard(), new Recorder(),
                    Options.Create(models), new Doctrine(), new NoAnalysis(), new UnansweredCards(TimeProvider.System), NullLogger<SynergyService>.Instance)
                .GetSynergyAsync(new SynergyRequest { CommanderOracleId = "cmd", CardOracleId = "card" });
            return (await db.CardSynergyScores.SingleAsync()).ModelVersion;
        }, [nameof(AnthropicModels.Synergy), nameof(AnthropicModels.CommanderAnalysis)]),

        ["DeckSuggestions"] = (async models =>
        {
            var cache = new PassThroughCache();
            await Suggestions(new Recorder(), cache, Options.Create(models))
                .GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });
            return Assert.Single(cache.Versions);
        },
        [
            nameof(AnthropicModels.DeckSuggestions), nameof(AnthropicModels.SuggestionsJudge),
            nameof(AnthropicModels.Synergy), nameof(AnthropicModels.CommanderAnalysis),
        ]),
    };

    public static TheoryData<string> CachedServices => [.. Caches.Keys];

    [Theory]
    [InlineData("DeckSuggestions", "-judge-suggestions-v28")]
    [InlineData("CommanderAnalysis", "-commander-reqs-v3")]
    [InlineData("ManaTune", "-manatune-v8")]
    [InlineData("Synergy", "-doctrine-v9-ideal")]
    public async Task A_cache_uses_the_version_of_its_last_answer_change(string service, string suffix)
    {
        Assert.EndsWith(suffix, await Caches[service].Version(TestModels.Ids()), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(CachedServices))]
    public async Task A_cache_turns_over_exactly_when_a_model_behind_it_changes(string service)
    {
        var (version, roles) = Caches[service];
        var baseline = await version(TestModels.Ids());

        foreach (var role in typeof(AnthropicModels).GetProperties())
        {
            var changed = TestModels.Ids();
            role.SetValue(changed, "fake-other");

            bool turnedOver = await version(changed) != baseline;
            Assert.True(
                turnedOver == roles.Contains(role.Name),
                $"{service}: changing {role.Name} {(turnedOver ? "turned the cache over" : "left the cache in place")}");
        }
    }

    [Fact]
    public async Task Every_cache_version_fits_its_column_however_long_the_model_ids()
    {
        // A dated id is 25+ characters, and suggestions depend on four of them. The longest
        // form is a deck-aware synergy score with a focus, persisted by the batched path.
        var models = TestModels.Ids();
        foreach (var role in typeof(AnthropicModels).GetProperties())
            role.SetValue(models, new string('x', 60));

        var versions = new List<string>();
        foreach (var (version, _) in Caches.Values)
            versions.Add(await version(models));

        using var db = Db();
        var bigDeck = DeckProfile.Build(Enumerable.Range(0, DeckProfile.MinCardsForGapAnalysis).Select(i =>
            new DeckProfile.ProfileCard($"c{i}", 2, "{1}{G}", "Draw a card.", Domain.Enums.CardType.Creature, [], [])));
        await Synergy(new Recorder(), Options.Create(models), db)
            .ScoreCardsAsync("cmd", ["card"], ScoringMode.DeckAware, bigDeck, ["wolves"]);
        var deckAware = (await db.CardSynergyScores.SingleAsync()).ModelVersion;

        Assert.Contains("-deckaware-", deckAware, StringComparison.Ordinal);
        Assert.Contains("-focus-", deckAware, StringComparison.Ordinal);
        Assert.All(versions.Append(deckAware), v => Assert.InRange(v.Length, 1, VersionColumnLength));
    }

    // ---- Configuration -----------------------------------------------------

    /// <summary>What the host runs on start: every options validator registered with ValidateOnStart.</summary>
    private static void ValidateAtStartup(IConfiguration config) =>
        new ServiceCollection()
            .AddSingleton(config)
            .AddAnthropicModels()
            .BuildServiceProvider()
            .GetRequiredService<IStartupValidator>()
            .Validate();

    [Fact]
    public void Startup_refuses_a_missing_role_and_names_it()
    {
        var values = typeof(AnthropicModels).GetProperties()
            .Where(p => p.Name != nameof(AnthropicModels.CardVision))
            .ToDictionary(
                p => $"{AnthropicModels.SectionName}:{p.Name}",
                p => (string?)p.GetValue(TestModels.Ids()));

        var ex = Assert.Throws<OptionsValidationException>(
            () => ValidateAtStartup(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

        Assert.Contains(nameof(AnthropicModels.CardVision), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_appsettings_pass_startup_validation()
    {
        // appsettings.json is the single source of the real ids; a default the app would
        // refuse at boot should fail here first.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MtgEngine.Api", "appsettings.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        ValidateAtStartup(new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(dir!.FullName, "MtgEngine.Api", "appsettings.json"))
            .Build());
    }
}

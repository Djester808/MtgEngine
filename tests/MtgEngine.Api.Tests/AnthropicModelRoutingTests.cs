using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
        var cache = new AiCacheService(db, NullLogger<AiCacheService>.Instance);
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
                    Options.Create(models), new Doctrine(), new NoAnalysis(), NullLogger<SynergyService>.Instance)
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

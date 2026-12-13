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
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Every AI role runs on the model configured for it, at the effort chosen for it, with
/// no <c>temperature</c> — and every cache built from a model id turns over when it changes.
/// </summary>
/// <remarks>
/// The ids used to be literals in seven files, with the cache versions repeating them by
/// hand. These tests drive each service with fake ids, so a literal left behind, or two
/// roles crossed, shows up as the wrong id on the wire.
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

    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public AnthropicModelRoutingTests() => _conn.Open();

    public void Dispose() => _conn.Dispose();

    // ---- Fakes --------------------------------------------------------------

    /// <summary>Records every request and answers each with an empty JSON object.</summary>
    private sealed class Recorder : IAnthropicClient
    {
        public List<AnthropicRequest> Requests { get; } = [];
        public AnthropicRequest? Last => Requests.LastOrDefault();

        public Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                content = new[] { new { type = "text", text = "{}" } },
            }));
        }

        public Task<string> StreamTextAsync(
            AnthropicRequest request, Func<string, string, Task> onText,
            Func<int, Task>? onThinking = null, CancellationToken ct = default) =>
            SendAsync(request, ct);
    }

    /// <summary>Never hits: records the version it was asked for, then runs the factory.</summary>
    private sealed class PassThroughCache : IAiCacheService
    {
        public List<string> Versions { get; } = [];

        public Task<T> GetOrCreateAsync<T>(
            string kind, string modelVersion, IEnumerable<string?> keyParts,
            Func<Task<T>> factory, TimeSpan? ttl = null)
        {
            Versions.Add(modelVersion);
            return factory();
        }
    }

    /// <summary>Records the version it was asked for and stops there.</summary>
    private sealed class VersionProbe : IAiCacheService
    {
        public string? Version { get; private set; }

        public Task<T> GetOrCreateAsync<T>(
            string kind, string modelVersion, IEnumerable<string?> keyParts,
            Func<Task<T>> factory, TimeSpan? ttl = null)
        {
            Version = modelVersion;
            return Task.FromResult(default(T)!);
        }
    }

    private sealed class Cards : ICardLookup
    {
        public Dictionary<string, CardDefinition> ById { get; } = new(StringComparer.Ordinal);

        public Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(ById.TryGetValue(oracleId, out var d) ? d : null);

        public Task<CardDefinition?> GetByNameAsync(string name) => Task.FromResult<CardDefinition?>(null);

        public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Task.FromResult<CardDefinition?>(null);

        public Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => Task.FromResult<PrintingDto[]>([]);

        public Task<RulingDto[]> GetRulingsAsync(string oracleId) => Task.FromResult<RulingDto[]>([]);
    }

    private sealed class Doctrine : ICommanderDoctrine
    {
        public string Text => "DOCTRINE";
        public int ApproximateTokens => 1;
    }

    private sealed class NoAnalysis : ICommanderAnalysis
    {
        public Task<CommanderRequirements> AnalyseAsync(CardDefinition commander) =>
            Task.FromResult(CommanderRequirements.None);
    }

    private sealed class NoCollections : StubCollectionService;

    private sealed class NoSynergy : StubSynergyService;

    private sealed class NoRecentSets : StubScryfallService
    {
        public override Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null) =>
            Task.FromResult<IReadOnlyList<RecentSetDto>>([]);
    }

    private sealed class NoRanking : ICandidateRanking
    {
        public Task<RankedPool> RankAsync(RankRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException("Ranking was not stubbed.");

        public Task<IReadOnlyList<RankedPool>> RankManyAsync(
            IReadOnlyList<RankRequest> requests, CancellationToken ct = default) =>
            throw new NotSupportedException("Ranking was not stubbed.");
    }

    private sealed class NoEdhrec : IEdhrecPoolService
    {
        public Task<IReadOnlyList<EdhrecCard>> GetCommanderPoolAsync(
            string commanderName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EdhrecCard>>([]);
    }

    private static CardDefinition Card(string oracleId, string text = "Draw a card.") =>
        new() { OracleId = oracleId, Name = oracleId, OracleText = text };

    private MtgEngineDbContext Db()
    {
        var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_conn).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private SynergyService Synergy(Recorder model, IOptions<AnthropicModels> models, Cards cards) =>
        new(Db(), new NoCollections(), cards, model, models, new Doctrine(), new NoAnalysis(),
            NullLogger<SynergyService>.Instance);

    private static DeckSuggestionsService Suggestions(
        Recorder model, IAiCacheService cache, IOptions<AnthropicModels> models) =>
        new(new NoRecentSets(), model, models, cache, new NoSynergy(), new NoRanking(), new Doctrine(),
            new NoEdhrec(), NullLogger<DeckSuggestionsService>.Instance);

    private static Cards CommanderAndCard()
    {
        var cards = new Cards();
        cards.ById["cmd"] = Card("cmd");
        cards.ById["card"] = Card("card");
        return cards;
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

        await sut.AnalyseAsync(Card("cmd", "Whenever you attack with a creature with power 4 or greater, draw a card."));

        AssertRoute(model.Last, "fake-cmdr-analysis", "low");
    }

    [Fact]
    public async Task Card_vision_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        var sut = new CardVisionService(model, TestModels.Options, new Cards(),
            NullLogger<CardVisionService>.Instance);

        await sut.IdentifyCardAsync("aGk=", "image/jpeg");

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
        var sut = Synergy(model, TestModels.Options, CommanderAndCard());

        await sut.GetSynergyAsync(new SynergyRequest { CommanderOracleId = "cmd", CardOracleId = "card" });

        AssertRoute(model.Last, "fake-synergy", "low");
    }

    [Fact]
    public async Task Batched_synergy_runs_on_its_role_at_low_effort()
    {
        var model = new Recorder();
        var sut = Synergy(model, TestModels.Options, CommanderAndCard());

        await sut.ScoreCardsAsync("cmd", ["card"]);

        Assert.NotEmpty(model.Requests);
        Assert.All(model.Requests, r => AssertRoute(r, "fake-synergy", "low"));
    }

    [Fact]
    public void Suggestion_reasons_run_on_their_role_at_low_effort()
    {
        var sut = Suggestions(new Recorder(), new PassThroughCache(), TestModels.Options);

        AssertRoute(sut.RequestFor(DeckSuggestionsService.SuggestionPass.Reasons, "p"), "fake-deck-reasons", "low");
    }

    [Fact]
    public void The_suggestion_judge_runs_on_its_own_role_at_medium_effort()
    {
        // The correctness gate: it is the pass that must catch a restricted ability credited
        // to a card that lacks the restriction, so it does not get the reason writer's model.
        var sut = Suggestions(new Recorder(), new PassThroughCache(), TestModels.Options);

        AssertRoute(sut.RequestFor(DeckSuggestionsService.SuggestionPass.Judge, "p"), "fake-judge", "medium");
    }

    // ---- Cache versions follow the configured model ----------------------------

    [Fact]
    public async Task Commander_analysis_cache_turns_over_when_its_model_changes()
    {
        async Task<string> VersionWith(IOptions<AnthropicModels> models)
        {
            var cache = new PassThroughCache();
            var sut = new CommanderAnalysis(cache, new Recorder(), models, NullLogger<CommanderAnalysis>.Instance);
            await sut.AnalyseAsync(Card("cmd", "Flying."));
            return Assert.Single(cache.Versions);
        }

        var before = await VersionWith(TestModels.Options);
        var after = await VersionWith(TestModels.With(m => m.CommanderAnalysis = "fake-other"));

        Assert.Equal(CommanderAnalysis.CacheVersionFor(TestModels.Ids()), before);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task Mana_tune_cache_turns_over_when_its_model_changes()
    {
        async Task<string> VersionWith(IOptions<AnthropicModels> models)
        {
            var cache = new VersionProbe();
            var sut = new ManaFineTuneService(new Recorder(), models, new Doctrine(), cache, new Cards(),
                NullLogger<ManaFineTuneService>.Instance);
            await sut.GetFineTuneAsync(new ManaFineTuneRequest());
            return cache.Version!;
        }

        var before = await VersionWith(TestModels.Options);
        var after = await VersionWith(TestModels.With(m => m.ManaTune = "fake-other"));

        Assert.Equal(ManaFineTuneService.CacheVersionFor(TestModels.Ids()), before);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task Suggestions_cache_turns_over_when_its_models_change()
    {
        async Task<string> VersionWith(IOptions<AnthropicModels> models)
        {
            var cache = new VersionProbe();
            await Suggestions(new Recorder(), cache, models)
                .GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "cmd" });
            return cache.Version!;
        }

        var before = await VersionWith(TestModels.Options);
        var after = await VersionWith(TestModels.With(m => m.SuggestionsJudge = "fake-other"));

        Assert.Equal(DeckSuggestionsService.CacheVersionFor(TestModels.Ids()), before);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task Synergy_cache_turns_over_when_its_model_changes()
    {
        async Task<string> VersionWith(IOptions<AnthropicModels> models)
        {
            using var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            using var db = new MtgEngineDbContext(
                new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(conn).Options);
            db.Database.EnsureCreated();
            var sut = new SynergyService(db, new NoCollections(), CommanderAndCard(), new Recorder(), models,
                new Doctrine(), new NoAnalysis(), NullLogger<SynergyService>.Instance);

            await sut.GetSynergyAsync(new SynergyRequest { CommanderOracleId = "cmd", CardOracleId = "card" });

            return (await db.CardSynergyScores.SingleAsync()).ModelVersion;
        }

        var before = await VersionWith(TestModels.Options);
        var after = await VersionWith(TestModels.With(m => m.Synergy = "fake-other"));

        Assert.Equal(SynergyService.CacheVersionFor(TestModels.Ids(), ScoringMode.Ideal, null, null), before);
        Assert.NotEqual(before, after);
    }

    /// <summary>
    /// Each cached service, its cache version, and every role whose model shapes the cached
    /// answer.
    /// </summary>
    /// <remarks>
    /// Suggestions carry synergy scores from the ranking, and synergy prompts carry the
    /// commander analysis, so those roles reach the suggestions cache too.
    /// </remarks>
    private static readonly Dictionary<string, (Func<AnthropicModels, string> Version, string[] Roles)> Caches = new()
    {
        ["CommanderAnalysis"] = (CommanderAnalysis.CacheVersionFor, [nameof(AnthropicModels.CommanderAnalysis)]),
        ["ManaTune"] = (ManaFineTuneService.CacheVersionFor, [nameof(AnthropicModels.ManaTune)]),
        ["Synergy"] = (
            m => SynergyService.CacheVersionFor(m, ScoringMode.Ideal, null, null),
            [nameof(AnthropicModels.Synergy), nameof(AnthropicModels.CommanderAnalysis)]),
        ["DeckSuggestions"] = (
            DeckSuggestionsService.CacheVersionFor,
            [
                nameof(AnthropicModels.DeckSuggestions), nameof(AnthropicModels.SuggestionsJudge),
                nameof(AnthropicModels.Synergy), nameof(AnthropicModels.CommanderAnalysis),
            ]),
    };

    public static TheoryData<string> CachedServices => [.. Caches.Keys];

    [Theory]
    [MemberData(nameof(CachedServices))]
    public void A_cache_version_turns_over_exactly_when_a_contributing_role_changes(string service)
    {
        var (version, roles) = Caches[service];
        var baseline = version(TestModels.Ids());

        foreach (var role in typeof(AnthropicModels).GetProperties())
        {
            var changed = TestModels.Ids();
            role.SetValue(changed, "fake-other");

            bool turnedOver = version(changed) != baseline;
            Assert.True(
                turnedOver == roles.Contains(role.Name),
                $"{service}: changing {role.Name} {(turnedOver ? "turned the cache over" : "left the cache in place")}");
        }
    }

    [Fact]
    public void The_longest_cache_version_fits_its_column_whatever_the_ids()
    {
        // The ModelVersion column is HasMaxLength(64). Ids are hashed, so their length must
        // not matter: try 60-character ids against the longest form, deck-aware with a focus.
        var models = TestModels.Ids();
        foreach (var role in typeof(AnthropicModels).GetProperties())
            role.SetValue(models, new string('x', 60));

        var synergy = SynergyService.CacheVersionFor(models, ScoringMode.DeckAware, DeckProfile.Build([]), ["wolves"]);

        Assert.Contains("-deckaware-", synergy, StringComparison.Ordinal);
        Assert.Contains("-focus-", synergy, StringComparison.Ordinal);
        Assert.All(
            Caches.Values.Select(c => c.Version(models)).Append(synergy),
            v => Assert.InRange(v.Length, 1, 64));
    }

    // ---- Configuration -----------------------------------------------------

    /// <summary>Binds through the app's own registration, so the test cannot drift from it.</summary>
    private static AnthropicModels Bind(IConfiguration config) =>
        new ServiceCollection()
            .AddSingleton(config)
            .AddAnthropicModels()
            .BuildServiceProvider()
            .GetRequiredService<IOptions<AnthropicModels>>().Value;

    private static AnthropicModels Bind(Dictionary<string, string?> values) =>
        Bind(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static Dictionary<string, string?> AllRoles() =>
        typeof(AnthropicModels).GetProperties()
            .ToDictionary(
                p => $"{AnthropicModels.SectionName}:{p.Name}",
                p => (string?)p.GetValue(TestModels.Ids()));

    [Fact]
    public void Every_role_binds_from_configuration()
    {
        var bound = Bind(AllRoles());

        foreach (var p in typeof(AnthropicModels).GetProperties())
            Assert.Equal(p.GetValue(TestModels.Ids()), p.GetValue(bound));
    }

    [Fact]
    public void A_missing_role_fails_validation_and_names_the_role()
    {
        var values = AllRoles();
        values.Remove($"{AnthropicModels.SectionName}:{nameof(AnthropicModels.Assess)}");

        var ex = Assert.Throws<OptionsValidationException>(() => Bind(values));

        Assert.Contains(nameof(AnthropicModels.Assess), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_validation_refuses_a_missing_role()
    {
        // ValidateOnStart is what stops the app at boot; resolving the options would only
        // fail on the first request that needed them. The host runs this validator on start.
        var values = AllRoles();
        values.Remove($"{AnthropicModels.SectionName}:{nameof(AnthropicModels.CardVision)}");
        var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .AddAnthropicModels()
            .BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IStartupValidator>().Validate());

        Assert.Contains(nameof(AnthropicModels.CardVision), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shipped_defaults_pass_validation()
    {
        // appsettings.json is the single source of the real ids; a default the app would
        // refuse at boot should fail here first.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MtgEngine.Api", "appsettings.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        IConfiguration config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(dir!.FullName, "MtgEngine.Api", "appsettings.json"))
            .Build();
        var bound = Bind(config);

        Assert.All(typeof(AnthropicModels).GetProperties(), p => Assert.False(
            string.IsNullOrWhiteSpace((string?)p.GetValue(bound)), $"{p.Name} has no default"));
    }
}

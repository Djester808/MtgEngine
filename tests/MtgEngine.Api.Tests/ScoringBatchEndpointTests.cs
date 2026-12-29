using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// What a reader gets when the provider fails part of an AI pass. The whole pipeline runs, the real
/// Anthropic client included; only the provider's HTTP answers are faked.
/// </summary>
public sealed class ScoringBatchEndpointTests : IDisposable
{
    private const string CommanderId = "00000000-0000-4000-8000-000000000999";

    private readonly ApiFactory _api = new();
    private readonly LogCapture _log = new();
    private readonly Provider _provider = new();
    private WebApplicationFactory<Program>? _host;
    private HttpClient _http = null!;
    private string _token = string.Empty;

    public void Dispose()
    {
        _host?.Dispose();
        _api.Dispose();
    }

    private static string Id(int i) => $"00000000-0000-4000-8000-{i:D12}";

    private static string Name(int i) => $"card{i:D2}";

    private static string[] Ids(int count) => [.. Enumerable.Range(0, count).Select(Id)];

    private static string[] Names(int from, int count) => [.. Enumerable.Range(from, count).Select(Name)];

    public enum Failure
    {
        Refused,
        CutOff,
        BadRequest,
        TimedOut,
    }

    [Theory]
    [InlineData(Failure.Refused)]
    [InlineData(Failure.CutOff)]
    [InlineData(Failure.BadRequest)]
    [InlineData(Failure.TimedOut)]
    public async Task One_failed_batch_keeps_and_stores_the_other_batches(Failure failure)
    {
        await StartAsync();
        _provider.Fail = asked => asked.Contains(Name(8)) ? failure : null;

        var scored = await ScoreAsync(Ids(20));

        string[] expected = [.. Names(0, 8), .. Names(16, 4)];
        Assert.Equal(expected, scored.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.All(scored, s => Assert.Equal(70, s.Score));
        Assert.Equal(12, await StoredAsync());
    }

    [Fact]
    public async Task A_batch_refused_every_time_does_not_hide_the_stored_scores()
    {
        await StartAsync();
        _provider.Fail = asked => asked.Contains(Name(8)) ? Failure.Refused : null;
        await ScoreAsync(Ids(20));
        _provider.Asked.Clear();

        var scored = await ScoreAsync(Ids(20));

        Assert.Equal(12, scored.Length);
        // Only the failed batch is paid for again.
        Assert.Equal(Names(8, 8), Assert.Single(_provider.Asked));
    }

    [Fact]
    public async Task Scores_already_stored_are_returned_with_the_batches_that_finished()
    {
        await StartAsync();
        await ScoreAsync(Ids(4));
        _provider.Fail = asked => asked.Contains(Name(12)) ? Failure.Refused : null;

        var scored = await ScoreAsync(Ids(20));

        Assert.Equal(Names(0, 12), scored.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(12, await StoredAsync());
    }

    [Theory]
    [InlineData(Failure.Refused, HttpStatusCode.BadGateway)]
    [InlineData(Failure.TimedOut, HttpStatusCode.GatewayTimeout)]
    public async Task Every_batch_failing_with_nothing_stored_is_an_error(Failure failure, HttpStatusCode expected)
    {
        await StartAsync();
        _provider.Fail = _ => failure;

        var response = await SendScoreAsync(Ids(20));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, await StoredAsync());
    }

    [Fact]
    public async Task A_stop_reason_the_client_does_not_know_keeps_a_readable_answer()
    {
        await StartAsync();
        _provider.StopReason = "something_new";

        Assert.Equal(8, (await ScoreAsync(Ids(8))).Length);
    }

    [Fact]
    public async Task A_deck_score_keeps_the_batches_that_finished()
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 10);
        _provider.Fail = asked => asked.Contains(Name(8)) ? Failure.Refused : null;

        var response = await PostAsync($"/api/decks/{deck}/ai-score", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var score = await response.Content.ReadFromJsonAsync<DeckScoreDto>();
        Assert.Equal(Names(0, 8), score!.Cards.Select(c => c.Name));
        Assert.Equal(70, score.AverageScore);
        Assert.Equal(8, await StoredAsync());
    }

    [Fact]
    public async Task A_deck_score_with_every_batch_failed_is_an_error()
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 10);
        _provider.Fail = _ => Failure.Refused;

        var response = await PostAsync($"/api/decks/{deck}/ai-score", new { });

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Suggestions_missing_a_score_are_not_cached(bool wholeBatchRefused)
    {
        await StartAsync();
        if (wholeBatchRefused)
            _provider.Fail = asked => asked.Contains(Name(8)) ? Failure.Refused : null;
        else
            _provider.Omit = Name(8);
        await SuggestAsync();

        _provider.Fail = _ => null;
        _provider.Omit = null;
        _provider.Asked.Clear();
        await SuggestAsync();

        Assert.Contains(Name(8), Assert.Single(_provider.Asked));
    }

    [Fact]
    public async Task Suggestions_with_every_score_are_cached()
    {
        await StartAsync();
        await SuggestAsync();
        var calls = _provider.Calls;
        Assert.True(calls > 0);

        await SuggestAsync();

        // Not one call: a list that was rebuilt would pay for its reasons again.
        Assert.Equal(calls, _provider.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"main":[],"substitutes":[]}""")]
    public async Task A_deck_build_answer_with_no_cards_is_an_error(string? answer)
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 0);
        _provider.Build = answer;

        var response = await PlanAsync(deck);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains(_log.Entries, e => e.Message.Contains("Build response was not usable JSON.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"main":[],"side":["card00"]}""")]
    [InlineData("""{"main":[],"maybe":["card00"]}""")]
    public async Task A_deck_build_answer_with_only_side_or_maybe_cards_is_a_plan(string answer)
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 0);
        _provider.Build = answer;

        Assert.Equal(HttpStatusCode.OK, (await PlanAsync(deck)).StatusCode);
    }

    [Fact]
    public async Task A_stream_error_is_logged_with_its_type_and_not_the_http_status()
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 0);
        _provider.StreamError = "api_error";

        var response = await PlanAsync(deck);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(
            "Anthropic AI build api_error: api_error: boom",
            Assert.Single(_log.Entries, e => e.Message.Contains("boom", StringComparison.Ordinal)).Message);
    }

    // ---- Driving the API --------------------------------------------

    private async Task StartAsync()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            var pool = new Pool();
            services.RemoveAll<IScryfallService>();
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<IScryfallService>(pool);
            services.AddSingleton<ICardLookup>(pool);
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton<IAnthropicClient, AnthropicClient>();
            services.AddHttpClient("AnthropicApi").ConfigurePrimaryHttpMessageHandler(() => _provider);
            services.RemoveAll<ICommanderAnalysis>();
            services.AddScoped<ICommanderAnalysis, NoAnalysis>();
            services.RemoveAll<ICommanderDoctrine>();
            services.AddSingleton<ICommanderDoctrine, Doctrine>();
            services.RemoveAll<IEdhrecPoolService>();
            services.AddSingleton<IEdhrecPoolService, NoEdhrec>();
            services.AddSingleton<ILoggerProvider>(_log);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });

        await _api.AddUserAsync("Jace");
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        _token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body) =>
        _http.SendAsync(ApiFactory.Post(path, body, _token));

    private Task<HttpResponseMessage> SendScoreAsync(string[] ids) =>
        PostAsync("/api/decks/synergy/batch", new { commanderOracleId = CommanderId, cardOracleIds = ids });

    private async Task<ScoredCardDto[]> ScoreAsync(string[] ids)
    {
        var response = await SendScoreAsync(ids);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ScoredCardDto[]>())!;
    }

    private async Task SuggestAsync()
    {
        var response = await PostAsync("/api/decks/suggestions", new { commanderOracleId = CommanderId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> PlanAsync(Guid deck) =>
        PostAsync($"/api/decks/{deck}/ai-build/plan", new { commanderOracleId = CommanderId, bracket = 3, priceRange = "any" });

    private async Task<Guid> DeckAsync(int cards)
    {
        var created = await PostAsync("/api/decks", new { name = "Deck", format = "commander", commanderOracleId = CommanderId });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        for (int i = 0; i < cards; i++)
        {
            var added = await PostAsync($"/api/decks/{id}/cards", new { oracleId = Id(i), quantity = 1 });
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        }
        return id;
    }

    private Task<int> StoredAsync() => _api.WithDbAsync(db => db.CardSynergyScores.CountAsync());

    /// <summary>A commander and twenty cards, all in the one candidate pool.</summary>
    private sealed class Pool : StubScryfallService, ICardLookup
    {
        // A build plan reads the local catalogue only.
        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct) =>
            GetByOracleIdAsync(oracleId);

        private static readonly CardDefinition[] Cards =
            [.. Enumerable.Range(0, 20).Select(i => new CardDefinition { OracleId = Id(i), Name = Name(i), OracleText = "Draw a card." })];

        private static readonly CardDefinition Commander = new()
        {
            OracleId = CommanderId,
            Name = "Commander",
            OracleText = "Flying.",
        };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(Cards.Append(Commander).FirstOrDefault(c => c.OracleId == oracleId));

        public override Task<CardDefinition?> GetByNameAsync(string name) =>
            Task.FromResult(Cards.FirstOrDefault(c => c.Name == name));

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => Task.FromResult<PrintingDto[]>([]);

        public override Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null) =>
            Task.FromResult<IReadOnlyList<RecentSetDto>>([]);

        public override Task<IReadOnlySet<string>> GetRecentSetCodesAsync(int monthsBack = 6, int? maxSets = null) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

        public override Task<string[]> GetRecentCardNamesAsync(
            IReadOnlySet<string> setCodes, IReadOnlySet<ManaColor> commanderColors,
            IReadOnlySet<string>? allowedRarities = null, bool debutOnly = false) =>
            Task.FromResult<string[]>([]);

        public override Task<IReadOnlyDictionary<CardRole, string[]>> GetLegalCardsByRoleAsync(
            IReadOnlySet<ManaColor> commanderColors, int perRoleLimit, decimal? maxUsd = null) =>
            Task.FromResult<IReadOnlyDictionary<CardRole, string[]>>(new Dictionary<CardRole, string[]>());

        public override Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
            IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
            IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
            CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
            int limit = 50, int offset = 0)
        {
            CardDefinition[] pool = gameChangersOnly || setCodes is not null ? [] : Cards;
            return Task.FromResult((pool, pool.Length));
        }
    }

    /// <summary>The provider's side of the wire.</summary>
    private sealed class Provider : HttpMessageHandler
    {
        /// <summary>The card names of every scoring batch asked for.</summary>
        public System.Collections.Concurrent.ConcurrentBag<string[]> Asked { get; } = [];
        private int _calls;
        public int Calls => _calls;
        public Func<string[], Failure?> Fail { get; set; } = _ => null;
        public string? Omit { get; set; }
        public string StopReason { get; set; } = "end_turn";

        /// <summary>The build's answer text; null is a turn that holds only thinking.</summary>
        public string? Build { get; set; }
        public string? StreamError { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (sent.RootElement.TryGetProperty("stream", out _))
                return Stream();

            var prompt = sent.RootElement.GetProperty("messages")[0].GetProperty("content");
            var text = prompt.ValueKind == JsonValueKind.String ? prompt.GetString()! : string.Empty;
            string[] asked = [.. Regex.Matches(text, @"^- (card\d\d) \|", RegexOptions.Multiline, TimeSpan.FromSeconds(1))
                .Select(m => m.Groups[1].Value)];

            if (!text.StartsWith("Score how well", StringComparison.Ordinal))
                return Message("""{"reasons":[],"checks":[],"verdict":"Fine.","findings":[]}""", "end_turn");

            Asked.Add(asked);
            return Fail(asked) switch
            {
                Failure.Refused => Message(string.Empty, "refusal"),
                Failure.CutOff => Message("""{"scores":[""", "max_tokens"),
                Failure.BadRequest => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") },
                Failure.TimedOut => throw new TaskCanceledException(),
                _ => Message(
                    JsonSerializer.Serialize(new
                    {
                        scores = asked.Where(n => n != Omit).Select(n => new { name = n, score = 70, reason = "r" }),
                    }),
                    StopReason),
            };
        }

        private static HttpResponseMessage Message(string text, string stopReason) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                content = new[] { new { type = "text", text } },
                stop_reason = stopReason,
            }),
        };

        private HttpResponseMessage Stream()
        {
            object[] frames = StreamError is not null
                ? [new { type = "error", error = new { type = StreamError, message = "boom" } }]
                :
                [
                    new
                    {
                        type = "content_block_delta",
                        delta = Build is null
                            ? (object)new { type = "thinking_delta", thinking = "hm" }
                            : new { type = "text_delta", text = Build },
                    },
                    new { type = "message_delta", delta = new { stop_reason = "end_turn" } },
                    new { type = "message_stop" },
                ];
            var body = string.Concat(frames.Select(f => $"data: {JsonSerializer.Serialize(f)}\n\n"));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("text/event-stream")),
            };
        }
    }
}

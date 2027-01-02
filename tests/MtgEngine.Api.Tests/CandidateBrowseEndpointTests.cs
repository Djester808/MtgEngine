using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <c>GET /api/cards/candidates</c> through the real pipeline, ranking and synergy scorer, with
/// only the card data and the Anthropic client faked: a synergy browse stops its model call when
/// the client leaves, refuses a focus past its caps, and shares scores between focus lists that
/// say the same thing.
/// </summary>
public sealed class CandidateBrowseEndpointTests : IDisposable
{
    private const string CommanderId = "11111111-1111-4111-8111-111111111111";
    private const string CardOracleId = "22222222-2222-4222-8222-222222222222";

    private readonly ApiFactory _api = new();
    private WebApplicationFactory<Program>? _host;

    public void Dispose()
    {
        _host?.Dispose();
        _api.Dispose();
    }

    /// <summary>The commander, and a pool of one card named the way <see cref="Recorder"/> scores.</summary>
    private sealed class OneCardPool : StubScryfallService
    {
        private static readonly CardDefinition Commander = new() { OracleId = CommanderId, Name = "Commander", OracleText = "Flying." };
        private static readonly CardDefinition Pick = new() { OracleId = CardOracleId, Name = "card", OracleText = "Draw a card." };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(oracleId switch
            {
                CommanderId => Commander,
                CardOracleId => Pick,
                _ => null,
            });

        public override Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
            IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
            IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
            CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
            int limit = 50, int offset = 0) =>
            Task.FromResult<(CardDefinition[], int)>(([Pick], 1));

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => Task.FromResult<PrintingDto[]>([]);
    }

    /// <summary>
    /// Holds every model call open until its token is cancelled, and says when one arrives and
    /// whether its token fired. <see cref="Release"/> lets a call that is never cancelled finish,
    /// so a red run fails on the assertion rather than hanging the host.
    /// </summary>
    private sealed class HangingModel : IAnthropicClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }

            return "{}";
        }

        public Task<string> StreamTextAsync(
            AnthropicRequest request, Func<string, Task> onText,
            Func<int, Task>? onThinking = null, CancellationToken ct = default) =>
            SendAsync(request, ct);
    }

    private sealed class OneLookupDown : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = "Commander" });

        public override Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
            IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
            IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
            CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
            int limit = 50, int offset = 0) =>
            Task.FromResult<(CardDefinition[], int)>(([
                new() { OracleId = "down", Name = "Down" }, new() { OracleId = "up", Name = "Up" }], 2));

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => oracleId == "down"
            ? throw new PrintingLookupException()
            : Task.FromResult<PrintingDto[]>([new() { ScryfallId = "printing", SetCode = "tst" }]);
    }

    [Fact]
    public async Task A_browse_page_keeps_the_card_whose_printing_lookup_failed()
    {
        var page = await new CandidateBrowseService(new OneLookupDown(), null!)
            .BrowseAsync(CommanderId, null, null, null, null, null, null, null, 30, 0, default);

        Assert.Equal([("Down", null), ("Up", "printing")], page.Cards.Select(c => (c.Card.Name, c.ScryfallId)));
    }

    private async Task<(HttpClient Http, string Token)> StartAsync(IAnthropicClient model)
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            var pool = new OneCardPool();
            services.RemoveAll<IScryfallService>();
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<IScryfallService>(pool);
            services.AddSingleton<ICardLookup>(pool);
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton(model);
            services.RemoveAll<ICommanderAnalysis>();
            services.AddScoped<ICommanderAnalysis, NoAnalysis>();
            services.RemoveAll<ICommanderDoctrine>();
            services.AddSingleton<ICommanderDoctrine, Doctrine>();
        }));
        var http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });

        await _api.AddUserAsync("Jace");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return (http, body.RootElement.GetProperty("token").GetString()!);
    }

    private static HttpRequestMessage Browse(string token, string rank, string? focus)
    {
        var path = $"/api/cards/candidates?commanderOracleId={CommanderId}&rank={rank}&limit=30&offset=0";
        if (focus is not null)
            path += "&focus=" + Uri.EscapeDataString(focus);
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static int ScoringCalls(Recorder model) =>
        model.Requests.Count(r => r.Operation == "deck-scoring");

    private static async Task<int?> OnlyScoreAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var pool = await response.Content.ReadFromJsonAsync<CandidatePoolDto>();
        return Assert.Single(pool!.Cards).Score;
    }

    private static async Task AssertFocusRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "Focus can have at most 70 themes of 60 characters each.",
            body.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_client_that_leaves_a_synergy_browse_cancels_the_model_call()
    {
        var model = new HangingModel();
        var (http, token) = await StartAsync(model);
        using var leave = new CancellationTokenSource();

        var browse = http.SendAsync(Browse(token, "synergy", "tokens"), leave.Token);
        try
        {
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await leave.CancelAsync();

            // The model call itself sees the abort; a call left running would time out here.
            await model.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            // The test server finishes the response before the client send returns, so a call
            // that never saw the abort is let go here rather than hanging the run.
            model.Release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browse);
    }

    // 71 themes, then one theme of 61 characters.
    public static TheoryData<string> FocusPastItsCaps =>
    [
        string.Join(',', Enumerable.Range(0, 71).Select(i => $"theme{i}")),
        "tokens," + new string('w', 61),
    ];

    [Theory]
    [MemberData(nameof(FocusPastItsCaps))]
    public async Task A_synergy_browse_with_a_focus_past_its_caps_is_a_400_before_any_model_call(string focus)
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);

        await AssertFocusRefusedAsync(await http.SendAsync(Browse(token, "synergy", focus)));
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_synergy_browse_with_70_themes_of_60_characters_is_scored()
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);
        // Empty entries and the spaces around a theme are not themes, so they do not count.
        var focus = " , " + string.Join(" , ", Enumerable.Range(0, 70).Select(i => i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + new string('w', 58))) + ",,";

        Assert.Equal(70, await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", focus))));
        Assert.Equal(1, ScoringCalls(model));
    }

    [Fact]
    public async Task A_synergy_browse_without_a_focus_sends_the_scorer_no_focus()
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);

        Assert.Equal(70, await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", focus: null))));

        Assert.DoesNotContain("player_focus", PromptOf(Assert.Single(model.Requests)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_relevance_browse_ignores_the_focus_and_asks_the_model_nothing()
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);
        var tooMany = string.Join(',', Enumerable.Range(0, 71).Select(i => $"theme{i}"));

        Assert.Null(await OnlyScoreAsync(await http.SendAsync(Browse(token, "relevance", tooMany))));
        Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData("Tokens,Wolves", " wolves , TOKENS,tokens")]
    [InlineData("wolf tribal", "wolf  tribal")]
    [InlineData("wolf tribal", "wolf\ttribal")]
    public async Task Focus_lists_naming_the_same_themes_share_one_scoring(string first, string second)
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);

        Assert.Equal(70, await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", first))));
        Assert.Equal(70, await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", second))));

        Assert.Equal(1, ScoringCalls(model));
    }

    [Fact]
    public async Task A_different_focus_is_scored_again()
    {
        var model = new Recorder();
        var (http, token) = await StartAsync(model);

        await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", "tokens")));
        await OnlyScoreAsync(await http.SendAsync(Browse(token, "synergy", "wolves")));

        Assert.Equal(2, ScoringCalls(model));
    }
}

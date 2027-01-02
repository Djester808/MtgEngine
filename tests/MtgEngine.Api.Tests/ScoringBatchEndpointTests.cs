using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private readonly Clock _clock = new();
    private readonly ScoreSaves _saves = new();
    private readonly TaskCompletionSource _scoringRequestEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Pool cards that carry another name than <see cref="Name"/>.</summary>
    private readonly Dictionary<int, string> _renamed = [];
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

    // The client logs what the provider answered; only a failure it did not log gets a line here.
    [Theory]
    [InlineData(Failure.Refused, 0)]
    [InlineData(Failure.TimedOut, 1)]
    public async Task A_failed_batch_is_logged_once(Failure failure, int batchLines)
    {
        await StartAsync();
        _provider.Fail = asked => asked.Contains(Name(8)) ? failure : null;

        await ScoreAsync(Ids(20));

        Assert.Equal(batchLines, _log.Entries.Count(e => e.Message.Contains("A scoring batch failed", StringComparison.Ordinal)));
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
        Assert.Equal((8, 10), (score.ScoredCount, score.CardCount));
        Assert.Equal(8, await StoredAsync());
    }

    [Fact]
    public async Task A_deck_score_stores_a_zero_and_leaves_it_out_of_the_average()
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 10);
        _provider.ScoreOf = name => name == Name(0) ? 0 : null;

        var response = await PostAsync($"/api/decks/{deck}/ai-score", new { });

        var score = await response.Content.ReadFromJsonAsync<DeckScoreDto>();
        Assert.Equal((9, 70), (score!.Cards.Length, score.AverageScore));
        Assert.Equal(10, await StoredAsync());
    }

    // ---- What a repeated view pays for ------------------------------

    [Fact]
    public async Task A_card_scored_zero_is_not_paid_for_again_and_stays_out_of_the_list()
    {
        await StartAsync();
        _provider.ScoreOf = name => name == Name(0) ? 0 : null;
        var first = await ScoreAsync(Ids(8));
        var calls = _provider.Calls;

        var second = await ScoreAsync(Ids(8));

        Assert.Equal(calls, _provider.Calls);
        Assert.Equal(Names(1, 7), first.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Names(1, 7), second.Select(s => s.Name).Order(StringComparer.Ordinal));
        Assert.Equal(8, await StoredAsync());
    }

    [Fact]
    public async Task A_card_the_model_leaves_out_is_not_asked_again_for_an_hour()
    {
        await StartAsync();
        _provider.Omit = Name(0);
        await ScoreAsync(Ids(8));

        _clock.Ahead = TimeSpan.FromMinutes(59);
        Assert.Equal(7, (await ScoreAsync(Ids(8))).Length);
        Assert.Single(_provider.Asked);

        _provider.Asked.Clear();
        _clock.Ahead = TimeSpan.FromMinutes(61);
        await ScoreAsync(Ids(8));
        Assert.Equal([Name(0)], Assert.Single(_provider.Asked));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "wolves")]
    public async Task A_left_out_card_is_asked_again_when_the_answer_could_differ(bool analysisFails, string? focus)
    {
        await StartAsync(analysisFails);
        _provider.Omit = Name(0);
        await ScoreAsync(Ids(1));
        _provider.Asked.Clear();

        var response = await PostAsync("/api/decks/synergy/batch", new
        {
            commanderOracleId = CommanderId,
            cardOracleIds = Ids(1),
            focus = focus is null ? Array.Empty<string>() : [focus],
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([Name(0)], Assert.Single(_provider.Asked));
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(9, false)]
    public async Task Suggestions_scored_for_under_half_the_cards_are_kept_for_a_minute_only(int scored, bool keptForAnHour)
    {
        await StartAsync();
        await ScoreAsync(Ids(scored));
        _provider.Fail = _ => Failure.Refused;
        await SuggestAsync();
        var calls = _provider.Calls;

        _clock.Ahead = TimeSpan.FromSeconds(59);
        await SuggestAsync();
        Assert.Equal(calls, _provider.Calls);

        _clock.Ahead = TimeSpan.FromSeconds(61);
        await SuggestAsync();
        Assert.Equal(keptForAnHour, calls == _provider.Calls);
    }

    [Fact]
    public async Task Scores_that_cannot_be_saved_do_not_stop_the_suggestions_being_kept()
    {
        await StartAsync();
        await _api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER clash BEFORE INSERT ON CardSynergyScores BEGIN SELECT RAISE(ABORT, 'clash'); END"));

        await SuggestAsync();
        var calls = _provider.Calls;
        await SuggestAsync();

        Assert.Equal(calls, _provider.Calls);
    }

    [Fact]
    public async Task One_score_that_cannot_be_saved_does_not_lose_the_others()
    {
        await StartAsync();
        await _api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER clash BEFORE INSERT ON CardSynergyScores WHEN NEW.CardOracleId LIKE '%000000000000' "
            + "BEGIN SELECT RAISE(ABORT, 'clash'); END"));
        await ScoreAsync(Ids(8));
        Assert.Equal("Failed to persist 1 of 8 synergy scores", Assert.Single(SaveWarnings()).Message);
        _provider.Asked.Clear();

        await ScoreAsync(Ids(8));

        Assert.Equal(7, await StoredAsync());
        Assert.Equal([Name(0)], Assert.Single(_provider.Asked));
    }

    private LogCapture.Entry[] SaveWarnings() =>
        [.. _log.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("synergy scores", StringComparison.Ordinal))];

    // Each try against a locked database waits out its whole timeout, so there is only the one.
    [Theory]
    [InlineData(5, 8)]
    [InlineData(6, 8)]
    [InlineData(19, 1)]
    public async Task A_save_that_a_row_by_row_retry_cannot_help_is_tried_once(int sqliteError, int cards)
    {
        _saves.Error = _ => sqliteError;
        await StartAsync();

        var scored = await ScoreAsync(Ids(cards));

        Assert.Equal(cards, scored.Length);
        Assert.Equal(1, _saves.Tries);
        Assert.Equal($"Failed to persist {cards} of {cards} synergy scores", Assert.Single(SaveWarnings()).Message);
    }

    // The whole save and then one row are refused, one row is saved, and then the lock starts.
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task A_lock_that_starts_midway_stops_the_row_by_row_save(int sqliteError)
    {
        _saves.Error = attempt => attempt switch { 1 or 2 => 19, 3 => null, _ => sqliteError };
        await StartAsync();

        await ScoreAsync(Ids(8));

        Assert.Equal(4, _saves.Tries);
        Assert.Equal(1, await StoredAsync());
        var warning = Assert.Single(SaveWarnings());
        Assert.Equal("Failed to persist 7 of 8 synergy scores", warning.Message);
        Assert.Equal(sqliteError, Assert.IsType<SqliteException>(warning.Exception!.GetBaseException()).SqliteErrorCode);
    }

    /// <summary>Refuses a score insert with the SQLite error its attempt number is given.</summary>
    private sealed class ScoreSaves : DbCommandInterceptor
    {
        public Func<int, int?> Error { get; set; } = _ => null;

        public int Tries { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"CardSynergyScores\"", StringComparison.Ordinal) && Error(++Tries) is { } code)
                throw new SqliteException("refused", code);
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("card00", "card00")]
    [InlineData("card00 // back", "card00")]
    public async Task A_card_listed_twice_takes_the_last_answer_and_is_not_paid_for_again(string name, string answeredAs)
    {
        _renamed[0] = name;
        await StartAsync();
        _provider.AnswerAs = asked => asked.Split(" // ")[0];
        _provider.ListedBefore = (answeredAs, 20);
        var first = await ScoreAsync(Ids(8));
        var calls = _provider.Calls;

        var second = await ScoreAsync(Ids(8));

        Assert.Equal(calls, _provider.Calls);
        var usual = name.Contains(" // ", StringComparison.Ordinal) ? 10 : 70;
        Assert.Equal(usual, first.Single(s => s.OracleId == Id(0)).Score);
        Assert.Equal(usual, second.Single(s => s.OracleId == Id(0)).Score);
    }

    // A list the model cut short is as thin an hour later; one a failed batch cut short may not be.
    [Fact]
    public async Task Suggestions_thin_from_left_out_cards_are_kept_for_an_hour()
    {
        await StartAsync();
        _provider.LeavesOut = name => string.CompareOrdinal(name, Name(4)) >= 0;
        await SuggestAsync();
        var calls = _provider.Calls;

        for (int minute = 1; minute <= 5; minute++)
        {
            _clock.Ahead = TimeSpan.FromMinutes(minute) + TimeSpan.FromSeconds(minute);
            await SuggestAsync();
        }

        _clock.Ahead = TimeSpan.FromMinutes(59);
        await SuggestAsync();
        Assert.Equal(calls, _provider.Calls);

        _clock.Ahead = TimeSpan.FromMinutes(61);
        await SuggestAsync();
        Assert.True(_provider.Calls > calls);
    }

    // ---- A build that would give nothing ----------------------------

    [Fact]
    public async Task A_full_deck_is_refused_and_pays_for_nothing()
    {
        await StartAsync(realAnalysis: true);
        var deck = await DeckAsync(cards: 0);
        await AddAsync(deck, 0, 99);

        var response = await PlanAsync(deck);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "The deck has no free slots.",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Equal(0, _provider.Calls);
    }

    [Theory]
    [InlineData(98, false, """{"main":["card01"]}""")]
    [InlineData(99, true, """{"main":["card01"],"side":["card02"]}""")]
    // No slot is free, so an answer that fills none has not failed.
    [InlineData(99, true, """{"main":["Nobody"],"side":[]}""")]
    public async Task A_deck_with_a_board_to_fill_is_built(int copies, bool sideboard, string answer)
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 0);
        await AddAsync(deck, 0, copies);
        _provider.Build = answer;

        Assert.Equal(HttpStatusCode.OK, (await PlanAsync(deck, sideboard)).StatusCode);
    }

    [Theory]
    [InlineData("""{"main":["",""]}""", false)]
    [InlineData("""{"main":["Nobody"]}""", false)]
    [InlineData("""{"main":[],"substitutes":["Nobody"]}""", false)]
    [InlineData("""{"main":[""],"side":["Nobody"]}""", true)]
    public async Task A_deck_build_answer_that_names_no_real_card_is_an_error(string answer, bool sideboard)
    {
        await StartAsync();
        var deck = await DeckAsync(cards: 0);
        _provider.Build = answer;

        var response = await PlanAsync(deck, sideboard);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(
            "The AI provider could not be reached or returned an error. Please retry.",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Contains(_log.Entries, e => e.Message.Contains("Build response named no usable card.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"main":["card00"]}""", false, 1)]
    [InlineData("""{"main":["Nobody"],"side":["card01"]}""", true, 0)]
    public async Task A_deck_build_answer_with_a_real_card_somewhere_is_a_plan(string answer, bool sideboard, int inDeck)
    {
        await StartAsync();
        // card00 is in the deck already, so naming it again adds nothing.
        var deck = await DeckAsync(cards: inDeck);
        _provider.Build = answer;

        Assert.Equal(HttpStatusCode.OK, (await PlanAsync(deck, sideboard)).StatusCode);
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
    public async Task Suggestions_missing_a_score_are_served_again_for_an_hour_only(bool wholeBatchRefused)
    {
        await StartAsync();
        if (wholeBatchRefused)
            _provider.Fail = asked => asked.Contains(Name(8)) ? Failure.Refused : null;
        else
            _provider.Omit = Name(8);
        await SuggestAsync();
        var calls = _provider.Calls;

        _clock.Ahead = TimeSpan.FromMinutes(59);
        await SuggestAsync();
        Assert.Equal(calls, _provider.Calls);

        _provider.Asked.Clear();
        _clock.Ahead = TimeSpan.FromMinutes(61);
        await SuggestAsync();
        Assert.Contains(Name(8), Assert.Single(_provider.Asked));
    }

    [Fact]
    public async Task A_complete_suggestions_answer_replaces_the_short_lived_one()
    {
        await StartAsync();
        _provider.Omit = Name(8);
        await SuggestAsync();

        _provider.Omit = null;
        _clock.Ahead = TimeSpan.FromHours(2);
        await SuggestAsync();
        var calls = _provider.Calls;

        _clock.Ahead = TimeSpan.FromDays(2);
        await SuggestAsync();

        Assert.Equal(calls, _provider.Calls);
    }

    public enum AlsoWrong
    {
        NoAnalysis,
        ReasonPassFailed,
        NoScoreAtAll,
    }

    [Theory]
    [InlineData(AlsoWrong.NoAnalysis)]
    [InlineData(AlsoWrong.ReasonPassFailed)]
    [InlineData(AlsoWrong.NoScoreAtAll)]
    public async Task Suggestions_with_more_than_a_missing_score_are_not_stored(AlsoWrong flaw)
    {
        await StartAsync(analysisFails: flaw == AlsoWrong.NoAnalysis);
        _provider.Omit = Name(8);
        _provider.OtherPassesFail = flaw == AlsoWrong.ReasonPassFailed;
        _provider.ScoreNothing = flaw == AlsoWrong.NoScoreAtAll;
        await SuggestAsync();
        var calls = _provider.Calls;

        await SuggestAsync();

        Assert.Equal(0, await _api.WithDbAsync(db => db.AiResponseCache.CountAsync(c => c.Kind == "suggestions")));
        // With nothing scored, every card was left out, and those wait before they are asked again.
        Assert.Equal(flaw != AlsoWrong.NoScoreAtAll, _provider.Calls > calls);
    }

    [Fact]
    public async Task A_front_face_name_scores_its_own_double_faced_card()
    {
        _renamed[0] = "card00 // back";
        _renamed[1] = "card01 // back";
        await StartAsync();
        _provider.AnswerAs = name => name.Split(" // ")[0];

        var scored = await ScoreAsync(Ids(8));

        Assert.Equal(8, scored.Length);
        Assert.Equal(("card00 // back", 10), scored.Where(s => s.OracleId == Id(0)).Select(s => (s.Name, s.Score)).Single());
        Assert.Equal(("card01 // back", 11), scored.Where(s => s.OracleId == Id(1)).Select(s => (s.Name, s.Score)).Single());
    }

    [Theory]
    [InlineData("card00 // one", "card00 // two", new string[0])]
    // Answered twice under one name: which answer is whose cannot be told.
    [InlineData("card00 // one", "card00", new string[0])]
    [InlineData("card00", "card00 // two", new string[0])]
    public async Task A_front_face_name_two_cards_share_is_not_guessed(string first, string second, string[] scoredNames)
    {
        _renamed[0] = first;
        _renamed[1] = second;
        await StartAsync();
        _provider.AnswerAs = name => name.Split(" // ")[0];

        var scored = await ScoreAsync(Ids(8));

        Assert.Equal(scoredNames, scored.Where(s => s.OracleId == Id(0) || s.OracleId == Id(1)).Select(s => s.Name));
    }

    [Fact]
    public async Task A_reader_who_leaves_between_batches_is_not_a_failed_batch()
    {
        await StartAsync();
        _provider.Hang = asked => asked.Contains(Name(8));
        using var leave = new CancellationTokenSource();

        var response = _http.SendAsync(
            ApiFactory.Post("/api/decks/synergy/batch", new { commanderOracleId = CommanderId, cardOracleIds = Ids(20) }, _token),
            leave.Token);
        await _provider.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await leave.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        await _scoringRequestEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("A scoring batch failed", StringComparison.Ordinal));
        Assert.Equal(0, await StoredAsync());
    }

    [Fact]
    public async Task An_unexpected_exception_in_one_batch_is_not_a_partial_answer()
    {
        await StartAsync();
        _provider.Throws = asked => asked.Contains(Name(8));

        var response = await SendScoreAsync(Ids(20));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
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

    private async Task StartAsync(bool analysisFails = false, bool realAnalysis = false)
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            var pool = new Pool(_renamed);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IStartupFilter>(new ScoringRequestEnd(_scoringRequestEnded));
            services.RemoveAll<IScryfallService>();
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<IScryfallService>(pool);
            services.AddSingleton<ICardLookup>(pool);
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton<IAnthropicClient, AnthropicClient>();
            services.AddHttpClient("AnthropicApi").ConfigurePrimaryHttpMessageHandler(() => _provider);
            if (!realAnalysis)
            {
                services.RemoveAll<ICommanderAnalysis>();
                if (analysisFails)
                    services.AddScoped<ICommanderAnalysis, FailingAnalysis>();
                else
                    services.AddScoped<ICommanderAnalysis, NoAnalysis>();
            }
            services.RemoveAll<ICommanderDoctrine>();
            services.AddSingleton<ICommanderDoctrine, Doctrine>();
            services.RemoveAll<IEdhrecPoolService>();
            services.AddSingleton<IEdhrecPoolService, NoEdhrec>();
            services.AddSingleton<ILoggerProvider>(_log);
            services.ConfigureDbContext<MtgEngine.Api.Data.MtgEngineDbContext>(o => o.AddInterceptors(_saves));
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

    private Task<HttpResponseMessage> PlanAsync(Guid deck, bool sideboard = false) =>
        PostAsync(
            $"/api/decks/{deck}/ai-build/plan",
            new { commanderOracleId = CommanderId, bracket = 3, priceRange = "any", includeSideboard = sideboard });

    private async Task AddAsync(Guid deck, int card, int quantity)
    {
        var added = await PostAsync($"/api/decks/{deck}/cards", new { oracleId = Id(card), quantity });
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
    }

    private async Task<Guid> DeckAsync(int cards)
    {
        var created = await PostAsync("/api/decks", new { name = "Deck", format = "commander", commanderOracleId = CommanderId });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        for (int i = 0; i < cards; i++)
            await AddAsync(id, i, 1);
        return id;
    }

    private Task<int> StoredAsync() => _api.WithDbAsync(db => db.CardSynergyScores.CountAsync());

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed class FailingAnalysis : ICommanderAnalysis
    {
        public Task<CommanderRequirements> AnalyseAsync(CardDefinition commander, CancellationToken ct) =>
            throw new TimeoutException();
    }

    /// <summary>Says when the server is done with a scoring request, which the reader does not wait for.</summary>
    private sealed class ScoringRequestEnd(TaskCompletionSource ended) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                try
                { await following(context); }
                finally
                {
                    if (context.Request.Path == "/api/decks/synergy/batch")
                        ended.TrySetResult();
                }
            });
            next(app);
        };
    }

    /// <summary>A commander and twenty cards, all in the one candidate pool.</summary>
    internal sealed class Pool(IReadOnlyDictionary<int, string> renamed) : StubScryfallService, ICardLookup
    {
        // A build plan reads the local catalogue only.
        Task<CardDefinition?> ICardLookup.GetLocalByOracleIdAsync(string oracleId, CancellationToken ct) =>
            GetByOracleIdAsync(oracleId);

        private readonly CardDefinition[] _cards =
        [
            .. Enumerable.Range(0, 20).Select(i => new CardDefinition
            {
                OracleId = Id(i),
                Name = renamed.GetValueOrDefault(i, ScoringBatchEndpointTests.Name(i)),
                OracleText = "Draw a card.",
                Legalities = new Dictionary<string, string> { ["commander"] = "legal" },
            }),
        ];

        private static readonly CardDefinition Commander = new()
        {
            OracleId = CommanderId,
            Name = "Commander",
            OracleText = "Flying.",
        };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(_cards.Append(Commander).FirstOrDefault(c => c.OracleId == oracleId));

        public override Task<CardDefinition?> GetByNameAsync(string name) =>
            Task.FromResult(_cards.FirstOrDefault(c => c.Name == name));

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
            CardDefinition[] pool = gameChangersOnly || setCodes is not null ? [] : _cards;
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
        public Func<string, bool> LeavesOut { get; set; } = _ => false;

        /// <summary>An extra entry under one name, listed ahead of the real ones.</summary>
        public (string Name, int Score)? ListedBefore { get; set; }

        /// <summary>A score for one card in place of the usual one.</summary>
        public Func<string, int?> ScoreOf { get; set; } = _ => null;
        public string StopReason { get; set; } = "end_turn";

        /// <summary>The build's answer text; null is a turn that holds only thinking.</summary>
        public string? Build { get; set; }
        public string? StreamError { get; set; }

        /// <summary>The name the model writes for a card it was asked about.</summary>
        public Func<string, string> AnswerAs { get; set; } = name => name;
        public bool ScoreNothing { get; set; }
        public bool OtherPassesFail { get; set; }
        public Func<string[], bool> Hang { get; set; } = _ => false;
        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<string[], bool> Throws { get; set; } = _ => false;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            using var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (sent.RootElement.TryGetProperty("stream", out _))
                return Stream();

            var prompt = sent.RootElement.GetProperty("messages")[0].GetProperty("content");
            var text = prompt.ValueKind == JsonValueKind.String ? prompt.GetString()! : string.Empty;
            string[] asked = [.. Regex.Matches(text, @"^- (card\d\d(?: // \w+)?) \|", RegexOptions.Multiline, TimeSpan.FromSeconds(1))
                .Select(m => m.Groups[1].Value)];

            if (!text.StartsWith("Score how well", StringComparison.Ordinal))
                return Message(
                    """{"reasons":[],"checks":[],"verdict":"Fine.","findings":[]}""",
                    OtherPassesFail ? "refusal" : "end_turn");

            Asked.Add(asked);
            if (Throws(asked))
                throw new InvalidOperationException("not a provider failure");
            if (Hang(asked))
            {
                Hanging.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return Fail(asked) switch
            {
                Failure.Refused => Message(string.Empty, "refusal"),
                Failure.CutOff => Message("""{"scores":[""", "max_tokens"),
                Failure.BadRequest => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") },
                Failure.TimedOut => throw new TaskCanceledException(),
                _ => Message(
                    JsonSerializer.Serialize(new
                    {
                        scores = asked.Where(n => n != Omit && !LeavesOut(n) && !ScoreNothing)
                            .Select(n => new { name = AnswerAs(n), score = ScoreOf(n) ?? Score(n), reason = "r" })
                            .Prepend(new
                            {
                                name = ListedBefore?.Name ?? string.Empty,
                                score = ListedBefore?.Score ?? 0,
                                reason = "r",
                            }),
                    }),
                    StopReason),
            };
        }

        // Renamed cards get their own score, so that one card's answer cannot pass for another's.
        private static int Score(string name) =>
            name.Contains(" // ", StringComparison.Ordinal) ? 10 + int.Parse(name.AsSpan(4, 2), CultureInfo.InvariantCulture) : 70;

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

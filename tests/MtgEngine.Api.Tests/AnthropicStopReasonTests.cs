using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Services;
using Polly.Timeout;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A response that ends early says so in the log, whichever way it ended.
/// </summary>
/// <remarks>
/// A truncated answer and a refused one both arrive as a 200. Every caller asks for JSON, a
/// missing or partial object deserialises to nothing, and the feature then reports that the
/// model found nothing. The 5.5 models add <c>refusal</c> as a stop reason, so it has to be
/// named at the client the same way truncation already is.
/// </remarks>
public sealed class AnthropicStopReasonTests
{
    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK, string? retryBody = null)
        : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string SentBody => Requests[^1];

        public TrackedContent? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            Sent = new TrackedContent(Requests.Count == 1 ? body : retryBody ?? body);
            return new HttpResponseMessage(status) { Content = Sent };
        }
    }

    /// <summary>A response body that records whether the client released it.</summary>
    private sealed class TrackedContent(string body) : StringContent(body, Encoding.UTF8, "application/json")
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://example.invalid/"),
                Timeout = Timeout.InfiniteTimeSpan,
            };
    }

    private sealed class ListLogger : ILogger<AnthropicClient>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));

        public IEnumerable<string> Warnings =>
            Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message);
    }

    private static (AnthropicClient Client, ListLogger Log, StubHandler Http) Client(
        string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        var http = new StubHandler(body, status);
        var log = new ListLogger();
        return (Client(http, log), log, http);
    }

    private static AnthropicClient Client(HttpMessageHandler http, ILogger<AnthropicClient> log, TimeProvider? clock = null) =>
        Client(new Factory(http), log, clock);

    private static AnthropicClient Client(IHttpClientFactory factory, ILogger<AnthropicClient> log, TimeProvider? clock)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key" })
            .Build();
        // Resolve the clock through DI so the regression tests also run against the old constructor.
        using var services = new ServiceCollection().AddSingleton(clock ?? TimeProvider.System).BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<AnthropicClient>(services, factory, config, log);
    }

    internal static AnthropicClient Answer(string body, string? second = null) =>
        Client(new StubHandler(body, retryBody: second), new ListLogger(), new ManualClock());

    internal static AnthropicClient OverloadedAfter(string? first)
    {
        var next = first;
        var http = new Provider(() =>
        {
            var reply = next;
            next = null;
            return new HttpResponseMessage(reply is null ? (HttpStatusCode)529 : HttpStatusCode.OK)
            {
                Content = new TrackedContent(reply ?? BusyBody),
            };
        });
        return Client(http, new ListLogger(), new ManualClock());
    }

    internal static string StreamAnswer(string text, string reason = "end_turn") =>
        "data: " + JsonSerializer.Serialize(new
        {
            type = "content_block_delta",
            delta = new { type = "text_delta", text },
        }) + "\n\n" + $$$"""data: {"type":"message_delta","delta":{"stop_reason":"{{{reason}}}"}}""" + "\n\n" + Stop;

    private static AnthropicRequest Request() =>
        new(TestModels.Ids().Synergy, MaxTokens: 2048, Messages: [new { role = "user", content = "hi" }])
        {
            Effort = "low",
            Operation = "probe",
        };

    private sealed class Provider(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond());
    }

    private const string FirstDelta =
        "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"first\"}}\n\n";
    private const string Stop = "data: {\"type\":\"message_stop\"}\n\n";
    private const string Ping = "data: {\"type\":\"ping\"}\n\n";
    private const string BusyBody =
        """{"type":"error","error":{"type":"overloaded_error","message":"private upstream echo"}}""";
    private const string Busy = "data: " + BusyBody + "\n\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overload_before_visible_text_replays_the_request_and_keeps_only_the_finished_attempt(bool progress)
    {
        const string start = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":99,"cache_read_input_tokens":71}}}
            data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"abc"}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":""}}
            """;
        const string finish = """
            data: {"type":"message_start","message":{"usage":{"input_tokens":4}}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"final answer"}}
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}
            """;
        var clock = new ManualClock();
        var log = new ListLogger();
        using var http = new StubHandler(start + "\n\n" + Ping + (progress ? "" : FirstDelta) + Busy, retryBody: finish);
        IAnthropicClient client = Client(http, log, clock);
        var seen = new List<string>();
        var thinking = new List<int>();
        var call = progress
            ? client.StreamTextAsync(Request(), text =>
            {
                seen.Add(text);
                return Task.CompletedTask;
            }, count =>
            {
                thinking.Add(count);
                return Task.CompletedTask;
            })
            : client.StreamTextAsync(Request(), CancellationToken.None);

        Assert.False(call.IsCompleted);
        Assert.True(http.Sent!.Disposed);
        clock.Advance(TimeSpan.FromMilliseconds(2500));
        var answer = await call.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("final answer", AnthropicResponse.ExtractText(answer));
        Assert.Equal(progress ? new[] { "final answer" } : Array.Empty<string>(), seen);
        Assert.Equal(progress ? new[] { 3 } : Array.Empty<int>(), thinking);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(http.Requests[0], http.Requests[1]);
        using var sent = JsonDocument.Parse(http.SentBody);
        Assert.True(JsonElement.DeepEquals(sent.RootElement, JsonSerializer.SerializeToElement(new
        {
            model = "fake-synergy",
            max_tokens = 2048,
            messages = new[] { new { role = "user", content = "hi" } },
            output_config = new { effort = "low" },
            stream = true,
        })));
        using var doc = JsonDocument.Parse(answer);
        var usage = doc.RootElement.GetProperty("usage");
        Assert.Equal(4, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(7, usage.GetProperty("output_tokens").GetInt32());
        Assert.False(usage.TryGetProperty("cache_read_input_tokens", out _));
        Assert.Equal("probe tokens: cache_read=0 cache_write=0 uncached_input=4 output=7",
            Assert.Single(log.Entries, e => e.Message.Contains("tokens:", StringComparison.Ordinal)).Message);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains("private upstream echo", StringComparison.Ordinal)
            || e.Message.Contains("final answer", StringComparison.Ordinal)
            || e.Message.Contains("\"hi\"", StringComparison.Ordinal));
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task Whitespace_delivered_to_a_callback_prevents_overload_replay()
    {
        var clock = new ManualClock();
        using var http = new StubHandler(FirstDelta.Replace("first", "  ", StringComparison.Ordinal) + Busy);
        var client = Client(http, new ListLogger(), clock);
        var seen = new List<string>();
        var call = client.StreamTextAsync(Request(), text =>
        {
            seen.Add(text);
            return Task.CompletedTask;
        });

        Assert.True(call.IsCompleted);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => call);
        Assert.Equal(BusyBody, failure.UpstreamBody);
        Assert.Equal(["  "], seen);
        Assert.Single(http.Requests);
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(8, 3)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task Repeated_overload_waits_for_each_backoff_then_returns_502(int? cap, int retries)
    {
        var clock = new ManualClock();
        using var http = new StubHandler(Busy);
        IAnthropicClient client = Client(http, new ListLogger(), clock);
        var call = client.StreamTextAsync(Request() with { MaxRetries = cap }, CancellationToken.None);
        int[] delays = [2000, 4000, 8000];
        for (int i = 0; i < retries; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(delays[i] - 1));
            Assert.False(call.IsCompleted);
            Assert.Equal(i + 1, http.Requests.Count);
            clock.Advance(TimeSpan.FromMilliseconds(500));
        }

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(retries + 1, http.Requests.Count);
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Equal(BusyBody, failure.UpstreamBody);
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_529_and_a_stream_overload_share_one_retry_allowance(bool headersFirst)
    {
        int calls = 0;
        using var http = new Provider(() =>
        {
            calls++;
            bool send529 = calls == 1 ? headersFirst : !headersFirst;
            if (send529)
            {
                var response = new HttpResponseMessage((HttpStatusCode)529);
                response.Headers.RetryAfter = new(TimeSpan.Zero);
                response.Content = new StringContent("private upstream echo");
                return response;
            }
            return new HttpResponseMessage { Content = new StringContent(Busy) };
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("AnthropicApi", c => c.BaseAddress = new Uri("https://example.invalid/"))
            .ConfigurePrimaryHttpMessageHandler(() => http)
            .AddAnthropicResilience();
        using var container = services.BuildServiceProvider();
        var clock = new ManualClock();
        IAnthropicClient client = Client(container.GetRequiredService<IHttpClientFactory>(), new ListLogger(), clock);
        var call = client.StreamTextAsync(Request() with { MaxRetries = 1 }, CancellationToken.None);
        if (!headersFirst)
            clock.Advance(TimeSpan.FromMilliseconds(2500));
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(headersFirst ? HttpStatusCode.OK : (HttpStatusCode)529, failure.UpstreamStatus);
        Assert.Equal(headersFirst ? BusyBody : "private upstream echo", failure.UpstreamBody);
        Assert.Equal(2, calls);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task A_malformed_stream_frame_cannot_be_skipped_to_accept_a_partial_answer()
    {
        var client = Answer(FirstDelta + "data: {broken\n\n" + Stop);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), CancellationToken.None));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Equal("Unreadable stream event.", failure.UpstreamBody);
    }

    [Theory]
    [InlineData("data: {broken\n\n", "Unreadable stream event.")]
    [InlineData("", "Stream ended without a stop signal.")]
    [InlineData(Stop, "Response was not usable JSON.")]
    public async Task The_log_of_an_unusable_answer_names_why(string rest, string reason)
    {
        var client = Answer(FirstDelta + rest);
        using var log = new LogCapture();
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(async () =>
            AnthropicResponse.RequireJson<object>(await client.StreamTextAsync(Request(), CancellationToken.None)));

        await ProblemAsync(log, failure, 502);

        Assert.EndsWith($": 200 {reason}", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"main":[null,42,"Forest Friend"],"side":false,"maybe":null,"other":[]}""")]
    [InlineData("""{"main":{},"substitutes":["Forest Friend",null,["noise"]]}""")]
    [InlineData("""{"main":[false],"substitutes":["Forest Friend"]}""")]
    public async Task A_deck_keeps_usable_names_and_facts_even_when_assessment_is_refused(string text)
    {
        var plan = await AiBuildPlanTests.PlanWithAsync(Answer(StreamAnswer(text), StreamAnswer("{}", "refusal")));

        Assert.Equal("Forest Friend", Assert.Single(plan.Cards).Name);
        Assert.Equal(1, plan.Assessment.Facts.Cards);
        Assert.Empty(plan.Assessment.Verdict);
    }

    [Fact]
    public async Task A_swap_with_a_bad_explanation_still_reaches_preview()
    {
        const string text = """
            {"swaps":[null,4,{"out":null,"in":"Strong Card"},
             {"out":"Weak Card","in":"Strong Card","why":["noise"],"extra":true}]}
            """;
        var preview = await RefinePreviewTests.PreviewWithAsync(Answer(StreamAnswer(text)), Guid.NewGuid());

        var swap = Assert.Single(preview.Swaps);
        Assert.Equal("Weak Card", swap.Out);
        Assert.Equal("Strong Card", swap.In);
        Assert.Empty(swap.Why);
        Assert.Equal(1, preview.RejectedByReason["incomplete-swap"]);
    }

    [Theory]
    [InlineData("{\"main\":[1]}")]
    [InlineData("No usable answer")]
    public async Task An_unreadable_deck_is_a_provider_failure(string text)
    {
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            AiBuildPlanTests.PlanWithAsync(Answer(StreamAnswer(text))));
        Assert.Equal("Build response was not usable JSON.", failure.UpstreamBody);
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
    }

    [Theory]
    [InlineData("{\"swaps\":[", "end_turn")]
    [InlineData("Sorry, I cannot do that.", "end_turn")]
    [InlineData("{\"swaps\":[]}", "max_tokens")]
    [InlineData("{\"swaps\":[]}", "refusal")]
    public async Task An_unusable_refine_answer_is_a_safe_502(string text, string reason)
    {
        var client = Answer(StreamAnswer(text, reason));
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            RefinePreviewTests.PreviewWithAsync(client, Guid.NewGuid()));
        Assert.Equal((502, "AI provider unavailable", "The AI provider could not be reached or returned an error. Please retry."),
            AiExceptionHandler.Describe(failure));
    }

    [Theory]
    [InlineData("""data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":""}}""")]
    [InlineData("""data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"private"}}""")]
    [InlineData("""data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"swaps\":[]}"}}""")]
    public async Task Completed_thinking_only_or_no_changes_keeps_an_empty_preview(string frame)
    {
        var client = Answer(frame + "\n\n" + Stop);
        var preview = await RefinePreviewTests.PreviewWithAsync(client, Guid.NewGuid());
        Assert.Empty(preview.Swaps);
    }

    [Fact]
    public async Task Cancelling_backoff_releases_the_deck_for_the_next_refine_without_advancing_time()
    {
        var clock = new ManualClock();
        using var cancel = new CancellationTokenSource();
        using var http = new StubHandler(Busy, retryBody:
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"swaps\":[]}"}}""" + "\n\n" + Stop);
        var client = Client(http, new ListLogger(), clock);
        var deck = Guid.NewGuid();
        var first = RefinePreviewTests.PreviewWithAsync(client, deck, cancel.Token);
        Assert.False(first.IsCompleted);
        Assert.True(http.Sent!.Disposed);
        var next = RefinePreviewTests.PreviewWithAsync(client, deck);
        Assert.False(next.IsCompleted);
        Assert.Single(http.Requests);
        cancel.Cancel();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cancel.Token, failure.CancellationToken);
        Assert.Empty((await next.WaitAsync(TimeSpan.FromSeconds(5))).Swaps);
        Assert.Equal(2, http.Requests.Count);
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(true, """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"swaps\":["}}""")]
    [InlineData(false, """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":[\"Forest Friend\"]}"}}""")]
    public async Task Eof_without_a_stop_is_a_safe_502_even_for_parseable_text(bool refine, string frame)
    {
        var clock = new ManualClock();
        using var http = new StubHandler(frame + "\n\n" + """data: {"type":"message_delta","delta":{"stop_reason":null}}""");
        using var log = new LogCapture();
        var client = Client(http, log.For<AnthropicClient>(), clock);
        Task call = refine ? RefinePreviewTests.PreviewWithAsync(client, Guid.NewGuid()) : AiBuildPlanTests.PlanWithAsync(client);

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Stream ended without a stop signal.", failure.UpstreamBody);
        var problem = await ProblemAsync(log, failure, 502);
        Assert.Equal("The AI provider could not be reached or returned an error. Please retry.",
            problem.GetProperty("detail").GetString());
        using var sent = JsonDocument.Parse(Assert.Single(http.Requests));
        Assert.Equal(refine ? "fake-refine" : "fake-build", sent.RootElement.GetProperty("model").GetString());
        Assert.Equal(refine ? 12000 : 32000, sent.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(clock.HasTimers);
    }

    private sealed class BrokenStream(Exception failure, CancellationTokenSource? cancel = null)
        : MemoryStream(Encoding.UTF8.GetBytes(FirstDelta))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
                return base.ReadAsync(buffer, cancellationToken);
            cancel?.Cancel();
            throw failure;
        }
    }

    // Each data chunk takes 200 seconds. An explicit empty chunk is EOF. Otherwise the
    // connection stays open after the last chunk until the client cancels the read.
    private sealed class SlowBody(ManualClock clock, params string[] chunks) : MemoryStream
    {
        private readonly TaskCompletionSource<CancellationToken> _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _next;
        public override bool CanSeek => false;
        public Action? OnReadCancelled { get; init; }

        public Task<CancellationToken> WaitForStallAsync() => _stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_next < chunks.Length)
            {
                if (chunks[_next].Length == 0)
                    return 0;
                clock.Advance(TimeSpan.FromSeconds(200));
                cancellationToken.ThrowIfCancellationRequested();
                return Encoding.UTF8.GetBytes(chunks[_next++], buffer.Span);
            }

            _stalled.SetResult(cancellationToken);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            catch (OperationCanceledException)
            {
                OnReadCancelled?.Invoke();
                throw;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_stream_deadline_also_bounds_a_pending_progress_write(bool thinking)
    {
        var clock = new ManualClock();
        const string thought =
            """data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"abc"}}""" + "\n\n";
        using var http = new StubHandler((thinking ? thought : FirstDelta) + Stop);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = Client(http, new ListLogger(), clock).StreamTextAsync(Request(),
            _ => thinking ? Task.CompletedTask : writing.Task,
            _ => thinking ? writing.Task : Task.CompletedTask);
        clock.Advance(TimeSpan.FromSeconds(1199));
        Assert.False(call.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(504, AiExceptionHandler.Describe(failure).Status);
        writing.SetResult();
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task Pings_do_not_extend_the_deadline_across_headers_backoff_and_a_second_stream()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, Ping, Ping, Ping, Ping);
        int calls = 0;
        using var http = new Provider(() =>
        {
            if (++calls == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(197));
                return new HttpResponseMessage { Content = new StringContent(Busy) };
            }
            return new HttpResponseMessage { Content = new StreamContent(input) };
        });
        var call = Client(http, new ListLogger(), clock).StreamTextAsync(Request(), _ => Task.CompletedTask);
        clock.Advance(TimeSpan.FromSeconds(3));
        var stall = input.WaitForStallAsync();
        if (await Task.WhenAny(call, stall) == call)
            await call;
        var pending = await stall;
        clock.Advance(TimeSpan.FromSeconds(199));
        Assert.False(pending.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pending.IsCancellationRequested);
        var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((504, "AI provider timed out", "The AI provider did not respond in time. Please retry."),
            AiExceptionHandler.Describe(failure));
        Assert.Equal(2, calls);
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_second_before_the_deadline_an_answer_succeeds_but_backoff_cannot_overrun_it(bool busy)
    {
        var clock = new ManualClock();
        var start = clock.GetUtcNow();
        using var input = new SlowBody(clock, Ping, Ping, Ping, Ping, busy ? Busy : FirstDelta + Stop, "");
        int calls = 0;
        using var http = new Provider(() =>
        {
            calls++;
            clock.Advance(TimeSpan.FromSeconds(199));
            return new HttpResponseMessage { Content = new StreamContent(input) };
        });
        IAnthropicClient client = Client(http, new ListLogger(), clock);
        var call = client.StreamTextAsync(Request(), CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(1199), clock.GetUtcNow() - start);
        if (busy)
        {
            Assert.False(call.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => call).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(504, AiExceptionHandler.Describe(failure).Status);
        }
        else
        {
            Assert.Equal("first", AnthropicResponse.ExtractText(await call));
        }
        Assert.Equal(1, calls);
        Assert.False(clock.HasTimers);
    }

    // Only a streaming request can receive events. Reject a buffered request even
    // when the caller would otherwise recover from a missing assessment.
    private sealed class PlanProvider(Stream build, Stream? assessment = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = doc.RootElement;
            if (!body.TryGetProperty("stream", out var stream) || !stream.GetBoolean())
                return new HttpResponseMessage(HttpStatusCode.BadRequest);

            var model = body.GetProperty("model").GetString();
            var budget = body.GetProperty("max_tokens").GetInt32();
            return (model, budget) switch
            {
                ("fake-build", 32000) => new HttpResponseMessage { Content = new StreamContent(build) },
                ("fake-assess", 24000) when assessment is not null =>
                    new HttpResponseMessage { Content = new StreamContent(assessment) },
                ("fake-assess", 24000) => new HttpResponseMessage
                {
                    Content = new StringContent("""
                        data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"verdict\":\"Keep it.\"}"}}

                        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":9}}

                        data: {"type":"message_stop"}
                        """ + "\n\n", Encoding.UTF8, "text/event-stream"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest),
            };
        }
    }

    [Fact]
    public async Task A_plain_plan_gets_the_deck_and_verdict_after_ten_minutes_of_empty_thinking_and_pings()
    {
        var clock = new ManualClock();
        var start = clock.GetUtcNow();
        const string thinking = "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"\"}}\n\n";
        using var input = new SlowBody(clock, thinking, "data: {\"type\":\"ping\"}\n\n", thinking + """
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":[\"Forest "}}

            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"Friend\"]}"}}

            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":17}}

            data: {"type":"message_stop"}
            """ + "\n\n", "");
        using var provider = new PlanProvider(input);
        var plan = await AiBuildPlanTests.PlanWithAsync(Client(provider, new ListLogger(), clock));

        Assert.Equal(TimeSpan.FromMinutes(10), clock.GetUtcNow() - start);
        Assert.Equal("Forest Friend", Assert.Single(plan.Cards).Name);
        Assert.Equal("Keep it.", plan.Assessment.Verdict);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task The_assessment_deadline_keeps_the_deck_and_facts_but_discards_the_verdict()
    {
        var clock = new ManualClock();
        var start = clock.GetUtcNow();
        using var build = new MemoryStream(Encoding.UTF8.GetBytes(
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":[\"Forest Friend\"]}"}}""" + "\n\n" + Stop));
        const string verdict =
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"verdict\":\"Keep it.\"}"}}""" + "\n\n";
        using var assessment = new SlowBody(clock, verdict, Ping, Ping, Ping, Ping, Stop, "");
        using var provider = new PlanProvider(build, assessment);

        var plan = await AiBuildPlanTests.PlanWithAsync(Client(provider, new ListLogger(), clock));

        Assert.Equal(TimeSpan.FromMinutes(20), clock.GetUtcNow() - start);
        Assert.Equal("Forest Friend", Assert.Single(plan.Cards).Name);
        Assert.Equal(1, plan.Assessment.Facts.Cards);
        Assert.Empty(plan.Assessment.Verdict);
        Assert.Empty(plan.Assessment.Findings);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task A_plain_plan_returns_a_safe_504_after_five_minutes_of_provider_silence()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, "data: {\"type\":\"ping\"}\n\n");
        using var provider = new PlanProvider(input);
        using var log = new LogCapture();
        var plan = AiBuildPlanTests.PlanWithAsync(Client(provider, log.For<AnthropicClient>(), clock));
        var stall = input.WaitForStallAsync();
        if (await Task.WhenAny(stall, plan) == plan)
            await plan; // Surface a rejected request immediately instead of timing out waiting for a read.
        var pending = await stall;
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.False(pending.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pending.IsCancellationRequested);
        var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => plan).WaitAsync(TimeSpan.FromSeconds(5));
        var problem = await ProblemAsync(log, failure, 504);
        Assert.Equal("AI provider timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The AI provider did not respond in time. Please retry.", problem.GetProperty("detail").GetString());
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(FirstDelta, 299)]
    [InlineData(null, 299)]
    [InlineData("data: ", 99)] // 200 seconds spent receiving part of the same line.
    public async Task Five_minutes_without_a_complete_line_ends_the_stream_with_one_safe_504(string? chunk, int waitSeconds)
    {
        var clock = new ManualClock();
        using var input = chunk is null ? new SlowBody(clock) : new SlowBody(clock, chunk);
        using var provider = new Provider(() => new HttpResponseMessage { Content = new StreamContent(input) });
        using var log = new LogCapture();
        var client = Client(provider, log.For<AnthropicClient>(), clock);
        var http = new DefaultHttpContext();
        using var output = new MemoryStream();
        http.Response.Body = output;
        var stream = new SseStream(log.For<SseStream>(), clock).RunAsync(http.Response,
            emit => client.StreamTextAsync(Request(), text => emit("text", text)),
            "Failed to build the deck.", CancellationToken.None);

        var pending = await input.WaitForStallAsync();
        clock.Advance(TimeSpan.FromSeconds(waitSeconds));
        Assert.False(pending.IsCancellationRequested);
        Assert.False(stream.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pending.IsCancellationRequested);
        await stream.WaitAsync(TimeSpan.FromSeconds(5));

        var frames = Encoding.UTF8.GetString(output.ToArray()).Replace(SseStream.KeepAliveFrame, "", StringComparison.Ordinal);
        Assert.Equal((chunk == FirstDelta ? "event: text\ndata: \"first\"\n\n" : "")
            + "event: error\ndata: {\"status\":504,\"title\":\"AI provider timed out\","
            + "\"detail\":\"The AI provider did not respond in time. Please retry.\"}\n\n", frames);
        Assert.IsType<AiTimeoutException>(Assert.Single(log.Entries, e => e.Level == LogLevel.Error).Exception);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task Pings_and_ignored_lines_each_restart_the_wait_for_text()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, "data: {\"type\":\"ping\"}\n", "data: {\"type\":\"ping\"}\n",
            "\n", "event: content_block_delta\n", FirstDelta + Stop, "");
        using var provider = new Provider(() => new HttpResponseMessage { Content = new StreamContent(input) });
        var client = Client(provider, new ListLogger(), clock);
        var seen = new List<string>();
        var answer = await client.StreamTextAsync(Request(), text =>
        {
            seen.Add(text);
            return Task.CompletedTask;
        });

        Assert.Equal(["first"], seen);
        Assert.Equal("first", AnthropicResponse.ExtractText(answer));
        Assert.False(clock.HasTimers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancellation_during_silence_wins_even_as_the_idle_read_is_cancelled(bool atLimit)
    {
        var clock = new ManualClock();
        using var cancel = new CancellationTokenSource();
        using var input = new SlowBody(clock) { OnReadCancelled = atLimit ? cancel.Cancel : null };
        using var provider = new Provider(() => new HttpResponseMessage { Content = new StreamContent(input) });
        var client = Client(provider, new ListLogger(), clock);
        var read = client.StreamTextAsync(Request(), _ => Task.CompletedTask, ct: cancel.Token);
        var pending = await input.WaitForStallAsync();
        Assert.False(read.IsCompleted);
        if (atLimit)
            clock.Advance(TimeSpan.FromSeconds(300));
        else
            cancel.Cancel();

        Assert.True(pending.IsCancellationRequested);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(cancel.Token, failure.CancellationToken);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task A_stalled_buffered_call_inside_the_deck_lock_releases_it_and_returns_a_safe_504()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, "{");
        using var provider = new Provider(() => new HttpResponseMessage { Content = new StreamContent(input) });
        using var log = new LogCapture();
        var client = Client(provider, log.For<AnthropicClient>(), clock);
        var deck = Guid.NewGuid();
        var build = AiBuildService.WithDeckLockAsync(deck, () => client.SendAsync(Request()), CancellationToken.None);
        var pending = await input.WaitForStallAsync();
        var next = AiBuildService.WithDeckLockAsync(deck, () => Task.FromResult("reacquired"), CancellationToken.None);
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.False(pending.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pending.IsCancellationRequested);
        var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => build).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("reacquired", await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(clock.HasTimers);

        var problem = await ProblemAsync(log, failure, 504);
        Assert.Equal(504, problem.GetProperty("status").GetInt32());
        Assert.Equal("AI provider timed out", problem.GetProperty("title").GetString());
        Assert.Equal("The AI provider did not respond in time. Please retry.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_buffered_body_can_take_longer_than_the_idle_limit_while_bytes_arrive()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, "{\r\n", "\"content\":", "[]}", "");
        using var provider = new Provider(() => new HttpResponseMessage { Content = new StreamContent(input) });
        var client = Client(provider, new ListLogger(), clock);
        Assert.Equal("{\r\n\"content\":[]}", await client.SendAsync(Request()));
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task A_stalled_error_body_on_the_streaming_path_also_times_out()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock);
        using var provider = new Provider(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StreamContent(input),
        });
        var client = Client(provider, new ListLogger(), clock);
        var read = client.StreamTextAsync(Request(), _ => Task.CompletedTask);
        var pending = await input.WaitForStallAsync();
        clock.Advance(TimeSpan.FromSeconds(300));
        Assert.True(pending.IsCancellationRequested);
        await Assert.ThrowsAsync<AiTimeoutException>(() => read).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_io_failure_writing_text_to_the_caller_escapes_unchanged()
    {
        var (client, _, _) = Client(FirstDelta);
        var cause = new IOException("client left");
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            client.StreamTextAsync(Request(), _ => throw cause));
        Assert.Same(cause, failure);
    }

    private static void AssertOutage(JsonElement error, LogCapture log, Exception cause)
    {
        Assert.Equal(502, error.GetProperty("status").GetInt32());
        Assert.Equal("AI provider unavailable", error.GetProperty("title").GetString());
        Assert.Equal("The AI provider could not be reached or returned an error. Please retry.",
            error.GetProperty("detail").GetString());
        Assert.DoesNotContain(cause.Message, error.GetRawText(), StringComparison.Ordinal);
        var entry = Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
        var logged = Assert.IsType<AiUpstreamException>(entry.Exception);
        Assert.Same(cause, logged.InnerException);
        Assert.Equal(0, (int)logged.UpstreamStatus);
        Assert.Empty(logged.UpstreamBody);
    }

    [Fact]
    public async Task A_buffered_connection_failure_returns_a_safe_502_and_logs_the_cause()
    {
        var cause = new HttpRequestException("private host refused");
        using var provider = new Provider(() => throw cause);
        using var log = new LogCapture();
        var client = Client(provider, log.For<AnthropicClient>());
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));

        AssertOutage(await ProblemAsync(log, failure, 502), log, cause);
    }

    private static async Task<JsonElement> ProblemAsync(LogCapture log, Exception failure, int expectedStatus)
    {
        using var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        http.Response.Body = body;
        var handler = new AiExceptionHandler(
            log.For<AiExceptionHandler>(), services.GetRequiredService<IProblemDetailsService>());
        Assert.True(await handler.TryHandleAsync(http, failure, CancellationToken.None));
        Assert.Equal(expectedStatus, http.Response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(body.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_broken_connection_ends_the_stream_with_a_safe_502_and_logs_the_cause(bool midStream, bool io)
    {
        Exception cause = io ? new IOException("private reset") : new HttpRequestException("private host");
        using var provider = new Provider(() => midStream
            ? new HttpResponseMessage { Content = new StreamContent(new BrokenStream(cause)) }
            : throw cause);
        using var log = new LogCapture();
        var client = Client(provider, log.For<AnthropicClient>());
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;
        var seen = new List<string>();
        await new SseStream(log.For<SseStream>(), TimeProvider.System).RunAsync(http.Response,
            _ => client.StreamTextAsync(Request(), delta =>
            {
                seen.Add(delta);
                return Task.CompletedTask;
            }), "Failed to build the deck.", CancellationToken.None);

        Assert.Equal(midStream ? new[] { "first" } : Array.Empty<string>(), seen);
        var frame = Encoding.UTF8.GetString(body.ToArray());
        const string prefix = "event: error\ndata: ";
        Assert.StartsWith(prefix, frame, StringComparison.Ordinal);
        using var error = JsonDocument.Parse(frame[prefix.Length..]);
        AssertOutage(error.RootElement, log, cause);
    }

    [Fact]
    public async Task A_read_broken_by_caller_cancellation_stays_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        using var provider = new Provider(() => new HttpResponseMessage
        {
            Content = new StreamContent(new BrokenStream(new IOException("aborted"), cancel)),
        });
        var client = Client(provider, new ListLogger());
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.StreamTextAsync(Request(), _ => Task.CompletedTask, ct: cancel.Token));
        Assert.Equal(cancel.Token, failure.CancellationToken);
    }

    [Theory]
    [InlineData(typeof(TimeoutRejectedException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task A_provider_timeout_names_the_AI_provider(Type timeout)
    {
        using var provider = new Provider(() => throw (Exception)Activator.CreateInstance(timeout)!);
        var client = Client(provider, new ListLogger());

        var failure = await Assert.ThrowsAsync<AiTimeoutException>(() => client.SendAsync(Request()));

        Assert.IsType(timeout, failure.InnerException);
        Assert.Equal((504, "AI provider timed out", "The AI provider did not respond in time. Please retry."),
            AiExceptionHandler.Describe(failure));
    }

    [Theory]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(TimeoutRejectedException))] // the pipeline times out as the caller leaves
    public async Task A_caller_who_leaves_during_an_AI_call_is_not_an_AI_timeout(Type thrown)
    {
        using var cancel = new CancellationTokenSource();
        using var provider = new Provider(() =>
        {
            cancel.Cancel();
            throw (Exception)Activator.CreateInstance(thrown)!;
        });
        var client = Client(provider, new ListLogger());

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(Request(), cancel.Token));

        Assert.Equal(cancel.Token, failure.CancellationToken);
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(TimeoutRejectedException))]
    public void A_timeout_outside_an_AI_call_does_not_name_the_AI_provider(Type timeout) =>
        Assert.Equal((504, "Request timed out", "The server took too long. Try again in a moment."),
            AiExceptionHandler.Describe((Exception)Activator.CreateInstance(timeout)!));

    [Fact]
    public async Task A_buffered_refusal_fails_and_warns_with_its_category()
    {
        var (client, log, _) = Client(
            """{"content":[],"stop_reason":"refusal","stop_details":{"category":"cyber"}}""");

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);

        var warning = Assert.Single(log.Warnings);
        Assert.Contains("refus", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("probe", warning, StringComparison.Ordinal);
        Assert.Contains("cyber", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":{"category":"cyber"}},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":null},"stop_details":{"category":"cyber"},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":{}},"stop_details":{"category":"cyber"},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    public async Task A_streamed_refusal_fails_and_warns_with_its_category(string frame)
    {
        var sse = string.Join("\n",
            """data: {"type":"message_start","message":{}}""",
            "",
            "data: " + frame,
            "");
        var (client, log, _) = Client(sse);

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), _ => Task.CompletedTask));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Contains((LogLevel.Information, "probe tokens: cache_read=0 cache_write=0 uncached_input=0 output=3"), log.Entries);
        Assert.Equal("Anthropic probe was refused (category cyber). There is no answer to use.", Assert.Single(log.Warnings));
    }

    [Fact]
    public async Task A_stream_keeps_input_and_cache_counts_and_uses_the_last_cumulative_output_count()
    {
        var (client, log, _) = Client("""
            data: {"type":"message_start","message":{"usage":{"input_tokens":13,"cache_read_input_tokens":37,"cache_creation_input_tokens":29,"output_tokens":1,"service_tier":"standard"}}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{}"}}
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":53}}
            data: {"type":"message_stop"}
            """);

        var answer = await client.StreamTextAsync(Request(), _ => Task.CompletedTask);
        using var doc = JsonDocument.Parse(answer);
        var usage = doc.RootElement.GetProperty("usage");
        Assert.Equal(13, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(37, usage.GetProperty("cache_read_input_tokens").GetInt32());
        Assert.Equal(29, usage.GetProperty("cache_creation_input_tokens").GetInt32());
        Assert.Equal(53, usage.GetProperty("output_tokens").GetInt32());
        Assert.Equal("end_turn", doc.RootElement.GetProperty("stop_reason").GetString());
        Assert.Empty(log.Warnings);
        Assert.Contains((LogLevel.Information, "probe tokens: cache_read=37 cache_write=29 uncached_input=13 output=53"), log.Entries);

        var (buffered, bufferedLog, _) = Client("""
            {"content":[{"type":"text","text":"{}"}],"stop_reason":"end_turn",
             "usage":{"input_tokens":13,"cache_read_input_tokens":37,"cache_creation_input_tokens":29,"output_tokens":53}}
            """);
        Assert.Equal(AnthropicResponse.ExtractText(await buffered.SendAsync(Request())), AnthropicResponse.ExtractText(answer));
        Assert.Contains((LogLevel.Information, "probe tokens: cache_read=37 cache_write=29 uncached_input=13 output=53"), bufferedLog.Entries);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("model_context_window_exceeded")]
    public async Task A_cut_stream_rejects_the_fragment_and_warns_with_the_actual_counts(string reason)
    {
        var (client, log, _) = Client($$$$"""
            data: {"type":"message_start","message":{"usage":{"input_tokens":11,"output_tokens":1}}}
            data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"abc"}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":["}}
            data: {"type":"message_delta","delta":{"stop_reason":"{{{{reason}}}}"},"usage":{"output_tokens":2047}}
            """);

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), _ => Task.CompletedTask));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Equal($"Anthropic probe truncated at {reason}: 2047 output tokens (budget 2048), 9 chars of text, 3 chars of thinking",
            Assert.Single(log.Warnings));
        Assert.Contains((LogLevel.Information, "probe tokens: cache_read=0 cache_write=0 uncached_input=11 output=2047"), log.Entries);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("model_context_window_exceeded")]
    public async Task A_buffered_cut_rejects_even_complete_JSON(string reason)
    {
        var (client, log, _) = Client($$"""
            {"content":[{"type":"text","text":"{}"}],"stop_reason":"{{reason}}"}
            """);

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Equal($"Anthropic probe truncated at {reason} (budget 2048, effort low). The answer is incomplete.",
            Assert.Single(log.Warnings));
    }

    [Fact]
    public async Task A_normal_end_turn_logs_no_warning()
    {
        var (client, log, _) = Client(
            """{"content":[{"type":"text","text":"{}"}],"stop_reason":"end_turn"}""");

        await client.SendAsync(Request());

        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task What_goes_on_the_wire_has_no_temperature()
    {
        var (client, _, http) = Client("""{"content":[],"stop_reason":"end_turn"}""");

        await client.SendAsync(Request());

        Assert.NotNull(http.SentBody);
        Assert.DoesNotContain("temperature", http.SentBody!, StringComparison.Ordinal);
        Assert.Contains("\"fake-synergy\"", http.SentBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_new_text_reaches_the_callback_and_the_final_envelope_contains_the_whole_answer()
    {
        var (client, log, _) = Client("""
            data: {}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"ma"}}
            data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"private"}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"in\":[\"Sol Ring\""}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":",\"Arcane Signet\"]}"}}
            data: {"type":"message_stop"}
            """);
        var seen = new List<string>();
        var result = await client.StreamTextAsync(Request(), delta =>
        {
            seen.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["{\"ma", "in\":[\"Sol Ring\"", ",\"Arcane Signet\"]}"], seen);
        Assert.Equal("""{"main":["Sol Ring","Arcane Signet"]}""", AnthropicResponse.ExtractText(result));
        Assert.Contains("stop=(none), 0 output tokens", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stream_that_ends_in_an_error_frame_throws_instead_of_returning_the_partial_answer()
    {
        // Issue #75: the provider can fail after its 200. The text before the failure is half
        // a deck, and returning it reported a broken build as a finished one.
        var sse = string.Join("\n",
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":[\"Sol Ring\""}}""",
            "",
            "event: error",
            """data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""",
            "",
            """data: {"type":"content_block_delta","delta":{"type":"text_delta","text":",\"Arcane Signet\"]}"}}""",
            "");
        var clock = new ManualClock();
        using var http = new StubHandler(sse);
        var client = Client(http, new ListLogger(), clock);
        var seen = new List<string>();

        var call = client.StreamTextAsync(Request(), delta =>
        {
            seen.Add(delta);
            return Task.CompletedTask;
        });

        Assert.True(call.IsCompleted);
        var thrown = await Assert.ThrowsAsync<AiUpstreamException>(() => call);
        Assert.Equal(502, AiExceptionHandler.Describe(thrown).Status);
        Assert.Single(http.Requests);
        Assert.Contains("overloaded_error", thrown.UpstreamBody, StringComparison.Ordinal);
        // It stopped at the error frame: nothing after it was read as part of the answer.
        Assert.Equal(["{\"main\":[\"Sol Ring\""], seen);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"type":"api_error","message":"overloaded_error"}}""")]
    [InlineData("""{"type":"error","error":{"type":42}}""")]
    [InlineData("""{"type":"error","error":null}""")]
    [InlineData("""{"type":"error"}""")]
    public async Task Other_stream_errors_fail_immediately_and_preserve_the_error_frame(string frame)
    {
        var clock = new ManualClock();
        using var http = new StubHandler("data: " + frame + "\n\n" + Stop);
        IAnthropicClient client = Client(http, new ListLogger(), clock);
        var call = client.StreamTextAsync(Request(), CancellationToken.None);
        Assert.True(call.IsCompleted);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => call);
        Assert.Equal(frame, failure.UpstreamBody);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request_error", "Unknown model")]
    [InlineData(HttpStatusCode.OK, "api_error", "Generation failed")]
    [InlineData(HttpStatusCode.OK, "rate_limit_error", "Slow down")]
    [InlineData(HttpStatusCode.OK, "overloaded_error", "Busy")]
    public async Task Stream_failures_log_the_provider_error_but_return_a_fixed_502_detail(
        HttpStatusCode status, string type, string message)
    {
        var body = JsonSerializer.Serialize(new
        {
            type = "error",
            request_id = "req_probe",
            error = new { type, message = message + new string('x', 2000) },
        });
        var reply = status == HttpStatusCode.OK ? FirstDelta + "event: error\ndata: " + body + "\n\n" : body;
        var (client, log, _) = Client(reply, status);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), _ => Task.CompletedTask));

        var level = type == "rate_limit_error" ? LogLevel.Warning : LogLevel.Error;
        // A stream error arrives under a 200, so its own type stands where the status would.
        var label = status == HttpStatusCode.OK ? type : status.ToString();
        var expected = $"Anthropic probe {label}: {type}: {message.PadRight(2000, 'x')}...";
        Assert.Equal((level, expected), Assert.Single(log.Entries));
        using var handlerLog = new LogCapture();
        var problem = await ProblemAsync(handlerLog, failure, 502);
        Assert.Empty(handlerLog.Entries);
        Assert.Equal("The AI provider could not be reached or returned an error. Please retry.",
            problem.GetProperty("detail").GetString());
        Assert.DoesNotContain("req_probe", problem.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(type, problem.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(message, problem.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("api_error", "test-key", "api_error: [redacted]")]
    [InlineData("test-key", "hi", "[redacted]: hi")]
    [InlineData("api_error", "test\\u002dkey", "api_error: [redacted]")]
    [InlineData("api_error", "Invalid input: hi", "api_error: Invalid input: hi")]
    public async Task Provider_fields_may_quote_input_but_never_the_key(string type, string message, string expected)
    {
        var (client, log, _) = Client($$$"""
            data: {"type":"error","error":{"type":"{{{type}}}","message":"{{{message}}}","other":"private"}}
            """);

        await Assert.ThrowsAsync<AiUpstreamException>(() => client.StreamTextAsync(Request(), CancellationToken.None));
        // The type also labels the line, so the key is redacted there too.
        var label = type == "test-key" ? "[redacted]" : type;
        Assert.Equal((LogLevel.Error, $"Anthropic probe {label}: {expected}"), Assert.Single(log.Entries));
    }

    [Theory]
    [InlineData("<html>private input</html>")]
    [InlineData("""{"other":"private input"}""")]
    [InlineData("""{"error":{"message":["private input"],"type":42}}""")]
    [InlineData("""{"error":"private input"}""")]
    [InlineData("[]")]
    public async Task Other_error_bodies_log_only_length_and_content_type(string body)
    {
        var (client, log, _) = Client(body, HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));

        Assert.Equal((LogLevel.Error, $"Anthropic probe BadGateway: {body.Length} chars (application/json)"),
            Assert.Single(log.Entries));
    }

    [Theory]
    [InlineData("""{"error":{"type":"invalid_request_error","extra":"private"}}""", "invalid_request_error")]
    [InlineData("""{"error":{"message":"denied","type":false}}""", "denied")]
    [InlineData("private", "7 chars")]
    public async Task A_missing_content_type_or_error_field_does_not_expose_other_fields(string body, string expected)
    {
        using var provider = new Provider(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)),
        });
        var log = new ListLogger();
        var client = Client(provider, log);

        await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));

        Assert.Equal((LogLevel.Error, $"Anthropic probe BadRequest: {expected}"), Assert.Single(log.Entries));
    }

    [Theory]
    [InlineData(2000, "")]
    [InlineData(2001, "...")]
    public async Task A_buffered_provider_error_logs_at_most_2000_characters_once(int length, string suffix)
    {
        var body = JsonSerializer.Serialize(new { error = new { type = "busy", message = new string('x', length) } });
        var (client, log, _) = Client(body, HttpStatusCode.TooManyRequests);
        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));
        using var handlerLog = new LogCapture();
        await ProblemAsync(handlerLog, failure, 502);

        Assert.Equal((LogLevel.Warning, "Anthropic probe TooManyRequests: busy: " + new string('x', 2000) + suffix),
            Assert.Single(log.Entries));
        Assert.Empty(handlerLog.Entries);
    }

    [Fact]
    public async Task Any_other_failed_status_is_an_error()
    {
        var (client, log, _) = Client("""{"type":"error","error":{"type":"api_error"}}""", HttpStatusCode.InternalServerError);

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), _ => Task.CompletedTask));

        Assert.Equal(HttpStatusCode.InternalServerError, failure.UpstreamStatus);
        Assert.Equal(502, AiExceptionHandler.Describe(failure).Status);
        Assert.Equal(LogLevel.Error, Assert.Single(log.Entries).Level);
    }

    [Fact]
    public async Task A_buffered_call_releases_its_response()
    {
        var (client, _, http) = Client("""{"content":[],"stop_reason":"end_turn"}""");

        await client.SendAsync(Request());

        Assert.True(http.Sent!.Disposed);
    }
}

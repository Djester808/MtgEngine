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
    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? SentBody { get; private set; }

        public TrackedContent? Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Sent = new TrackedContent(body);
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

    private static AnthropicClient Client(HttpMessageHandler http, ILogger<AnthropicClient> log, TimeProvider? clock = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key" })
            .Build();
        // Resolve the clock through DI so the regression tests also run against the old constructor.
        using var services = new ServiceCollection().AddSingleton(clock ?? TimeProvider.System).BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<AnthropicClient>(services, new Factory(http), config, log);
    }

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

    // Only a streaming request can receive events. Reject a buffered request even
    // when the caller would otherwise recover from a missing assessment.
    private sealed class PlanProvider(Stream build) : HttpMessageHandler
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
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => plan).WaitAsync(TimeSpan.FromSeconds(5));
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
        Assert.IsType<TimeoutException>(Assert.Single(log.Entries, e => e.Level == LogLevel.Error).Exception);
        Assert.False(clock.HasTimers);
    }

    [Fact]
    public async Task Pings_and_ignored_lines_each_restart_the_wait_for_text()
    {
        var clock = new ManualClock();
        using var input = new SlowBody(clock, "data: {\"type\":\"ping\"}\n", "data: {\"type\":\"ping\"}\n",
            "\n", "event: content_block_delta\n", FirstDelta, "");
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
    public async Task A_stalled_buffered_build_releases_the_deck_lock_and_returns_a_safe_504()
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
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => build).WaitAsync(TimeSpan.FromSeconds(5));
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
        await Assert.ThrowsAsync<TimeoutException>(() => read).WaitAsync(TimeSpan.FromSeconds(5));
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

    [Fact]
    public async Task A_provider_timeout_still_maps_to_504()
    {
        using var provider = new Provider(() => throw new TimeoutRejectedException());
        var client = Client(provider, new ListLogger());
        var failure = await Assert.ThrowsAsync<TimeoutRejectedException>(() => client.SendAsync(Request()));
        Assert.Equal((504, "AI provider timed out", "The AI provider did not respond in time. Please retry."),
            AiExceptionHandler.Describe(failure));
    }

    [Fact]
    public async Task A_buffered_refusal_is_logged_as_a_warning_with_its_category()
    {
        var (client, log, _) = Client(
            """{"content":[],"stop_reason":"refusal","stop_details":{"category":"cyber"}}""");

        await client.SendAsync(Request());

        var warning = Assert.Single(log.Warnings);
        Assert.Contains("refus", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("probe", warning, StringComparison.Ordinal);
        Assert.Contains("cyber", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":{"category":"cyber"}},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":null},"stop_details":{"category":"cyber"},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    [InlineData("""{"delta":{"stop_reason":"refusal","stop_details":{}},"stop_details":{"category":"cyber"},"usage":{"output_tokens":3},"type":"message_delta"}""")]
    public async Task A_streamed_refusal_is_logged_as_a_warning(string frame)
    {
        var sse = string.Join("\n",
            """data: {"type":"message_start","message":{}}""",
            "",
            "data: " + frame,
            "");
        var (client, log, _) = Client(sse);

        var answer = await client.StreamTextAsync(Request(), _ => Task.CompletedTask);

        Assert.Empty(AnthropicResponse.ExtractText(answer));
        using var doc = JsonDocument.Parse(answer);
        Assert.Equal("refusal", doc.RootElement.GetProperty("stop_reason").GetString());
        Assert.Equal("cyber", doc.RootElement.GetProperty("stop_details").GetProperty("category").GetString());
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

    [Fact]
    public async Task A_stream_cut_off_at_max_tokens_keeps_the_fragment_and_warns_with_the_actual_counts()
    {
        var (client, log, _) = Client("""
            data: {"type":"message_start","message":{"usage":{"input_tokens":11,"output_tokens":1}}}
            data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"abc"}}
            data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"{\"main\":["}}
            data: {"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":2047}}
            """);

        var answer = await client.StreamTextAsync(Request(), _ => Task.CompletedTask);
        Assert.Equal("{\"main\":[", AnthropicResponse.ExtractText(answer));
        using var doc = JsonDocument.Parse(answer);
        Assert.Equal("max_tokens", doc.RootElement.GetProperty("stop_reason").GetString());
        Assert.Equal("Anthropic probe truncated at max_tokens: 2047 output tokens (budget 2048), 9 chars of text, 3 chars of thinking",
            Assert.Single(log.Warnings));
        Assert.Contains((LogLevel.Information, "probe tokens: cache_read=0 cache_write=0 uncached_input=11 output=2047"), log.Entries);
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
        var (client, _, _) = Client(sse);
        var seen = new List<string>();

        var thrown = await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), delta =>
            {
                seen.Add(delta);
                return Task.CompletedTask;
            }));

        Assert.Contains("overloaded_error", thrown.UpstreamBody, StringComparison.Ordinal);
        // It stopped at the error frame: nothing after it was read as part of the answer.
        Assert.Equal(["{\"main\":[\"Sol Ring\""], seen);
    }

    [Fact]
    public async Task A_rate_limited_call_is_a_warning_not_an_error()
    {
        var (client, log, _) = Client("""{"type":"error","error":{"type":"rate_limit_error"}}""", HttpStatusCode.TooManyRequests);

        await Assert.ThrowsAsync<AiUpstreamException>(() => client.SendAsync(Request()));

        var line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("TooManyRequests", line.Message, StringComparison.Ordinal);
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

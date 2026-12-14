using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Issue #75: a streamed AI call reports its failure as a typed <c>error</c> event with a safe
/// detail, logs the real cause, keeps a quiet connection alive, and treats a client that
/// leaves as nothing to log.
/// </summary>
/// <remarks>
/// Driven through the real <see cref="SseStream"/> with a manual clock, so three minutes of
/// silence pass in <see cref="ManualClock.Advance"/> rather than in wall time.
/// </remarks>
public sealed class SseStreamTests : IDisposable
{
    private const string Failure = "Failed to build the deck.";
    private const string UpstreamSecret = "upstream-said-something-private";

    private readonly ManualClock _clock = new();
    private readonly RecordingLogger _log = new();
    private readonly DefaultHttpContext _http = new();
    private readonly RecordingBody _body;

    public SseStreamTests()
    {
        _body = new RecordingBody(_clock);
        _http.Response.Body = _body;
        _http.Request.Path = "/api/decks/plan/stream";
    }

    private Task Run(Func<SuggestionEmit, Task<object>> run, CancellationToken ct = default) =>
        new SseStream(_log, _clock).RunAsync(_http.Response, run, Failure, ct);

    [Fact]
    public async Task An_upstream_failure_mid_stream_ends_with_a_typed_error_event_that_leaks_no_upstream_detail()
    {
        await Run(async emit =>
        {
            await emit("stage", new { label = "Choosing cards", step = 2 });
            throw new AiUpstreamException("Anthropic", HttpStatusCode.OK,
                $$$"""{"type":"error","error":{"type":"overloaded_error","message":"{{{UpstreamSecret}}}"}}""");
        });

        var events = _body.Events();
        Assert.Equal(["stage", "error"], events.Select(e => e.Event));
        var error = events[1].Data;
        Assert.Equal(502, error.GetProperty("status").GetInt32());
        Assert.Equal("AI provider unavailable", error.GetProperty("title").GetString());
        Assert.Equal(
            "The AI provider could not be reached or returned an error. Please retry.",
            error.GetProperty("detail").GetString());
        Assert.DoesNotContain(UpstreamSecret, _body.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("overloaded", _body.Text, StringComparison.Ordinal);

        // The cause is kept server-side: one error line, carrying the exception and the body.
        var line = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<AiUpstreamException>(line.Exception);
        Assert.Contains(UpstreamSecret, line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_deck_is_a_404_error_event_that_says_the_deck_was_not_found()
    {
        await Run(async emit =>
        {
            await emit("stage", new { label = "Reading the commander", step = 1 });
            throw new ResourceNotFoundException("Deck not found: 5f0c1d3e");
        });

        var error = Assert.Single(_body.Events(), e => e.Event == "error").Data;
        Assert.Equal(404, error.GetProperty("status").GetInt32());
        Assert.Equal("Deck not found: 5f0c1d3e", error.GetProperty("detail").GetString());
        // The caller's own mistake is logged, but not as a server error.
        var line = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("Deck not found: 5f0c1d3e", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unmapped_failure_sends_the_fixed_message_never_the_exception_text()
    {
        await Run(_ => throw new InvalidOperationException(@"C:\private\config path"));

        var error = Assert.Single(_body.Events()).Data;
        Assert.Equal(500, error.GetProperty("status").GetInt32());
        Assert.Equal("Request failed", error.GetProperty("title").GetString());
        Assert.Equal(Failure, error.GetProperty("detail").GetString());
        Assert.DoesNotContain("private", _body.Text, StringComparison.Ordinal);

        var line = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.IsType<InvalidOperationException>(line.Exception);
        Assert.Contains("/api/decks/plan/stream", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_abort_ends_the_stream_without_an_error_event_or_an_error_log()
    {
        using var abort = new CancellationTokenSource();
        var stream = Run(async emit =>
        {
            await emit("stage", new { label = "Working out the deck", step = 2 });
            await Task.Delay(Timeout.Infinite, abort.Token);
            return new object();
        }, abort.Token);
        await Until(() => _body.Text.Contains("event: stage", StringComparison.Ordinal));

        await abort.CancelAsync();
        await stream.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["stage"], _body.Events().Select(e => e.Event));
        // One debug trace, nothing an alert would read.
        var line = Assert.Single(_log.Entries);
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Contains("/api/decks/plan/stream", line.Message, StringComparison.Ordinal);
        Assert.False(_clock.HasTimers, "The keep-alive outlived the stream.");
    }

    [Fact]
    public async Task A_three_minute_silence_never_leaves_the_connection_idle_for_a_60_second_proxy()
    {
        var answer = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = Run(_ => answer.Task);
        await Until(() => _clock.HasTimers);

        // Nothing is due before the interval.
        _clock.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(0, _body.KeepAlives);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Until(() => _body.KeepAlives == 1);

        for (int sent = 2; sent <= 12; sent++)
        {
            _clock.Advance(SseStream.KeepAliveInterval);
            await Until(() => _body.KeepAlives == sent);
        }

        answer.SetResult(new { deck = "done" });
        await stream.WaitAsync(TimeSpan.FromSeconds(10));

        // A proxy that closes after 60 s of silence saw a write at least every 15 s.
        var times = _body.WriteTimes();
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
        var gaps = times.Prepend(start).Zip(times, (a, b) => b - a);
        Assert.All(gaps, gap => Assert.True(gap <= TimeSpan.FromSeconds(15), $"Idle for {gap}."));
        Assert.Equal(start.AddMinutes(3), times[^1]);
        Assert.Equal("final", Assert.Single(_body.Events()).Event);
        // Nothing between here and the browser may hold the frames back.
        Assert.Equal("no-cache", _http.Response.Headers.CacheControl.ToString());
        Assert.Equal("no", _http.Response.Headers["X-Accel-Buffering"].ToString());

        // And the keep-alive stopped with the stream.
        Assert.False(_clock.HasTimers);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(12, _body.KeepAlives);
    }

    /// <summary>Waits for work the stream scheduled on another thread.</summary>
    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "The stream did not get there in time.");
            await Task.Delay(5);
        }
    }

    /// <summary>A response body that keeps every write and the clock time it landed at.</summary>
    private sealed class RecordingBody(TimeProvider clock) : Stream
    {
        private readonly object _gate = new();
        private readonly List<(DateTimeOffset At, string Text)> _writes = [];

        public string Text
        {
            get
            {
                lock (_gate)
                    return string.Concat(_writes.Select(w => w.Text));
            }
        }

        public int KeepAlives
        {
            get
            {
                lock (_gate)
                    return _writes.Count(w => w.Text == SseStream.KeepAliveFrame);
            }
        }

        public DateTimeOffset[] WriteTimes()
        {
            lock (_gate)
                return [.. _writes.Select(w => w.At)];
        }

        /// <summary>The named events, parsed the way a browser reads them; comments are skipped.</summary>
        public List<(string Event, JsonElement Data)> Events()
        {
            var events = new List<(string, JsonElement)>();
            foreach (var frame in Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = frame.Split('\n');
                var name = lines.FirstOrDefault(l => l.StartsWith("event: ", StringComparison.Ordinal));
                var data = lines.FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal));
                if (name is null || data is null)
                    continue;
                events.Add((name["event: ".Length..], JsonDocument.Parse(data["data: ".Length..]).RootElement.Clone()));
            }
            return events;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_gate)
                _writes.Add((clock.GetUtcNow(), Encoding.UTF8.GetString(buffer, offset, count)));
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                _writes.Add((clock.GetUtcNow(), Encoding.UTF8.GetString(buffer.Span)));
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class RecordingLogger : ILogger<SseStream>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, Exception? Exception, string Message)> _entries = [];

        public List<(LogLevel Level, Exception? Exception, string Message)> Entries
        {
            get
            {
                lock (_gate)
                    return [.. _entries];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
                _entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }

    public void Dispose() => _body.Dispose();
}

/// <summary>
/// The stream endpoints use <see cref="SseStream"/>: a build that fails after it started
/// answers with the typed error event, not a dropped connection or a bare message.
/// </summary>
public sealed class SseStreamEndpointTests : IDisposable
{
    private const string UpstreamSecret = "upstream-said-something-private";

    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public SseStreamEndpointTests()
    {
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped(_ => FailsMidStream.Create())));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    [Fact]
    public async Task A_build_that_fails_mid_stream_answers_200_with_its_stage_then_a_typed_error()
    {
        await _api.AddUserAsync("Streamer");
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Streamer", password = ApiFactory.Password }));
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();

        var response = await _http.SendAsync(ApiFactory.Post(
            $"/api/decks/{Guid.NewGuid()}/ai-build/plan/stream",
            new { commanderOracleId = "00037840-6089-42ec-8c5c-281f9f474504", bracket = 3, priceRange = "any" },
            token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("event: stage\n", body, StringComparison.Ordinal);
        Assert.Contains("event: error\ndata: {\"status\":502,\"title\":\"AI provider unavailable\",", body, StringComparison.Ordinal);
        Assert.DoesNotContain(UpstreamSecret, body, StringComparison.Ordinal);
    }

    /// <summary>A build that reports one stage, then hits an upstream failure.</summary>
    public class FailsMidStream : DispatchProxy
    {
        public static IAiBuildService Create() => Create<IAiBuildService, FailsMidStream>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IAiBuildService.PlanDeckStreamAsync)
                ? Fail((Func<string, object, Task>)args![3]!)
                : throw new NotSupportedException(targetMethod?.Name);

        private static async Task<AiBuildPlanDto> Fail(Func<string, object, Task> emit)
        {
            await emit("stage", new { label = "Choosing ninety-nine cards", step = 2, total = 4 });
            throw new AiUpstreamException("Anthropic", HttpStatusCode.OK, UpstreamSecret);
        }
    }
}

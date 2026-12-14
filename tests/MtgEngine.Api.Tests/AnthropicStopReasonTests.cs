using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Services;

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
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid/") };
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
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key" })
            .Build();
        var http = new StubHandler(body, status);
        var log = new ListLogger();
        return (new AnthropicClient(new Factory(http), config, log), log, http);
    }

    private static AnthropicRequest Request() =>
        new(TestModels.Ids().Synergy, MaxTokens: 2048, Messages: [new { role = "user", content = "hi" }])
        {
            Effort = "low",
            Operation = "probe",
        };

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

    [Fact]
    public async Task A_streamed_refusal_is_logged_as_a_warning()
    {
        var sse = string.Join("\n",
            """data: {"type":"message_start","message":{}}""",
            "",
            """data: {"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"category":"cyber"}},"usage":{"output_tokens":3}}""",
            "");
        var (client, log, _) = Client(sse);

        await client.StreamTextAsync(Request(), (_, _) => Task.CompletedTask);

        var warning = Assert.Single(log.Warnings);
        Assert.Contains("refus", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cyber", warning, StringComparison.Ordinal);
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
            client.StreamTextAsync(Request(), (delta, _) =>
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

        await Assert.ThrowsAsync<AiUpstreamException>(() =>
            client.StreamTextAsync(Request(), (_, _) => Task.CompletedTask));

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

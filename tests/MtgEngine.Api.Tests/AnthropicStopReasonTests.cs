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
    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        public string? SentBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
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

    private static (AnthropicClient Client, ListLogger Log, StubHandler Http) Client(string body)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key" })
            .Build();
        var http = new StubHandler(body);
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
}

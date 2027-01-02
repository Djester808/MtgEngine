using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>Server-side fallback stays inside a single Messages request, even mid-stream.</summary>
public sealed class AnthropicFallbackTests : IDisposable
{
    private const string Model = "fake-cmdr-analysis";
    private const string Refused = "cache_read=11 cache_write=12 uncached_input=535 output=3";
    private const string NothingRefused = "cache_read=0 cache_write=0 uncached_input=0 output=0";
    private const string Block = """
        {"type":"fallback","from":{"model":"fake-cmdr-analysis"},"to":{"model":"fake-next"},"trigger":{"type":"refusal","category":"cyber"}}
        """;
    private const string Iterations = """
        [{"type":"message","model":"fake-cmdr-analysis","input_tokens":535,"output_tokens":3,"cache_read_input_tokens":11,"cache_creation_input_tokens":12},{"type":"fallback_message","model":"fake-next","input_tokens":412,"output_tokens":264,"cache_read_input_tokens":21,"cache_creation_input_tokens":22}]
        """;

    private static string Ran(string tokens, string category = "(none)", string model = "fake-next", string operation = "probe") =>
        $"Anthropic {operation} asked fake-cmdr-analysis; fallback model {model} ran instead. "
        + $"Refused attempts (category {category}): {tokens}";

    private readonly Socket _socket = new();
    private readonly LogCapture _log = new();
    private readonly ManualClock _clock = new();

    public void Dispose()
    {
        _socket.Dispose();
        _log.Dispose();
    }

    private IEnumerable<string> Warnings =>
        _log.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message);

    private static IConfiguration Config(string? model = Model)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config[SecretConfig.AnthropicApiKeyPath] = "test-key";
        if (model is not null)
            config["Anthropic:FallbackModels:0"] = model;
        return config;
    }

    private AnthropicClient Client(IConfiguration? config = null) =>
        new(_socket, config ?? Config(), _log.For<AnthropicClient>(), _clock);

    private static AnthropicRequest Request(string model = Model) =>
        new(model, 2048, [new { role = "user", content = "hi" }]) { Operation = "probe" };

    private static Task<string> Send(AnthropicClient client, bool stream, string model = Model) =>
        stream ? client.StreamTextAsync(Request(model), CancellationToken.None) : client.SendAsync(Request(model));

    private sealed record Sent(HttpMethod Method, Uri? Url, Dictionary<string, string[]> Headers, JsonElement Body)
    {
        public void AssertFallback(bool enabled)
        {
            Assert.Equal("2023-06-01", Assert.Single(Headers["anthropic-version"]));
            if (enabled)
            {
                Assert.Contains("anthropic-beta", Headers.Keys);
                Assert.Equal("server-side-fallback-2026-07-01", Assert.Single(Headers["anthropic-beta"]));
                Assert.Equal("default", Body.GetProperty("fallbacks").GetString());
            }
            else
            {
                Assert.False(Headers.ContainsKey("anthropic-beta"));
                Assert.False(Body.TryGetProperty("fallbacks", out _));
            }
        }
    }

    private sealed class Socket : HttpMessageHandler, IHttpClientFactory
    {
        public Queue<string> Replies { get; } = new();
        public List<Sent> Requests { get; } = [];

        public HttpClient CreateClient(string name) =>
            new(this, disposeHandler: false) { BaseAddress = new Uri("https://anthropic.invalid/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            Requests.Add(new Sent(request.Method, request.RequestUri, headers, body));
            var reply = Replies.Dequeue();
            var mediaType = reply.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, mediaType),
            };
        }
    }

    private const string Plain = """{"content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_exact_match_in_the_list_at_construction_enables_fallback(bool stream)
    {
        var config = Config();
        var client = Client(config);
        config["Anthropic:FallbackModels:0"] = "";

        async Task Check(AnthropicClient sender, string model, bool enabled)
        {
            _socket.Replies.Enqueue(stream ? AnthropicStopReasonTests.StreamAnswer("ok") : Plain);
            Assert.Equal("ok", AnthropicResponse.ExtractText(await Send(sender, stream, model)));
            var sent = _socket.Requests[^1];
            Assert.Equal(HttpMethod.Post, sent.Method);
            Assert.Equal("https://anthropic.invalid/v1/messages", sent.Url?.AbsoluteUri);
            Assert.Equal(model, sent.Body.GetProperty("model").GetString());
            Assert.Equal("test-key", Assert.Single(sent.Headers["x-api-key"]));
            sent.AssertFallback(enabled);
        }

        await Check(client, Model, true);
        await Check(client, "FAKE-CMDR-ANALYSIS", false);
        await Check(Client(config), Model, false);
        await Check(Client(Config(null)), Model, false);
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task Stream_replay_after_overload_keeps_both_fallback_settings()
    {
        _socket.Replies.Enqueue("""data: {"type":"error","error":{"type":"overloaded_error"}}""" + "\n\n");
        _socket.Replies.Enqueue(AnthropicStopReasonTests.StreamAnswer("done"));

        var call = Client().StreamTextAsync(Request(), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMilliseconds(2500));

        Assert.Equal("done", AnthropicResponse.ExtractText(await call.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.Equal(2, _socket.Requests.Count);
        Assert.All(_socket.Requests, sent => sent.AssertFallback(true));
    }

    [Fact]
    public async Task Every_shipped_role_except_Haiku_requests_fallback()
    {
        using var host = new ApiFactory();
        var models = host.Services.GetRequiredService<IOptions<AnthropicModels>>().Value;
        var client = Client(host.Services.GetRequiredService<IConfiguration>());
        var kinds = new HashSet<bool>();
        foreach (var role in typeof(AnthropicModels).GetProperties())
        {
            var model = (string)role.GetValue(models)!;
            bool haiku = model.Contains("haiku", StringComparison.OrdinalIgnoreCase);
            kinds.Add(haiku);
            _socket.Replies.Enqueue(Plain);
            await client.SendAsync(Request(model));
            _socket.Requests[^1].AssertFallback(!haiku);
        }
        Assert.Contains(true, kinds);
        Assert.Contains(false, kinds);
    }

    [Fact]
    public async Task Buffered_text_after_a_fallback_block_is_cached_under_the_requested_role()
    {
        _socket.Replies.Enqueue($$$"""
            {"content":[{{{Block}}},{"type":"text","text":"{\"keywords\":[\"Flying\"]}"}],
             "stop_reason":"end_turn","usage":{"iterations":{{{Iterations}}}}}
            """);
        using var host = new ApiFactory();
        Task<CommanderRequirements> Analyse() => host.WithDbAsync(db =>
        {
            var analysis = new CommanderAnalysis(
                new AiCacheService(db, NullLogger<AiCacheService>.Instance, new AiCacheFlights()),
                Client(),
                TestModels.Options,
                NullLogger<CommanderAnalysis>.Instance);
            return analysis.AnalyseAsync(AiFakes.Card("cmd", "Flying."), CancellationToken.None);
        });

        Assert.Equal(["Flying"], (await Analyse()).NamedKeywords);
        var row = await host.WithDbAsync(db => db.AiResponseCache.SingleAsync());
        Assert.Equal(ModelCacheVersion.For("commander-reqs-v3", Model), row.ModelVersion);
        Assert.Equal(["Flying"], (await Analyse()).NamedKeywords);
        Assert.Single(_socket.Requests).AssertFallback(true);
        Assert.Equal(Ran(Refused, "cyber", operation: "commander analysis"), Assert.Single(Warnings));
    }

    private static string StreamEnd(string iterations, string stop = "end_turn") => $$$"""
        data: {"type":"message_delta","delta":{"stop_reason":"{{{stop}}}"},"usage":{"output_tokens":7,"iterations":{{{iterations}}}}}

        data: {"type":"message_stop"}

        """;

    [Fact]
    public async Task A_mid_stream_fallback_continues_the_answer_and_delivers_each_part_once()
    {
        _socket.Replies.Enqueue($$$"""
            data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"first "}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{{{Block}}}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}

            data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"second"}}

            data: {"type":"content_block_stop","index":2}

            {{{StreamEnd(Iterations)}}}
            """);
        var seen = new List<string>();
        var answer = await Client().StreamTextAsync(Request(), text =>
        {
            seen.Add(text);
            return Task.CompletedTask;
        });

        Assert.Equal("first second", AnthropicResponse.ExtractText(answer));
        Assert.Equal(["first ", "second"], seen);
        Assert.Equal(Ran(Refused, "cyber"), Assert.Single(Warnings));
        Assert.Single(_socket.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_final_refusal_after_fallback_warns_only_that_there_is_no_answer(bool stream)
    {
        _socket.Replies.Enqueue(stream
            ? $$$"""
                data: {"type":"content_block_start","index":0,"content_block":{{{Block}}}}

                data: {"type":"content_block_stop","index":0}

                {{{StreamEnd(Iterations, "refusal")}}}
                """
            : $$$"""{"content":[{{{Block}}}],"stop_reason":"refusal","usage":{"iterations":{{{Iterations}}}}}""");

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => Send(Client(), stream));

        Assert.Equal("refusal", failure.UpstreamBody);
        Assert.Equal("Anthropic probe was refused (category (none)). There is no answer to use.", Assert.Single(Warnings));
        Assert.Single(_socket.Requests).AssertFallback(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cut_off_answer_of_the_second_model_still_names_it(bool stream)
    {
        _socket.Replies.Enqueue(stream
            ? StreamEnd(Iterations, "max_tokens")
            : $$$"""{"content":[],"stop_reason":"max_tokens","usage":{"iterations":{{{Iterations}}}}}""");

        var failure = await Assert.ThrowsAsync<AiUpstreamException>(() => Send(Client(), stream));

        Assert.Equal("max_tokens", failure.UpstreamBody);
        Assert.Equal(Ran(Refused), Warnings.First());
        Assert.Equal(2, Warnings.Count());
    }

    [Fact]
    public async Task A_fallback_block_alone_does_not_identify_the_answering_model()
    {
        _socket.Replies.Enqueue($$$"""
            {"content":[{{{Block}}},{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"output_tokens":7}}
            """);

        Assert.Equal("ok", AnthropicResponse.ExtractText(await Client().SendAsync(Request())));
        Assert.Empty(Warnings);
        Assert.Single(_socket.Requests).AssertFallback(true);
    }

    [Theory]
    [InlineData("""[{"type":"fallback_message","model":"fake-next"}]""", "fake-next")]
    [InlineData("""[{"type":"fallback_message","model":"echo-test-key"}]""", "[redacted]")]
    [InlineData("null", null)]
    [InlineData("3", null)]
    [InlineData("[]", null)]
    [InlineData("""[{"type":"fallback_message"}]""", null)]
    [InlineData("""[null,3,{},{"type":2,"model":"other"},{"type":"message","model":"other"}]""", null)]
    [InlineData("""[{"type":"fallback_message","model":3},{"type":"fallback_message","model":" "}]""", null)]
    public async Task Without_a_block_only_a_named_fallback_iteration_warns(string iterations, string? model)
    {
        _socket.Replies.Enqueue($$$"""
            {"content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"iterations":{{{iterations}}}}}
            """);
        _socket.Replies.Enqueue("data: " + """{"type":"content_block_delta","delta":{"type":"text_delta","text":"ok"}}"""
            + "\n\n" + StreamEnd(iterations));

        var client = Client();
        foreach (var stream in new[] { false, true })
        {
            int before = Warnings.Count();
            Assert.Equal("ok", AnthropicResponse.ExtractText(await Send(client, stream)));
            _socket.Requests[^1].AssertFallback(true);
            var current = Warnings.Skip(before);
            if (model is null)
                Assert.Empty(current);
            else
                Assert.Equal(Ran(NothingRefused, model: model), Assert.Single(current));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_null_usage_does_not_cost_a_good_answer(bool stream)
    {
        _socket.Replies.Enqueue(stream
            ? """
                data: {"type":"message_start","message":{"usage":null}}

                data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"ok"}}

                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":null}

                data: {"type":"message_stop"}

                """
            : """{"content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":null}""");

        Assert.Equal("ok", AnthropicResponse.ExtractText(await Send(Client(), stream)));
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task A_body_that_is_not_an_object_reaches_the_caller()
    {
        _socket.Replies.Enqueue("[]");

        Assert.Equal("[]", await Client().SendAsync(Request()));
        Assert.Empty(Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_warning_adds_up_every_refused_attempt_and_skips_counts_it_cannot_read(bool stream)
    {
        const string iterations = """
            [{"type":"message","input_tokens":2147483647,"output_tokens":5,"cache_read_input_tokens":"x"},
             {"type":"message","input_tokens":2147483647,"output_tokens":6,"cache_creation_input_tokens":99999999999},
             {"type":"fallback_message","model":"fake-next","output_tokens":9}]
            """;
        _socket.Replies.Enqueue(stream
            ? StreamEnd(iterations.ReplaceLineEndings(""))
            : $$$"""{"content":null,"stop_reason":"end_turn","usage":{"iterations":{{{iterations}}}}}""");

        await Send(Client(), stream);

        Assert.Equal(Ran("cache_read=0 cache_write=0 uncached_input=4294967294 output=11"), Assert.Single(Warnings));
    }

    [Theory]
    [InlineData(false, "bio", "bio")]
    [InlineData(true, "bio", "bio")]
    [InlineData(false, "echo-test-key", "[redacted]")]
    [InlineData(true, "echo-test-key", "[redacted]")]
    public async Task The_warning_names_the_first_refusal_category(bool stream, string category, string logged)
    {
        string[] blocks =
        [
            "null",
            """{"type":"fallback"}""",
            """{"type":"fallback","trigger":null}""",
            """{"type":"fallback","trigger":{"category":null}}""",
            $$$"""{"type":"fallback","trigger":{"category":"{{{category}}}"}}""",
            Block,
        ];
        _socket.Replies.Enqueue(stream
            ? string.Concat(blocks.Select(block => $$$"""data: {"type":"content_block_start","content_block":{{{block}}}}""" + "\n\n"))
                + StreamEnd(Iterations)
            : $$$"""{"content":[{{{string.Join(',', blocks)}}}],"stop_reason":"end_turn","usage":{"iterations":{{{Iterations}}}}}""");

        await Send(Client(), stream);

        Assert.Equal(Ran(Refused, logged), Assert.Single(Warnings));
    }

    [Fact]
    public async Task A_stream_reports_the_latest_fallback_usage_it_received()
    {
        const string early = """[{"type":"message","output_tokens":1},{"type":"fallback_message","model":"fake-early"}]""";
        static string Update(string usage) =>
            $$$"""data: {"type":"message_delta","delta":{},"usage":{{{usage}}}}""" + "\n\n";
        _socket.Replies.Enqueue(
            Update($$$"""{"iterations":{{{early}}}}""")
            + Update($$$"""{"iterations":{{{Iterations}}}}""")
            + Update("""{"output_tokens":9}""")
            + AnthropicStopReasonTests.StreamAnswer("ok"));

        await Send(Client(), stream: true);

        Assert.Equal(Ran(Refused), Assert.Single(Warnings));
    }
}

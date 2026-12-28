using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// What one card scan can cost (#125): how many billed model calls it may make, and what frame
/// it may send.
/// </summary>
/// <remarks>
/// The calls go through the app's own <c>AnthropicApi</c> client, resilience pipeline and
/// <see cref="AnthropicClient"/>; only the socket is replaced, by <see cref="Provider"/>, which
/// answers from a script and counts what reached it. Nothing leaves the process.
/// </remarks>
public sealed class CardVisionCostTests : IDisposable
{
    private const string NoCard = """
        {"content":[{"type":"text","text":"{\"cardName\":null,\"collectorNumber\":null,\"setName\":null}"}],"stop_reason":"end_turn"}
        """;

    private readonly Provider _provider = new();
    private readonly ServiceProvider _services;

    public CardVisionCostTests()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection([new(SecretConfig.AnthropicApiKeyPath, "sk-ant-test-not-a-real-key")])
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddHttpClient("AnthropicApi", c => c.BaseAddress = new Uri("https://anthropic.invalid/"))
            .ConfigurePrimaryHttpMessageHandler(() => _provider)
            .AddAnthropicResilience();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAnthropicClient, AnthropicClient>();
        _services = services.BuildServiceProvider();
    }

    public void Dispose() => _services.Dispose();

    private IAnthropicClient Client => _services.GetRequiredService<IAnthropicClient>();

    private CardVisionService Vision() =>
        new(Client, TestModels.Options, new Cards(), NullLogger<CardVisionService>.Instance);

    [Fact]
    public async Task A_scan_against_an_overloaded_provider_makes_two_calls_and_reports_502()
    {
        _provider.Answers.Enqueue((HttpStatusCode)529);
        _provider.Answers.Enqueue((HttpStatusCode)529);
        _provider.Answers.Enqueue((HttpStatusCode)529);
        _provider.Answers.Enqueue((HttpStatusCode)529);

        var ex = await Assert.ThrowsAsync<AiUpstreamException>(
            () => Vision().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None));

        Assert.Equal((HttpStatusCode)529, ex.UpstreamStatus);
        // A literal, so raising the budget is a decision this test makes someone take.
        Assert.Equal(2, _provider.Calls);
    }

    [Fact]
    public async Task A_scan_rides_out_one_rate_limit()
    {
        _provider.Answers.Enqueue(HttpStatusCode.TooManyRequests);
        _provider.Answers.Enqueue(HttpStatusCode.OK);

        var result = await Vision().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);

        Assert.Null(result.CardName);
        Assert.Null(result.Error);
        Assert.Equal(2, _provider.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_scan_never_retries_a_request_the_provider_refused(HttpStatusCode status)
    {
        _provider.Answers.Enqueue(status);
        _provider.Answers.Enqueue(HttpStatusCode.OK);

        await Assert.ThrowsAsync<AiUpstreamException>(
            () => Vision().IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None));

        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task A_call_without_a_budget_keeps_the_pipelines_retries()
    {
        _provider.Answers.Enqueue((HttpStatusCode)529);
        _provider.Answers.Enqueue((HttpStatusCode)529);
        _provider.Answers.Enqueue(HttpStatusCode.OK);

        await Client.SendAsync(new AnthropicRequest("fake-build", 16, [new { role = "user", content = "hi" }]));

        Assert.Equal(3, _provider.Calls);
    }

    [Fact]
    public async Task A_frame_past_the_pixel_cap_is_refused_before_anything_is_billed()
    {
        var frame = Convert.ToBase64String(TestImages.Jpeg(CardScanImage.MaxDimension + 1, 900));

        await Assert.ThrowsAsync<ContentTooLargeException>(
            () => Vision().IdentifyCardAsync(frame, CancellationToken.None));

        Assert.Equal(0, _provider.Calls);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task The_model_is_told_the_type_the_bytes_are_not_a_guess(string type)
    {
        _provider.Answers.Enqueue(HttpStatusCode.OK);
        var frame = type == "png" ? TestImages.Png(800, 600) : TestImages.Jpeg(800, 600);

        await Vision().IdentifyCardAsync(Convert.ToBase64String(frame), CancellationToken.None);

        Assert.Contains($"\"media_type\":\"image/{type}\"", _provider.LastBody, StringComparison.Ordinal);
    }

    /// <summary>The provider's socket: answers in order from a script, and counts the calls.</summary>
    private sealed class Provider : HttpMessageHandler
    {
        public Queue<HttpStatusCode> Answers { get; } = new();
        public int Calls { get; private set; }
        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            LastBody = await request.Content!.ReadAsStringAsync(ct);
            var status = Answers.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(
                    status == HttpStatusCode.OK ? NoCard : """{"type":"error"}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}

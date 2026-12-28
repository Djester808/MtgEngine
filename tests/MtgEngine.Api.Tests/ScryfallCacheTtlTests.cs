using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The live-API fallback's disk cache expires after 24 hours so it cannot pin
/// first-fetch prices forever, and an expired entry whose refresh fails transiently is
/// served stale rather than resolving a real card as "not found". Each test uses a
/// fresh service instance so the in-memory layer starts cold and the disk layer is
/// what's under test.
/// </summary>
public sealed class ScryfallCacheTtlTests : IDisposable
{
    // Card ids are Guids; the service refuses anything else before it reaches the disk (#30).
    private const string OracleId = "0c0a0000-0000-4000-8000-000000000001";
    private const string PrintingId = "0c0a0000-0000-4000-8000-000000000002";

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "mtg-ttl-tests", Guid.NewGuid().ToString("N"));

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpResponseMessage> Respond { get; set; } =
            () => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Respond());
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.scryfall.test/") };
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task LookupCancellationReachesHttpAndIsNotCachedAsMissing()
    {
        using var handler = new WaitingHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ScryfallCache:Directory"] = _dir }).Build();
        using var service = new ScryfallService(new StubFactory(handler), NullLogger<ScryfallService>.Instance, config);
        using var cancel = new CancellationTokenSource();
        var pending = service.GetByNameAsync("Pending", cancel.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "by-name")));
    }

    private ScryfallService Service(StubHandler handler)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ScryfallCache:Directory"] = _dir,
            })
            .Build();
        return new ScryfallService(new StubFactory(handler), NullLogger<ScryfallService>.Instance, config);
    }

    private static HttpResponseMessage Card(string usd) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$$"""{"data":[{"oracle_id":"0c0a0000-0000-4000-8000-000000000001","name":"Sol Ring","type_line":"Artifact","prices":{"usd":"{{{usd}}}"}}]}""",
            Encoding.UTF8,
            "application/json"),
    };

    private string CachePath => Path.Combine(_dir, "by-oracle", OracleId + ".json");

    [Fact]
    public async Task StaleRulingsDuringOutageAreRetriedInSameProcess()
    {
        var folder = Path.Combine(_dir, "rulings");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, PrintingId + ".json");
        await File.WriteAllTextAsync(path, """{"data":[{"comment":"old"}]}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var handler = new StubHandler { Respond = () => new(HttpStatusCode.ServiceUnavailable) };
        using var service = Service(handler);
        Assert.Equal("old", Assert.Single(await service.GetRulingsByScryfallIdAsync(PrintingId)).Comment);
        handler.Respond = () => new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"comment":"new"}]}""") };
        Assert.Equal("new", Assert.Single(await service.GetRulingsByScryfallIdAsync(PrintingId)).Comment);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task UpstreamTimeoutStillServesStaleRulingsAndRetries()
    {
        var folder = Path.Combine(_dir, "rulings");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, PrintingId + ".json");
        await File.WriteAllTextAsync(path, """{"data":[{"comment":"old"}]}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var handler = new StubHandler { Respond = () => throw new TaskCanceledException("HTTP timeout") };
        using var service = Service(handler);
        Assert.Equal("old", Assert.Single(await service.GetRulingsByScryfallIdAsync(PrintingId)).Comment);
        Assert.Equal("old", Assert.Single(await service.GetRulingsByScryfallIdAsync(PrintingId)).Comment);
        Assert.Equal(2, handler.Calls);
    }

    private async Task SeedDiskAsync(string usd)
    {
        var handler = new StubHandler { Respond = () => Card(usd) };
        using var seeder = Service(handler);
        Assert.NotNull(await seeder.GetByOracleIdAsync(OracleId));
        Assert.True(File.Exists(CachePath));
    }

    [Fact]
    public async Task A_card_found_by_oracle_id_is_read_once()
    {
        var log = new LogCapture();
        var handler = new StubHandler
        {
            Respond = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"data":[{"oracle_id":"0c0a0000-0000-4000-8000-000000000001","name":"Sol Ring","type_line":"Artifact","finishes":[]}]}"""),
            },
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ScryfallCache:Directory"] = _dir }).Build();
        using var sut = new ScryfallService(new StubFactory(handler), log.For<ScryfallService>(), config);

        Assert.NotNull(await sut.GetByOracleIdAsync(OracleId));

        // Reading a card with no known finish warns, so a second read of the same answer would warn twice.
        Assert.Single(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public async Task FreshDiskEntry_IsServedWithoutHittingTheApi()
    {
        await SeedDiskAsync("1.00");

        var handler = new StubHandler();
        using var sut = Service(handler);
        var def = await sut.GetByOracleIdAsync(OracleId);

        Assert.Equal(0, handler.Calls);
        Assert.Equal(1.00m, def!.Prices.Usd);
    }

    [Fact]
    public async Task ExpiredDiskEntry_IsRefetchedAndRewritten()
    {
        await SeedDiskAsync("1.00");
        File.SetLastWriteTimeUtc(CachePath, DateTime.UtcNow.AddHours(-25));

        var handler = new StubHandler { Respond = () => Card("2.00") };
        using var sut = Service(handler);
        var def = await sut.GetByOracleIdAsync(OracleId);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(2.00m, def!.Prices.Usd);
        // The refreshed copy replaces the expired file, restarting its 24h window.
        Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(CachePath) < TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.OK)]
    public async Task ExpiredDiskEntry_RefreshFailsTransiently_ServesTheStaleCopyAndRetries(HttpStatusCode status)
    {
        await SeedDiskAsync("1.00");
        File.SetLastWriteTimeUtc(CachePath, DateTime.UtcNow.AddHours(-25));

        var handler = new StubHandler
        {
            Respond = () => new HttpResponseMessage(status) { Content = new StringContent("""{"data":[]}""") },
        };
        using var sut = Service(handler);

        var def = await sut.GetByOracleIdAsync(OracleId);
        Assert.Equal(1.00m, def!.Prices.Usd); // day-old prices beat "card not found"

        // A transient failure must not be cached as fresh — the next call retries.
        handler.Respond = () => Card("2.00");
        Assert.Equal(2.00m, (await sut.GetByOracleIdAsync(OracleId))!.Prices.Usd);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task NoDiskEntry_TransientFailure_StaysUncachedNull()
    {
        var handler = new StubHandler
        {
            Respond = () => new HttpResponseMessage(HttpStatusCode.InternalServerError),
        };
        using var sut = Service(handler);

        Assert.Null(await sut.GetByOracleIdAsync(OracleId));
        Assert.Null(await sut.GetByOracleIdAsync(OracleId));
        Assert.Equal(2, handler.Calls);
        Assert.False(File.Exists(CachePath));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

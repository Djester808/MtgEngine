using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A damaged, missing or empty bulk file (#1007): the card data is not ready, and the next
/// refresh fetches it again instead of keeping the bad file as current.
/// </summary>
public sealed class BulkDataRecoveryTests : IDisposable
{
    private const string Bear = "11111111-1111-4111-8111-111111111111";
    private const string Print = "22222222-2222-4222-8222-222222222222";

    private readonly BulkFiles _files = new();

    public void Dispose() => _files.Dispose();

    [Theory]
    [InlineData("oracle_cards.json", "[{")]
    [InlineData("oracle_cards.json", "")]
    [InlineData("oracle_cards.json", "not a card")]
    [InlineData("default_cards.json", "[{")]
    [InlineData("default_cards.json", "")]
    [InlineData("default_cards.json", "[]")]
    public async Task A_damaged_file_marked_current_is_downloaded_again(string file, string content)
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        _files.Write(file, content);

        await Record.ExceptionAsync(() => _files.Service.RefreshAsync());
        Assert.Equal(0, _files.Network.Downloads);
        await _files.Service.RefreshAsync();

        Assert.Equal(1, _files.Network.Downloads);
        Assert.True(await _files.Service.WaitReadyAsync(default));
        Assert.Equal("Bear", (await _files.Service.GetLocalByOracleIdAsync(Bear))?.Name);
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(Print));
        Assert.True(_files.Service.IsComplete);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_catalogue_with_no_cards_is_not_ready(string? content)
    {
        _files.Network.Down = true;
        if (content is not null)
            _files.Write("oracle_cards.json", content);

        await _files.Service.RefreshAsync();

        // Not ready waits, so the caller's own cancellation is what ends this.
        using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _files.Service.WaitReadyAsync(gone.Token));
    }

    [Theory]
    [InlineData("default_cards.json")]
    [InlineData("oracle_cards.json")]
    public async Task A_refresh_that_reads_a_bad_file_keeps_the_good_catalogue(string file)
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        await _files.Service.RefreshAsync();

        _files.Write(file, "");
        await _files.Service.RebuildIndexesAsync();

        Assert.Equal("Bear", (await _files.Service.GetLocalByOracleIdAsync(Bear))?.Name);
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(Print));
    }

    [Fact]
    public async Task A_locked_file_is_not_downloaded_again()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        await using (new FileStream(_files.PathOf("oracle_cards.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => _files.Service.RefreshAsync());
        }

        await _files.Service.RefreshAsync();

        Assert.Equal(0, _files.Network.Downloads);
        Assert.True(await _files.Service.WaitReadyAsync(default));
    }

    [Fact]
    public async Task A_failed_load_is_retried_with_growing_waits_up_to_half_an_hour_then_daily_once_it_loads()
    {
        var clock = new ManualClock();
        _files.Network.Down = true;
        using var worker = new BulkDataRefreshWorker(_files.Service, NullLogger<BulkDataRefreshWorker>.Instance, clock);
        await worker.StartAsync(default);
        await UntilAsync(() => clock.HasTimers);

        var checks = 1;
        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 30, 30 })
            await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(minutes), ++checks);

        _files.Network.Down = false;
        await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(30), ++checks);
        Assert.True(await _files.Service.WaitReadyAsync(default));
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), ++checks);

        await worker.StopAsync(default);
    }

    /// <summary>The next check of Scryfall comes after exactly <paramref name="wait"/>.</summary>
    private async Task ExpectCheckAfterAsync(ManualClock clock, TimeSpan wait, int checks)
    {
        clock.Advance(wait - TimeSpan.FromSeconds(1));
        // A refresh that an early timer started would have reached the network by now.
        await Task.Delay(100);
        Assert.True(_files.Network.Checks == checks - 1, $"The worker waited less than {wait}.");
        clock.Advance(TimeSpan.FromSeconds(1));
        await UntilAsync(() => _files.Network.Checks == checks && clock.HasTimers);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done())
            await Task.Delay(10, patience.Token);
    }

    /// <summary>A bulk directory with current meta files, and a network that serves good files.</summary>
    internal sealed class BulkFiles : IDisposable
    {
        public const string OracleLine =
            $$$"""{"oracle_id":"{{{Bear}}}","name":"Bear","lang":"en","type_line":"Creature","cmc":2,"mana_cost":"{1}{G}","color_identity":["G"],"legalities":{"commander":"legal"}}""";
        public const string PrintingLine =
            $$$"""{"id":"{{{Print}}}","oracle_id":"{{{Bear}}}","name":"Bear","lang":"en","set":"tst","set_name":"Test","collector_number":"1","released_at":"2026-01-01","prices":{},"image_uris":{"small":"https://img.invalid/s.jpg","normal":"https://img.invalid/n.jpg"}}""";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-bulk-recovery", Guid.NewGuid().ToString("N"));

        public BulkNetwork Network { get; } = new();
        public BulkDataService Service { get; }

        public BulkFiles()
        {
            Directory.CreateDirectory(_dir);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BulkData:Directory"] = _dir,
                ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
            }).Build();
            Service = new BulkDataService(new ScryfallService(Network, NullLogger<ScryfallService>.Instance, config), Network,
                NullLogger<BulkDataService>.Instance, config);
        }

        public string PathOf(string file) => Path.Combine(_dir, file);

        /// <summary>Writes a bulk file and marks it as current.</summary>
        public void Write(string file, string content)
        {
            File.WriteAllText(PathOf(file), content);
            File.WriteAllText(PathOf(file) + ".meta", BulkNetwork.Updated);
        }

        public void Dispose()
        {
            Service.Dispose();
            try
            { Directory.Delete(_dir, recursive: true); }
            catch (IOException) { }
        }
    }

    internal sealed class BulkNetwork : HttpMessageHandler, IHttpClientFactory
    {
        public const string Updated = "2026-01-01T00:00:00.0000000+00:00";

        public bool Down { get; set; }
        public int Checks { get; private set; }
        public int Downloads { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://catalog.invalid/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/bulk-data")
                Checks++;
            if (Down)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var body = path switch
            {
                "/bulk-data" => $$"""{"data":[{"type":"oracle_cards","name":"Oracle","updated_at":"{{Updated}}","jsonl_download_uri":"https://catalog.invalid/oracle"},{"type":"default_cards","name":"Default","updated_at":"{{Updated}}","jsonl_download_uri":"https://catalog.invalid/default"}]}""",
                "/oracle" => BulkFiles.OracleLine,
                "/default" => BulkFiles.PrintingLine,
                _ => null,
            };
            if (body is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path != "/bulk-data")
                Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}

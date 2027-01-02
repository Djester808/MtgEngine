using System.Text;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.BulkDataRecoveryTests;

namespace MtgEngine.Api.Tests;

/// <summary>
/// When the card data counts as refreshed (#62): only when both files are what Scryfall publishes and
/// were read whole. Old cards that still work after a failed refresh are not a fresh catalogue.
/// </summary>
public sealed class LastSuccessfulRefreshTests : IDisposable
{
    private const string NewStamp = "2026-01-02T00:00:00.0000000+00:00";

    private readonly BulkFiles _files = new();
    private readonly ManualClock _clock = new();
    private readonly LogCapture _logs = new();
    private readonly BulkDataService _service;

    public LastSuccessfulRefreshTests() => _service = Start();

    public void Dispose()
    {
        _service.Dispose();
        _files.Dispose();
    }

    private BulkDataService Start() => _files.Restart(_logs.For<BulkDataService>(), _clock);

    private string Marker => _files.PathOf("last-refresh");

    /// <summary>A good first refresh, then an hour passes.</summary>
    private async Task<DateTimeOffset> RefreshedAsync()
    {
        await _service.RefreshAsync();
        var at = _clock.GetUtcNow();
        Assert.Equal(at, _service.LastSuccessfulRefresh);
        _clock.Advance(TimeSpan.FromHours(1));
        return at;
    }

    [Fact]
    public async Task A_good_refresh_is_remembered_across_a_restart()
    {
        Assert.False(_service.FirstLoadEnded);
        Assert.Null(_service.LastSuccessfulRefresh);

        var at = await RefreshedAsync();

        Assert.True(_service.FirstLoadEnded);
        using var restarted = Start();
        Assert.Equal(at, restarted.LastSuccessfulRefresh);
        Assert.Equal(TimeSpan.Zero, restarted.LastSuccessfulRefresh?.Offset);
        Assert.False(restarted.FirstLoadEnded);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00.0000000+00:00")]
    // Scryfall naming an older version than the one in place is no reason to call it stale.
    [InlineData("2025-12-31T00:00:00.0000000+00:00")]
    public async Task A_check_that_finds_nothing_new_counts(string stamp)
    {
        await RefreshedAsync();
        _files.Network.Stamp = stamp;

        await _service.RefreshAsync();

        Assert.Equal(2, _files.Network.Downloads);
        Assert.Equal(_clock.GetUtcNow(), _service.LastSuccessfulRefresh);
    }

    public enum Fault { ScryfallDown, PrintingsNotNamed, CardDownloadBreaks, PrintingDownloadFails, PrintingDownloadCut }

    [Theory]
    [InlineData(Fault.ScryfallDown)]
    [InlineData(Fault.PrintingsNotNamed)]
    [InlineData(Fault.CardDownloadBreaks)]
    [InlineData(Fault.PrintingDownloadFails)]
    [InlineData(Fault.PrintingDownloadCut)]
    public async Task A_refresh_that_did_not_get_everything_does_not_count(Fault fault)
    {
        var at = await RefreshedAsync();
        var network = _files.Network;
        network.Stamp = NewStamp;
        network.Down = fault == Fault.ScryfallDown;
        network.DefaultUnlisted = fault == Fault.PrintingsNotNamed;
        network.OracleBreaks = fault == Fault.CardDownloadBreaks;
        network.DefaultDown = fault == Fault.PrintingDownloadFails;
        if (fault == Fault.PrintingDownloadCut)
            network.Default = Encoding.UTF8.GetBytes(BulkFiles.PrintingLine + "\n" + BulkFiles.PrintingLine[..40]);

        await _service.RefreshAsync();

        // The old cards still work; that is not a refresh.
        Assert.True(_service.IsComplete);
        Assert.Equal(at, _service.LastSuccessfulRefresh);
        using var restarted = Start();
        Assert.Equal(at, restarted.LastSuccessfulRefresh);
    }

    [Fact]
    public async Task A_file_that_is_damaged_at_the_source_does_not_count_though_its_version_is_in_place()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", "[{");
        // This version was fetched again once already, so it stays as it is until there is a newer one.
        File.WriteAllText(_files.PathOf("default_cards.json.refetched"), BulkNetwork.Updated);

        await _service.RefreshAsync();

        Assert.Equal(BulkNetwork.Updated, File.ReadAllText(_files.PathOf("default_cards.json.meta")));
        Assert.Null(_service.LastSuccessfulRefresh);
    }

    [Fact]
    public async Task A_file_taken_away_is_not_in_place()
    {
        var at = await RefreshedAsync();
        File.Delete(_files.PathOf("default_cards.json"));
        _files.Network.DefaultDown = true;

        await _service.RefreshAsync();

        Assert.Equal(at, _service.LastSuccessfulRefresh);
    }

    [Fact]
    public async Task A_version_record_in_use_by_another_program_does_not_count_and_does_not_throw()
    {
        var at = await RefreshedAsync();
        using var held = new FileStream(_files.PathOf("default_cards.json.meta"), FileMode.Open, FileAccess.Read, FileShare.None);
        _files.Network.DefaultDown = true;

        await _service.RefreshAsync();

        Assert.Equal(at, _service.LastSuccessfulRefresh);
    }

    [Theory]
    [InlineData("")]
    [InlineData("yesterday")]
    public async Task An_unreadable_record_is_not_yet_and_the_next_refresh_replaces_it(string content)
    {
        File.WriteAllText(Marker, content);
        using var service = Start();
        Assert.Null(service.LastSuccessfulRefresh);

        await service.RefreshAsync();

        Assert.Equal(_clock.GetUtcNow(), service.LastSuccessfulRefresh);
        using var restarted = Start();
        Assert.Equal(_clock.GetUtcNow(), restarted.LastSuccessfulRefresh);
    }

    [Fact]
    public async Task A_refresh_in_the_future_is_not_yet()
    {
        var now = _clock.GetUtcNow();
        File.WriteAllText(Marker, now.AddTicks(1).ToString("O"));
        using var service = Start();
        Assert.Null(service.LastSuccessfulRefresh);

        // A refresh at this very moment counts.
        await service.RefreshAsync();

        Assert.Equal(now, service.LastSuccessfulRefresh);
    }

    [Fact]
    public async Task A_record_in_use_by_another_program_stops_neither_the_start_nor_the_refresh()
    {
        await RefreshedAsync();
        using var held = new FileStream(Marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        using var service = Start();
        Assert.Null(service.LastSuccessfulRefresh);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message == "Could not read when the card data was last refreshed");

        await service.RefreshAsync();

        Assert.Equal(_clock.GetUtcNow(), service.LastSuccessfulRefresh);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message == "Could not record when the card data was refreshed");
    }
}

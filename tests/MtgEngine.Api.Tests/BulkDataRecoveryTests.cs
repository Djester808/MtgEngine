using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A damaged, missing or empty bulk file (#1007): a load that did not read every line is not
/// complete, never replaces a good catalogue, and the file is fetched again once.
/// </summary>
public sealed class BulkDataRecoveryTests : IDisposable
{
    private const string Bear = "11111111-1111-4111-8111-111111111111";
    private const string Print = "22222222-2222-4222-8222-222222222222";
    private const string Wolf = "33333333-3333-4333-8333-333333333333";
    private const string WolfPrint = "44444444-4444-4444-8444-444444444444";
    private const string NewStamp = "2026-01-02T00:00:00.0000000+00:00";

    private static readonly string BothCards = BulkFiles.OracleLine + "\n" + BulkFiles.ForWolf(BulkFiles.OracleLine);
    private static readonly string BothPrintings = BulkFiles.PrintingLine + "\n" + BulkFiles.ForWolf(BulkFiles.PrintingLine);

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

        await _files.Service.RefreshAsync();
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
    public async Task Once_the_first_load_has_ended_without_cards_nobody_waits_for_them(string? content)
    {
        _files.Network.Down = true;
        if (content is not null)
            _files.Write("oracle_cards.json", content);

        await _files.Service.RefreshAsync();

        // False at once: a live lookup goes to Scryfall, and a catalogue-only caller is told to wait.
        Assert.False(await _files.Service.WaitReadyAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<CardDataNotReadyException>(() => ((ICardLookup)_files.Service).RequireReadyAsync(default));
    }

    [Fact]
    public async Task Before_the_first_load_has_ended_a_caller_waits_for_it()
    {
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

    [Theory]
    [InlineData("oracle_cards.json")]
    [InlineData("default_cards.json")]
    public async Task A_download_cut_off_mid_line_does_not_replace_the_good_catalogue(string file)
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        await _files.Service.RefreshAsync();

        _files.Network.Stamp = NewStamp;
        Cut(file);
        await _files.Service.RefreshAsync();

        Assert.Equal("Wolf", (await _files.Service.GetLocalByOracleIdAsync(Wolf))?.Name);
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(WolfPrint));
        Assert.True(_files.Service.IsComplete);
        Assert.Equal(BulkNetwork.Updated, File.ReadAllText(_files.PathOf(file) + ".meta"));
        Assert.Contains("Wolf", File.ReadAllText(_files.PathOf(file)));
    }

    [Theory]
    [InlineData("oracle_cards.json")]
    [InlineData("default_cards.json")]
    public async Task A_cut_off_file_with_no_catalogue_is_read_as_far_as_it_goes_and_fetched_again(string file)
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        Cut(file);

        await _files.Service.RefreshAsync();

        Assert.Equal("Bear", (await _files.Service.GetLocalByOracleIdAsync(Bear))?.Name);
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(Print));
        Assert.False(_files.Service.IsComplete);
        Assert.False(File.Exists(_files.PathOf(file) + ".meta"));

        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        await _files.Service.RefreshAsync();

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Wolf));
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(WolfPrint));
        Assert.True(_files.Service.IsComplete);
    }

    [Fact]
    public async Task A_gzip_body_cut_in_half_does_not_replace_the_good_catalogue()
    {
        // Enough cards that half the packed body still unpacks to many whole lines.
        var fillers = Enumerable.Range(0, 2000)
            .Select(i => BulkFiles.OracleLine.Replace(Bear, $"{i:D8}-0000-4000-8000-000000000000").Replace("\"Bear\"", $"\"Cub {i}\""));
        var many = Encoding.UTF8.GetBytes(string.Join('\n', fillers.Prepend(BulkFiles.OracleLine).Append(BulkFiles.ForWolf(BulkFiles.OracleLine))));
        _files.Network.Oracle = many;
        await _files.Service.RefreshAsync();

        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(many);
        _files.Network.Oracle = packed.ToArray()[..(int)(packed.Length / 2)];
        _files.Network.Stamp = NewStamp;
        await _files.Service.RefreshAsync();

        Assert.Equal("Wolf", (await _files.Service.GetLocalByOracleIdAsync(Wolf))?.Name);
        // The body ended cleanly, so only its last line tells: the good file and its date stay.
        Assert.Equal(BulkNetwork.Updated, File.ReadAllText(_files.PathOf("oracle_cards.json") + ".meta"));
    }

    [Fact]
    public async Task A_cut_off_card_file_does_not_replace_cards_loaded_without_printings()
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.DefaultDown = true;
        await _files.Service.RefreshAsync();

        // Damaged on disk, past the check a download goes through.
        _files.Write("oracle_cards.json", BothCards[..^20]);
        await _files.Service.RebuildIndexesAsync();

        Assert.Equal("Wolf", (await _files.Service.GetLocalByOracleIdAsync(Wolf))?.Name);
    }

    [Theory]
    [InlineData("oracle_cards.json", "not a card")]
    [InlineData("default_cards.json", "not a card")]
    [InlineData("oracle_cards.json", "wrong type")]
    [InlineData("default_cards.json", "wrong type")]
    public async Task An_odd_row_is_skipped_and_the_file_counts_as_whole(string file, string odd)
    {
        var oracle = file == "oracle_cards.json";
        var line = oracle ? BulkFiles.OracleLine : BulkFiles.PrintingLine;
        const string oddId = "55555555-5555-4555-8555-555555555555";
        if (odd == "wrong type")
            odd = line.Replace(oracle ? Bear : Print, oddId)[..^1] + ",\"digital\":null}";
        var served = Encoding.UTF8.GetBytes(string.Join('\n', [.. Fillers(line, 100), odd, BulkFiles.ForWolf(line)]));
        if (oracle)
            _files.Network.Oracle = served;
        else
            _files.Network.Default = served;

        await _files.Service.RefreshAsync();
        await _files.Service.RefreshAsync();

        Assert.True(_files.Service.IsComplete);
        await ((ICardLookup)_files.Service).RequireCompleteAsync(default);
        if (oracle)
        {
            Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Wolf));
            Assert.Null(await _files.Service.GetLocalByOracleIdAsync(oddId));
        }
        else
        {
            Assert.NotNull(await _files.Service.GetLocalPrintingAsync(WolfPrint));
            Assert.Null(await _files.Service.GetLocalPrintingAsync(oddId));
        }
        Assert.Equal(2, _files.Network.Downloads);
    }

    [Theory]
    [InlineData(99, true)] // one bad row in 100 is exactly 1%
    [InlineData(98, false)] // one in 99 is over it
    public async Task A_file_with_more_than_one_row_in_a_hundred_bad_is_damaged(int good, bool whole)
    {
        string[] rows = [.. Fillers(BulkFiles.PrintingLine, good - 1), "not a card", BulkFiles.PrintingLine];
        _files.Network.Default = Encoding.UTF8.GetBytes(string.Join('\n', rows));

        await _files.Service.RefreshAsync();

        Assert.Equal(whole, _files.Service.IsComplete);
        Assert.Equal(whole, File.Exists(_files.PathOf("default_cards.json") + ".meta"));
    }

    [Fact]
    public async Task A_restart_after_a_cut_download_still_has_the_good_file_when_the_source_is_down()
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        await _files.Service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        Cut("oracle_cards.json");
        await _files.Service.RefreshAsync();

        _files.Network.Down = true;
        using var restarted = _files.Restart();
        await restarted.RefreshAsync();

        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Wolf));
        Assert.True(restarted.IsComplete);
    }

    [Fact]
    public async Task A_newer_version_that_arrives_cut_is_downloaded_twice_and_then_left()
    {
        await _files.Service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        Cut("default_cards.json");

        for (var refresh = 0; refresh < 4; refresh++)
            await _files.Service.RefreshAsync();
        using var restarted = _files.Restart();
        await restarted.RefreshAsync();

        // The first download, two of the newer printings and one of the newer cards.
        Assert.Equal(3, _files.Network.DefaultDownloads);
        Assert.True(restarted.IsComplete);

        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        _files.Network.Stamp = "2026-01-03T00:00:00.0000000+00:00";
        await restarted.RefreshAsync();
        Assert.NotNull(await restarted.GetLocalPrintingAsync(WolfPrint));
    }

    [Fact]
    public async Task A_download_in_the_array_shape_is_not_taken_for_a_cut_one()
    {
        await _files.Service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes($"[\n{BulkFiles.OracleLine},\n{BulkFiles.ForWolf(BulkFiles.OracleLine)}\n]\n");

        await _files.Service.RefreshAsync();

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Wolf));
    }

    [Fact]
    public async Task A_marker_that_cannot_be_written_does_not_stop_the_load()
    {
        // A folder where the marker goes: writing it fails.
        Directory.CreateDirectory(_files.PathOf("default_cards.json") + ".refetched");
        _files.Network.Default = Encoding.UTF8.GetBytes(BulkFiles.PrintingLine + "\nnot a card");

        await _files.Service.RefreshAsync();

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Bear));
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(Print));
        Assert.True(File.Exists(_files.PathOf("default_cards.json") + ".meta"));
    }

    [Fact]
    public async Task A_marker_that_cannot_be_written_for_a_cut_download_leaves_it_to_the_daily_check()
    {
        var clock = new ManualClock();
        Directory.CreateDirectory(_files.PathOf("oracle_cards.json") + ".refetched");
        using var worker = new BulkDataRefreshWorker(_files.Service, NullLogger<BulkDataRefreshWorker>.Instance, clock);
        await worker.StartAsync(default);
        await UntilAsync(() => clock.NextDueIn is not null);

        _files.Network.Stamp = NewStamp;
        Cut("oracle_cards.json");
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks: 1);
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks: 2);

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Bear));
        await worker.StopAsync(default);
    }

    [Theory]
    [InlineData(95, true)] // five cards in 100 fewer is exactly the share still taken
    [InlineData(94, false)]
    public async Task A_new_catalogue_with_clearly_fewer_cards_does_not_replace_the_loaded_one(int readable, bool taken)
    {
        var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        _files.Write("oracle_cards.json", Catalogue(readable: 100));
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        await service.RefreshAsync();

        _files.Write("oracle_cards.json", Catalogue(readable));
        await service.RebuildIndexesAsync();

        Assert.Equal(taken, await service.GetLocalByOracleIdAsync(Filler(99)) is null);
        Assert.True(service.IsComplete);
        Assert.Contains(log.Entries, e => e.Message.Contains($"{100 - readable} card rows rejected", StringComparison.Ordinal));
        var refusals = log.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToArray();
        if (taken)
            Assert.Empty(refusals);
        else
            Assert.Equal(
                "The new card data holds 94 cards where 100 are loaded, under 95% of them; keeping the loaded catalogue. If the drop is real, restart the API to take it",
                Assert.Single(refusals));
    }

    [Fact]
    public async Task A_refused_smaller_file_is_not_fetched_again_and_a_later_larger_one_is_taken()
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 100));
        await _files.Service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        await _files.Service.RefreshAsync();
        var downloads = _files.Network.Downloads;
        var version = _files.Service.CatalogVersion;

        await _files.Service.RefreshAsync();
        await _files.Service.RefreshAsync();

        Assert.Equal(downloads, _files.Network.Downloads);
        Assert.Equal(version, _files.Service.CatalogVersion);
        Assert.True(_files.Service.NeedsRetry);

        _files.Network.Stamp = "2026-01-03T00:00:00.0000000+00:00";
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 96));
        await _files.Service.RefreshAsync();

        Assert.Null(await _files.Service.GetLocalByOracleIdAsync(Filler(99)));
        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Filler(95)));
        Assert.False(_files.Service.NeedsRetry);
    }

    [Fact]
    public async Task A_start_with_no_catalogue_takes_what_it_can_read()
    {
        var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        _files.Write("oracle_cards.json", Catalogue(readable: 10));
        _files.Write("default_cards.json", BulkFiles.PrintingLine);

        await service.RefreshAsync();

        Assert.NotNull(await service.GetLocalByOracleIdAsync(Filler(9)));
        Assert.Null(await service.GetLocalByOracleIdAsync(Filler(10)));
        Assert.Contains(log.Entries, e => e.Message.Contains("90 card rows rejected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_record_that_cannot_be_read_does_not_stop_the_refresh()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        var refused = _files.PathOf("oracle_cards.json") + ".refused";
        File.WriteAllText(refused, BulkNetwork.Updated);

        await using (new FileStream(refused, FileMode.Open, FileAccess.Read, FileShare.None))
            await _files.Service.RefreshAsync();

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Bear));
    }

    [Fact]
    public async Task A_refused_record_that_cannot_be_written_is_a_warning_not_a_failed_download()
    {
        var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        await service.RefreshAsync();
        // A folder where the record goes: writing it fails.
        Directory.CreateDirectory(_files.PathOf("oracle_cards.json") + ".refused");
        _files.Network.Stamp = NewStamp;
        Cut("oracle_cards.json");

        await service.RefreshAsync();
        await service.RefreshAsync();

        Assert.NotNull(await service.GetLocalByOracleIdAsync(Bear));
        Assert.Contains(log.Entries, e => e.Message == "Could not record the cut download of oracle_cards.json");
        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(95, true)]
    [InlineData(94, false)]
    public async Task A_restart_after_a_smaller_download_has_every_card_unless_it_was_near_enough(int readable, bool taken)
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable));
        await _files.Service.RefreshAsync();
        var downloads = _files.Network.Downloads;

        // With the source up, a refused version is not fetched again by the restart or a later check.
        using var restarted = _files.Restart();
        await restarted.RefreshAsync();
        await restarted.RefreshAsync();

        Assert.Equal(downloads, _files.Network.Downloads);
        Assert.Equal(taken, await restarted.GetLocalByOracleIdAsync(Filler(99)) is null);
        Assert.True(restarted.IsComplete);
        Assert.Equal(taken ? NewStamp : BulkNetwork.Updated, File.ReadAllText(_files.PathOf("oracle_cards.json") + ".meta"));
        Assert.False(File.Exists(_files.PathOf("oracle_cards.json") + ".tmp"));
    }

    [Theory]
    [InlineData(95, true)]
    [InlineData(94, false)]
    public async Task A_restart_after_a_download_with_fewer_printings_has_every_printing_unless_near_enough(int count, bool taken)
    {
        _files.Network.Default = Printings(100);
        await _files.Service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        _files.Network.Default = Printings(count);
        await _files.Service.RefreshAsync();

        _files.Network.Down = true;
        using var restarted = _files.Restart();
        await restarted.RefreshAsync();

        Assert.Equal(taken, await restarted.GetLocalPrintingAsync(FillerPrint(99)) is null);
        Assert.NotNull(await restarted.GetLocalPrintingAsync(FillerPrint(0)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_finds_a_much_smaller_newer_version_keeps_the_good_file(bool countRecorded)
    {
        await ServeCardsAsync(100);
        // An install from before the count was recorded has no record of it.
        if (!countRecorded)
            File.Delete(_files.PathOf("oracle_cards.json") + ".count");
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        var log = new LogCapture();

        using var restarted = _files.Restart(log.For<BulkDataService>());
        await restarted.RefreshAsync();

        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.True(restarted.IsComplete);
        Assert.Contains("94", File.ReadAllText(_files.PathOf("oracle_cards.json") + ".refused") == NewStamp
            ? Assert.Single(log.Entries, e => e.Level == LogLevel.Error).Message
            : "no refusal recorded");
        Assert.Contains(Path.GetDirectoryName(_files.PathOf("oracle_cards.json"))!, log.Entries.Single(e => e.Level == LogLevel.Error).Message);
    }

    [Theory]
    [InlineData("oracle_cards.json")]
    [InlineData("default_cards.json")]
    public async Task A_download_broken_in_the_middle_never_replaces_the_good_file(string file)
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        await _files.Service.RefreshAsync();
        var good = File.ReadAllText(_files.PathOf(file));
        // Whole last line, so only reading it shows the damage.
        var broken = Encoding.UTF8.GetBytes("not a card\n" + (file == "oracle_cards.json" ? BulkFiles.OracleLine : BulkFiles.PrintingLine));
        if (file == "oracle_cards.json")
            _files.Network.Oracle = broken;
        else
            _files.Network.Default = broken;
        _files.Network.Stamp = NewStamp;

        for (var refresh = 0; refresh < 4; refresh++)
            await _files.Service.RefreshAsync();

        Assert.Equal(good, File.ReadAllText(_files.PathOf(file)));
        // The first two downloads, the other new file once, and the broken one twice.
        Assert.Equal(5, _files.Network.Downloads);
        Assert.False(File.Exists(_files.PathOf(file) + ".tmp"));
    }

    [Fact]
    public async Task A_download_left_unfinished_by_a_crash_is_not_read_at_the_next_start()
    {
        await ServeCardsAsync(100);
        File.WriteAllText(_files.PathOf("oracle_cards.json") + ".tmp", Catalogue(readable: 10));
        _files.Network.Down = true;

        using var restarted = _files.Restart();
        await restarted.RefreshAsync();

        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.True(restarted.IsComplete);
    }

    [Fact]
    public async Task The_owner_takes_a_smaller_catalogue_by_moving_the_kept_file_away_and_restarting()
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        await _files.Service.RefreshAsync();
        File.Move(_files.PathOf("oracle_cards.json"), _files.PathOf("oracle_cards.json") + ".old");

        using var restarted = _files.Restart();
        await restarted.RefreshAsync();

        Assert.Null(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(93)));

        // The smaller count is now the one held to.
        _files.Network.Stamp = "2026-01-03T00:00:00.0000000+00:00";
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 90));
        using var again = _files.Restart();
        await again.RefreshAsync();
        Assert.Null(await again.GetLocalByOracleIdAsync(Filler(92)));
    }

    [Theory]
    [InlineData(".count")]
    [InlineData(".refused")]
    public async Task A_record_that_cannot_be_written_is_a_warning_and_the_good_file_still_stays(string record)
    {
        // A folder where the record goes: writing it fails.
        Directory.CreateDirectory(_files.PathOf("oracle_cards.json") + record);
        var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 100));
        await service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));

        await service.RefreshAsync();

        Assert.NotNull(await service.GetLocalByOracleIdAsync(Filler(99)));
        Assert.Equal(BulkNetwork.Updated, File.ReadAllText(_files.PathOf("oracle_cards.json") + ".meta"));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message == (record == ".count"
            ? "Could not record how many entries oracle_cards.json holds"
            : "Could not record that oracle_cards.json was refused"));
    }

    [Fact]
    public async Task A_count_record_that_cannot_be_read_does_not_stop_a_new_download()
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 96));
        using var restarted = _files.Restart();

        await using (new FileStream(_files.PathOf("oracle_cards.json") + ".count", FileMode.Open, FileAccess.Read, FileShare.None))
            await restarted.RefreshAsync();

        Assert.Null(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(95)));
    }

    [Fact]
    public async Task New_printings_taken_beside_a_refused_card_file_complete_a_catalogue_that_had_none()
    {
        _files.Network.DefaultDown = true;
        await ServeCardsAsync(100);
        _files.Write("default_cards.json", "");
        _files.Network.DefaultDown = false;
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));

        await _files.Service.RefreshAsync();
        await _files.Service.RefreshAsync();

        Assert.True(_files.Service.IsComplete);
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(Print));
        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Filler(99)));
    }

    [Fact]
    public async Task An_unreadable_card_version_at_start_still_loads_cards_and_new_printings()
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        using var log = new LogCapture();
        using var restarted = _files.Restart(log.For<BulkDataService>());
        await using var held = File.Open(_files.PathOf("oracle_cards.json.meta"), FileMode.Open, FileAccess.Read, FileShare.None);

        await restarted.RefreshAsync();

        Assert.True(await restarted.WaitReadyAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.NotNull(await restarted.GetLocalPrintingAsync(WolfPrint));
        Assert.Equal(NewStamp, File.ReadAllText(_files.PathOf("default_cards.json.meta")));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message == "Could not read oracle_cards.json.meta");
    }

    [Fact]
    public async Task An_unreadable_version_costs_only_one_more_download_while_held()
    {
        await ServeCardsAsync(100);
        var downloads = _files.Network.Downloads;
        using var restarted = _files.Restart();
        await using var held = File.Open(_files.PathOf("oracle_cards.json.meta"), FileMode.Open, FileAccess.Read, FileShare.None);

        await restarted.RefreshAsync();
        Assert.Equal(downloads + 1, _files.Network.Downloads);
        await restarted.RefreshAsync();

        Assert.Equal(downloads + 1, _files.Network.Downloads);
        Assert.Equal(1, _files.Network.DefaultDownloads);
        Assert.False(restarted.NeedsRetry);
    }

    [Fact]
    public async Task A_held_damaged_download_does_not_hold_back_new_printings()
    {
        var logger = new CardsDownloadedLogger();
        using var service = _files.Restart(logger);

        await RefuseHeldCardsAsync(service, logger);

        Assert.NotNull(await service.GetLocalPrintingAsync(WolfPrint));
        Assert.Equal(NewStamp, File.ReadAllText(_files.PathOf("default_cards.json.meta")));
        Assert.Equal("Bear", (await service.GetLocalByOracleIdAsync(Bear))?.Name);
    }

    [Fact]
    public async Task A_held_damaged_download_gets_a_fresh_copy_when_repaired_under_the_same_version()
    {
        var logger = new CardsDownloadedLogger();
        using var service = _files.Restart(logger);
        await RefuseHeldCardsAsync(service, logger);
        var downloads = _files.Network.Downloads;
        Assert.Null(await service.GetLocalByOracleIdAsync(Wolf));

        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        await service.RefreshAsync();

        Assert.Equal(downloads + 1, _files.Network.Downloads);
        Assert.Equal("Wolf", (await service.GetLocalByOracleIdAsync(Wolf))?.Name);
        Assert.False(File.Exists(_files.PathOf("oracle_cards.json.refused")));
        Assert.False(service.NeedsRetry);
    }

    private async Task RefuseHeldCardsAsync(BulkDataService service, CardsDownloadedLogger logger)
    {
        await service.RefreshAsync();
        _files.Network.Stamp = NewStamp;
        // The last line is whole, so the damage is found only when loading the waiting files.
        _files.Network.Oracle = Encoding.UTF8.GetBytes("not a card\n" + BulkFiles.OracleLine);
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        var path = _files.PathOf("oracle_cards.json.tmp");
        using var hold = new DownloadHold(path);
        logger.OnCardsDownloaded = hold.Open;

        await service.RefreshAsync();

        logger.OnCardsDownloaded = null;
        Assert.True(File.Exists(path));
        Assert.Equal(NewStamp, File.ReadAllText(_files.PathOf("oracle_cards.json.refetched")));
    }

    [Fact]
    public async Task A_held_cut_download_still_gets_a_quick_retry()
    {
        using var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        await service.RefreshAsync();
        Assert.False(service.NeedsRetry);
        _files.Network.Stamp = NewStamp;
        Cut("oracle_cards.json");
        var path = _files.PathOf("oracle_cards.json.tmp");
        using var hold = new DownloadHold(path);
        // The destination closes before the response stream, then the last line is checked.
        _files.Network.OnOracleClosed = hold.Open;

        await service.RefreshAsync();

        Assert.True(File.Exists(path));
        Assert.True(service.NeedsRetry);
        Assert.Equal(NewStamp, File.ReadAllText(_files.PathOf("oracle_cards.json.refetched")));
        Assert.Equal("Wolf", (await service.GetLocalByOracleIdAsync(Wolf))?.Name);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message == "Could not delete oracle_cards.json.tmp");
    }

    [Theory]
    [InlineData("")]
    [InlineData(".meta")]
    public async Task A_file_held_at_start_is_read_in_place_and_the_new_one_is_still_taken(string held)
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 96));
        using var restarted = _files.Restart();
        var downloads = _files.Network.Downloads;

        await using (new FileStream(_files.PathOf("oracle_cards.json") + held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await restarted.RefreshAsync();
            await restarted.RefreshAsync();

            Assert.True(await restarted.WaitReadyAsync(default));
            // A held card file leaves the old cards; a held version record does not stop the new ones.
            Assert.Equal(held == "", await restarted.GetLocalByOracleIdAsync(Filler(99)) is not null);
        }
        Assert.Equal(downloads + 2, _files.Network.Downloads);

        _files.Network.Down = true;
        await restarted.RefreshAsync();

        Assert.Null(await restarted.GetLocalByOracleIdAsync(Filler(99)));
        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(95)));
    }

    [Fact]
    public async Task A_download_that_cannot_take_its_place_while_running_is_tried_again_without_a_new_download()
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 96));
        var downloads = _files.Network.Downloads;
        var version = _files.Service.CatalogVersion;

        await using (new FileStream(_files.PathOf("oracle_cards.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _files.Service.RefreshAsync();
            var afterFirst = _files.Service.CatalogVersion;
            await _files.Service.RefreshAsync();
            await _files.Service.RefreshAsync();

            Assert.True(_files.Service.NeedsRetry);
            Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Filler(99)));
            // Nothing in place changes on a retry, so the catalogue is not swapped again.
            Assert.Equal(afterFirst, _files.Service.CatalogVersion);
        }
        await _files.Service.RefreshAsync();

        Assert.Equal(downloads + 2, _files.Network.Downloads);
        Assert.Null(await _files.Service.GetLocalByOracleIdAsync(Filler(99)));
        Assert.True(version < _files.Service.CatalogVersion);
        Assert.False(_files.Service.NeedsRetry);
    }

    [Fact]
    public async Task A_broken_transfer_over_a_waiting_download_drops_the_waiting_one()
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        var good = File.ReadAllText(_files.PathOf("oracle_cards.json"));

        await using (new FileStream(_files.PathOf("oracle_cards.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await _files.Service.RefreshAsync();
            // A newer version whose body stops with an error part way through.
            _files.Network.Stamp = "2026-01-03T00:00:00.0000000+00:00";
            _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 100) + "\n" + BulkFiles.ForWolf(BulkFiles.OracleLine));
            _files.Network.OracleBreaks = true;
            await _files.Service.RefreshAsync();
        }
        _files.Network.Down = true;
        await _files.Service.RefreshAsync();

        Assert.Equal(good, File.ReadAllText(_files.PathOf("oracle_cards.json")));
        Assert.Equal(BulkNetwork.Updated, File.ReadAllText(_files.PathOf("oracle_cards.json") + ".meta"));
    }

    [Fact]
    public async Task An_empty_file_in_place_does_not_refuse_the_smaller_new_one()
    {
        await ServeCardsAsync(100);
        _files.Write("oracle_cards.json", "");
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        using var restarted = _files.Restart();

        await restarted.RefreshAsync();

        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(93)));
        Assert.True(restarted.IsComplete);
    }

    [Fact]
    public async Task A_damaged_download_over_an_empty_file_is_read_and_fetched_again()
    {
        await ServeCardsAsync(100);
        _files.Write("oracle_cards.json", "");
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes("not a card\n" + BulkFiles.OracleLine);
        using var restarted = _files.Restart();

        await restarted.RefreshAsync();

        Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Bear));
        Assert.False(restarted.IsComplete);
        Assert.False(File.Exists(_files.PathOf("oracle_cards.json") + ".meta"));
    }

    [Fact]
    public async Task Refused_printings_do_not_hold_back_the_new_cards_in_the_running_app()
    {
        _files.Network.Default = Printings(100);
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 100) + "\n" + BulkFiles.ForWolf(BulkFiles.OracleLine));
        _files.Network.Default = Printings(10);

        await _files.Service.RefreshAsync();

        Assert.NotNull(await _files.Service.GetLocalByOracleIdAsync(Wolf));
        Assert.NotNull(await _files.Service.GetLocalPrintingAsync(FillerPrint(99)));
    }

    [Fact]
    public async Task A_refusal_that_cannot_be_recorded_is_not_downloaded_again_while_running()
    {
        Directory.CreateDirectory(_files.PathOf("oracle_cards.json") + ".refused");
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        await _files.Service.RefreshAsync();
        var downloads = _files.Network.Downloads;

        await _files.Service.RefreshAsync();
        await _files.Service.RefreshAsync();

        Assert.Equal(downloads, _files.Network.Downloads);
    }

    [Theory]
    [InlineData(95, true, false)] // five fewer than recorded is near enough: nothing to report
    [InlineData(94, true, true)]
    [InlineData(60, true, true)] // no fewer than the damaged file still gives
    [InlineData(56, false, false)]
    public async Task A_damaged_file_in_place_refuses_only_as_far_as_it_reads_and_a_far_smaller_download_is_reported(
        int served, bool taken, bool reported)
    {
        await ServeCardsAsync(100);
        // 60 of the 100 recorded cards can still be read.
        _files.Write("oracle_cards.json", string.Join('\n', Catalogue(readable: 100).Split('\n').Take(60)) + "\nnot a card");
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(served));
        var log = new LogCapture();
        using var restarted = _files.Restart(log.For<BulkDataService>());

        await restarted.RefreshAsync();

        Assert.Equal(taken, await restarted.GetLocalByOracleIdAsync(Filler(served - 1)) is not null && restarted.IsComplete);
        var taking = log.Entries.Where(e => e.Level == LogLevel.Error
            && e.Message.StartsWith("Took the downloaded", StringComparison.Ordinal)).Select(e => e.Message);
        if (reported)
            Assert.Equal(
                $"Took the downloaded oracle_cards.json with {served} entries where 100 were recorded, under 95% of them: the file in place was damaged",
                Assert.Single(taking));
        else
            Assert.Empty(taking);
    }

    [Theory]
    [InlineData("oracle_cards.json")]
    [InlineData("default_cards.json")]
    public async Task A_refused_version_is_fetched_again_when_the_file_in_place_gives_nothing(string file)
    {
        var oracle = file == "oracle_cards.json";
        _files.Network.Default = Printings(100);
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        if (oracle)
            _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        else
            _files.Network.Default = Printings(94);
        await _files.Service.RefreshAsync();
        _files.Write(file, "");
        var downloads = _files.Network.Downloads;
        using var restarted = _files.Restart();

        // The first check reads the files and finds nothing; the quick retry after it fetches.
        await restarted.RefreshAsync();
        await restarted.RefreshAsync();
        await restarted.RefreshAsync();

        Assert.Equal(downloads + 1, _files.Network.Downloads);
        Assert.True(restarted.IsComplete);
        if (oracle)
            Assert.NotNull(await restarted.GetLocalByOracleIdAsync(Filler(93)));
        else
            Assert.NotNull(await restarted.GetLocalPrintingAsync(FillerPrint(93)));
    }

    [Theory]
    [InlineData("not a card\n")] // damaged, with a whole last line
    [InlineData("")] // cut: the last line stops part way
    public async Task A_refused_version_that_is_still_bad_is_fetched_once_and_not_loaded(string damage)
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 94));
        await _files.Service.RefreshAsync();
        _files.Write("oracle_cards.json", "");
        var served = Encoding.UTF8.GetBytes(damage + BulkFiles.OracleLine);
        _files.Network.Oracle = damage.Length == 0 ? served[..^20] : served;
        var downloads = _files.Network.Downloads;
        using var restarted = _files.Restart();

        for (var refresh = 0; refresh < 5; refresh++)
            await restarted.RefreshAsync();

        Assert.Equal(downloads + 1, _files.Network.Downloads);
        Assert.Null(await restarted.GetLocalByOracleIdAsync(Bear));
        Assert.Equal("", File.ReadAllText(_files.PathOf("oracle_cards.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_card_file_in_use_does_not_hold_back_the_waiting_printings(bool restart)
    {
        await ServeCardsAsync(100);
        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable: 96));
        _files.Network.Default = Encoding.UTF8.GetBytes(BothPrintings);
        using var again = restart ? _files.Restart() : null;
        var service = again ?? _files.Service;
        var downloads = _files.Network.Downloads;

        await using (new FileStream(_files.PathOf("oracle_cards.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await service.RefreshAsync();

            Assert.NotNull(await service.GetLocalPrintingAsync(WolfPrint));
            Assert.Equal(NewStamp, File.ReadAllText(_files.PathOf("default_cards.json") + ".meta"));
            Assert.NotNull(await service.GetLocalByOracleIdAsync(Filler(99)));
            Assert.True(service.NeedsRetry);
        }
        await service.RefreshAsync();

        Assert.Equal(downloads + 2, _files.Network.Downloads);
        Assert.Null(await service.GetLocalByOracleIdAsync(Filler(99)));
    }

    /// <summary>One refresh from a source whose card file has <paramref name="readable"/> cards.</summary>
    private async Task ServeCardsAsync(int readable)
    {
        _files.Network.Oracle = Encoding.UTF8.GetBytes(Catalogue(readable));
        await _files.Service.RefreshAsync();
    }

    private static byte[] Printings(int count) => Encoding.UTF8.GetBytes(string.Join('\n', Fillers(BulkFiles.PrintingLine, count)));

    private static string FillerPrint(int i) => $"{i:D8}-0000-4000-9000-000000000000";

    /// <summary>
    /// A card file of 100 rows, the first a digital-only card, of which the parser takes only the
    /// first <paramref name="readable"/>: the rest have no type line.
    /// </summary>
    private static string Catalogue(int readable) => string.Join('\n', Fillers(BulkFiles.OracleLine, 100).Select((line, i) =>
        i == 0 ? line[..^1] + ",\"digital\":true}" : i < readable ? line : line.Replace("\"type_line\"", "\"kind\"")));

    private static string Filler(int i) => $"{i:D8}-0000-4000-8000-000000000000";

    /// <summary>Lines for other cards, in the shape of <paramref name="line"/>.</summary>
    private static IEnumerable<string> Fillers(string line, int count) => Enumerable.Range(0, count).Select(i => line
        .Replace(Bear, $"{i:D8}-0000-4000-8000-000000000000")
        .Replace(Print, $"{i:D8}-0000-4000-9000-000000000000")
        .Replace("\"Bear\"", $"\"Cub {i}\""));

    [Fact]
    public async Task A_file_that_is_bad_at_the_source_is_downloaded_twice_until_a_newer_one()
    {
        _files.Network.Default = Encoding.UTF8.GetBytes(BulkFiles.PrintingLine + "\nnot a card");

        for (var refresh = 0; refresh < 5; refresh++)
            await _files.Service.RefreshAsync();

        Assert.Equal(2, _files.Network.DefaultDownloads);
        Assert.Equal("Bear", (await _files.Service.GetLocalByOracleIdAsync(Bear))?.Name);
        Assert.False(_files.Service.IsComplete);

        using var restarted = _files.Restart();
        await restarted.RefreshAsync();
        await restarted.RefreshAsync();
        Assert.Equal(2, _files.Network.DefaultDownloads);

        _files.Network.Stamp = NewStamp;
        await restarted.RefreshAsync();
        Assert.Equal(3, _files.Network.DefaultDownloads);
    }

    [Fact]
    public async Task A_load_that_fails_for_a_reason_of_our_own_keeps_the_file_as_current()
    {
        var logger = new FailingLogger { FailOn = "Parsing oracle_cards" };
        using var service = _files.Restart(logger);
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => service.RefreshAsync());
        Assert.True(File.Exists(_files.PathOf("oracle_cards.json") + ".meta"));

        logger.FailOn = null;
        await service.RefreshAsync();

        Assert.Equal(0, _files.Network.Downloads);
        Assert.True(service.IsComplete);
    }

    [Fact]
    public async Task A_retry_for_missing_printings_does_not_load_the_cards_again()
    {
        _files.Network.DefaultDown = true;
        await _files.Service.RefreshAsync();
        var version = _files.Service.CatalogVersion;

        await _files.Service.RefreshAsync();
        await _files.Service.RefreshAsync();
        Assert.Equal(version, _files.Service.CatalogVersion);

        _files.Network.DefaultDown = false;
        await _files.Service.RefreshAsync();

        Assert.Equal(version + 1, _files.Service.CatalogVersion);
        Assert.True(_files.Service.IsComplete);
    }

    [Fact]
    public async Task A_locked_file_is_not_downloaded_again()
    {
        _files.Write("oracle_cards.json", BulkFiles.OracleLine);
        _files.Write("default_cards.json", BulkFiles.PrintingLine);
        await using (new FileStream(_files.PathOf("oracle_cards.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() => _files.Service.RefreshAsync());
            Assert.False(await _files.Service.WaitReadyAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));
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

        var checks = 1;
        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 30, 30 })
            await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(minutes), checks++);

        _files.Network.Down = false;
        await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(30), checks++);
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks);
        Assert.True(await _files.Service.WaitReadyAsync(default));

        await worker.StopAsync(default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cut_download_over_a_good_catalogue_is_retried_quickly_once(bool sourceRecovers)
    {
        var clock = new ManualClock();
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        using var worker = new BulkDataRefreshWorker(_files.Service, NullLogger<BulkDataRefreshWorker>.Instance, clock);
        await worker.StartAsync(default);
        await UntilAsync(() => clock.NextDueIn is not null);

        _files.Network.Stamp = NewStamp;
        Cut("oracle_cards.json");
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks: 1);
        if (sourceRecovers)
            _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(1), checks: 2);
        await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks: 3);

        Assert.Equal(sourceRecovers ? NewStamp : BulkNetwork.Updated, File.ReadAllText(_files.PathOf("oracle_cards.json") + ".meta"));
        await worker.StopAsync(default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_download_file_held_by_another_program_is_tried_again_after_a_minute(bool heldBeforeTheDownload)
    {
        var clock = new ManualClock();
        using var worker = new BulkDataRefreshWorker(_files.Service, NullLogger<BulkDataRefreshWorker>.Instance, clock);
        await worker.StartAsync(default);
        await UntilAsync(() => clock.NextDueIn is not null);

        _files.Network.Stamp = NewStamp;
        _files.Network.Oracle = Encoding.UTF8.GetBytes(BothCards);
        _files.Network.DefaultDown = true;
        var loaded = _files.Service.CatalogVersion;
        var path = _files.PathOf("oracle_cards.json.tmp");
        using (var hold = new DownloadHold(path, FileShare.None))
        {
            if (heldBeforeTheDownload)
            {
                File.WriteAllText(path, "");
                hold.Open();
            }
            else
                // The destination closes before the response stream, then the last line is checked.
                _files.Network.OnOracleClosed = hold.Open;
            await ExpectCheckAfterAsync(clock, TimeSpan.FromHours(24), checks: 1);
        }
        // Nothing new was taken, so the files in place are not read again.
        Assert.Equal(loaded, _files.Service.CatalogVersion);
        _files.Network.OnOracleClosed = null;
        await ExpectCheckAfterAsync(clock, TimeSpan.FromMinutes(1), checks: 2);

        Assert.Equal(TimeSpan.FromHours(24), clock.NextDueIn);
        Assert.Equal("Wolf", (await _files.Service.GetLocalByOracleIdAsync(Wolf))?.Name);
        await worker.StopAsync(default);
    }

    [Fact]
    public async Task A_cut_download_is_deleted_and_the_files_in_place_are_not_read_again()
    {
        await _files.Service.RefreshAsync();
        var loaded = _files.Service.CatalogVersion;
        _files.Network.Stamp = NewStamp;
        _files.Network.DefaultDown = true;
        Cut("oracle_cards.json");

        await _files.Service.RefreshAsync();

        Assert.False(File.Exists(_files.PathOf("oracle_cards.json.tmp")));
        Assert.Equal(loaded, _files.Service.CatalogVersion);
    }

    [Fact]
    public async Task A_cancelled_download_ends_the_refresh_without_an_error_in_the_log()
    {
        using var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        using var stop = new CancellationTokenSource();
        _files.Network.OracleStream = new CancelledStream(stop.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshAsync(stop.Token));

        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(0, _files.Network.DefaultDownloads);
    }

    [Fact]
    public async Task A_download_that_the_source_lets_time_out_is_an_error_and_the_other_file_is_still_taken()
    {
        using var log = new LogCapture();
        using var service = _files.Restart(log.For<BulkDataService>());
        _files.Network.OracleStream = new CancelledStream(() => { });

        await service.RefreshAsync();

        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message == "Failed to download oracle_cards.json");
        Assert.Equal(BulkFiles.PrintingLine, File.ReadAllText(_files.PathOf("default_cards.json")));
    }

    /// <summary>Takes the last twenty bytes off the file the source serves.</summary>
    private void Cut(string file)
    {
        if (file == "oracle_cards.json")
            _files.Network.Oracle = _files.Network.Oracle[..^20];
        else
            _files.Network.Default = _files.Network.Default[..^20];
    }

    /// <summary>After <paramref name="checks"/> checks the worker sleeps exactly <paramref name="wait"/>.</summary>
    private async Task ExpectCheckAfterAsync(ManualClock clock, TimeSpan wait, int checks)
    {
        await UntilAsync(() => _files.Network.Checks == checks && clock.NextDueIn is not null);
        Assert.Equal(wait, clock.NextDueIn);
        clock.Advance(wait);
        await UntilAsync(() => _files.Network.Checks == checks + 1 && clock.NextDueIn is not null);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!done())
            await Task.Delay(10, patience.Token);
    }

    private sealed class DownloadHold(string path, FileShare share = FileShare.Read) : IDisposable
    {
        private FileStream? _stream;

        public void Open() => _stream ??= File.Open(path, FileMode.Open, FileAccess.Read, share);

        public void Dispose() => _stream?.Dispose();
    }

    private sealed class FailingLogger : ILogger<BulkDataService>
    {
        public string? FailOn { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (FailOn is not null && formatter(state, exception).StartsWith(FailOn, StringComparison.Ordinal))
                throw new OutOfMemoryException();
        }
    }

    /// <summary>Runs an action at the line logged once the card download is closed.</summary>
    private sealed class CardsDownloadedLogger : ILogger<BulkDataService>
    {
        public Action? OnCardsDownloaded { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (OnCardsDownloaded is not null
                && formatter(state, exception).StartsWith("Downloaded oracle_cards.json ", StringComparison.Ordinal))
                OnCardsDownloaded();
        }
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
            Service = Restart();
        }

        /// <summary>The second card's line, from the first one's.</summary>
        public static string ForWolf(string bearLine) => bearLine
            .Replace(Bear, Wolf)
            .Replace(Print, WolfPrint)
            .Replace("\"Bear\"", "\"Wolf\"");

        /// <summary>A new service over the same directory and network, as after a process restart.</summary>
        public BulkDataService Restart(ILogger<BulkDataService>? logger = null, TimeProvider? clock = null)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BulkData:Directory"] = _dir,
                ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
            }).Build();
            return new BulkDataService(new ScryfallService(Network, NullLogger<ScryfallService>.Instance, config), Network,
                logger ?? NullLogger<BulkDataService>.Instance, config, clock);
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
        public bool DefaultDown { get; set; }
        /// <summary>The list of files names only the card file.</summary>
        public bool DefaultUnlisted { get; set; }
        public string Stamp { get; set; } = Updated;
        public byte[] Oracle { get; set; } = Encoding.UTF8.GetBytes(BulkFiles.OracleLine);
        public byte[] Default { get; set; } = Encoding.UTF8.GetBytes(BulkFiles.PrintingLine);
        public bool OracleBreaks { get; set; }
        public Action? OnOracleClosed { get; set; }
        public Stream? OracleStream { get; set; }
        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public int DefaultDownloads { get; private set; }

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://catalog.invalid/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/bulk-data")
                Checks++;
            if (Down || (DefaultDown && path == "/default"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var body = path switch
            {
                "/bulk-data" => Encoding.UTF8.GetBytes($$"""{"data":[{"type":"oracle_cards","name":"Oracle","updated_at":"{{Stamp}}","jsonl_download_uri":"https://catalog.invalid/oracle"},{"type":"{{(DefaultUnlisted ? "other" : "default_cards")}}","name":"Default","updated_at":"{{Stamp}}","jsonl_download_uri":"https://catalog.invalid/default"}]}"""),
                "/oracle" => Oracle,
                "/default" => Default,
                _ => null,
            };
            if (body is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path != "/bulk-data")
                Downloads++;
            if (path == "/default")
                DefaultDownloads++;
            HttpContent content = path switch
            {
                "/oracle" when OracleStream is not null => new StreamContent(OracleStream),
                "/oracle" when OracleBreaks => new StreamContent(new BrokenStream(body)),
                "/oracle" when OnOracleClosed is not null => new StreamContent(new ClosingStream(body, OnOracleClosed)),
                _ => new ByteArrayContent(body),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>Runs an action at the first read, then ends as a cancelled read does.</summary>
    private sealed class CancelledStream(Action onRead) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead();
            throw new TaskCanceledException();
        }
    }

    private sealed class ClosingStream(byte[] bytes, Action closed) : MemoryStream(bytes)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                closed();
        }
    }

    /// <summary>Gives all its bytes, then fails where the end of the stream should be.</summary>
    private sealed class BrokenStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Read(buffer.Span) is var read and > 0 ? ValueTask.FromResult(read) : throw new IOException("The connection was lost.");
    }
}

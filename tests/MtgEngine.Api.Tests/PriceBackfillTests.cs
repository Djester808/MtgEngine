using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.PriceBackfillBench;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Past prices of owned printings (#765): the 90 days before a card was added, and the days the
/// server was off, are filled from MTGJSON without touching a day that was recorded.
/// </summary>
public sealed class PriceBackfillTests : IDisposable
{
    private const string Printing = "11111111-aaaa-4aaa-8aaa-111111111111";
    private const string Other = "22222222-bbbb-4bbb-8bbb-222222222222";
    private static readonly DateTime Yesterday = Today.AddDays(-1);
    private static readonly DateTime First = Today.AddDays(-90);

    private readonly PriceBackfillBench _bench = new();

    public void Dispose() => _bench.Dispose();

    /// <summary>A file in which <see cref="Printing"/> costs this much every day, and <see cref="Other"/> twice as much.</summary>
    private void ServeFlat(decimal usd, DateTime? built = null)
    {
        _bench.Site.ServeIds(("card", Printing), ("other-card", Other));
        _bench.Site.ServePrices(built ?? Today, ("card", Card(usd: Flat(usd, built))), ("other-card", Card(usd: Flat(usd * 2, built))));
    }

    [Fact]
    public async Task ACardNobodyOwnedGetsThe90DaysBeforeToday()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);

        Assert.Equal(90, await _bench.RunAsync());

        var prices = _bench.Prices(Printing);
        Assert.Equal(Days(First, Yesterday), prices.Select(p => p.CapturedAt));
        Assert.All(prices, p => Assert.Equal((1.25m, PriceSource.Mtgjson), (p.Usd, p.Source)));
        Assert.Empty(_bench.Prices(Other)); // nobody owns it
        Assert.Equal("PriceHistoryClient/1.0", _bench.Site.UserAgent);
    }

    /// <summary>Four entries cut from the file of 2026-12-21, as MTGJSON wrote them, with the id table's own header.</summary>
    [Fact]
    public async Task ARealExcerptOfTheFilesIsReadToTheCent()
    {
        const string plain = "9a8dfb98-a975-41bf-8aac-c0001c9ddaa7";
        const string etched = "e9ded49d-2679-4d4a-b151-4aa693ffed5f";
        const string twoFaces = "609d3ecf-f88d-4268-a8d3-4bf2bcf5df60";
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mtgjson");
        _bench.Site.Serve(Mtgjson.IdsPath, await File.ReadAllTextAsync(Path.Combine(fixtures, "cardIdentifiers.csv")));
        _bench.Site.Serve(Mtgjson.PricesPath, await File.ReadAllTextAsync(Path.Combine(fixtures, "AllPrices.json")));
        _bench.Own(plain);
        _bench.Own(etched);
        _bench.Own(twoFaces);

        await _bench.RunAsync();

        // The source has nothing for 2026-10-14, and nothing is made up for it.
        var days = Days(First, Yesterday).Where(d => d != new DateTime(2026, 10, 14)).ToList();
        var first = new DateTime(2026, 12, 1);
        (decimal?, decimal?, decimal?, decimal?, decimal?, decimal?) OnFirst(string printing)
        {
            var rows = _bench.Prices(printing);
            Assert.Equal(days, rows.Select(p => p.CapturedAt));
            var row = rows.Single(p => p.CapturedAt == first);
            return (row.Usd, row.UsdFoil, row.UsdEtched, row.Eur, row.EurFoil, row.Tix);
        }
        Assert.Equal((0.16m, 0.92m, null, 0.29m, 0.80m, 0.03m), OnFirst(plain));
        Assert.Equal((null, null, 0.34m, null, null, 2m), OnFirst(etched));
        // Two entries, one per face, share this printing: still one row a day.
        Assert.Equal((12.35m, 14.76m, null, 12.37m, 13.28m, 0.03m), OnFirst(twoFaces));
    }

    [Fact]
    public async Task EachSellerFinishAndCurrencyGoesToItsOwnColumn()
    {
        static Dictionary<string, decimal> Only(decimal price) => new() { [Iso(Yesterday)] = price };
        _bench.Site.ServeIds(("card", Printing));
        _bench.Site.ServePrices(Today, ("card", Card(Only(1.01m), Only(2.02m), Only(3.03m), Only(4.04m), Only(5.05m), Only(6.06m))));
        _bench.Own(Printing);

        await _bench.RunAsync();

        var row = Assert.Single(_bench.Prices(Printing));
        Assert.Equal(Yesterday, row.CapturedAt);
        Assert.Equal([1.01m, 2.02m, 3.03m, 4.04m, 5.05m, 6.06m], new[] { row.Usd, row.UsdFoil, row.UsdEtched, row.Eur, row.EurFoil, row.Tix });
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("0.01", true)]
    [InlineData("10000000", true)]
    [InlineData("10000000.01", false)]
    public async Task APriceThatCannotBeACardsPriceIsLeftOut(string price, bool kept)
    {
        _bench.Site.ServeIds(("card", Printing));
        _bench.Site.ServePrices(Today, ("card", Card(usd: new() { [Iso(Yesterday)] = decimal.Parse(price, CultureInfo.InvariantCulture) })));
        _bench.Own(Printing);

        Assert.Equal(kept ? 1 : 0, await _bench.RunAsync());
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EUR")]
    public async Task ASellerThatChangesItsCurrencyIsNotMixedIn(string currency)
    {
        _bench.Site.ServeIds(("card", Printing));
        var text = JsonSerializer.Serialize(new { meta = new { date = Iso(Today) }, data = new { card = Card(usd: Flat(1m), eur: Flat(2m)) } });
        _bench.Site.Serve(Mtgjson.PricesPath, text.Replace($"\"{currency}\"", "\"GBP\"", StringComparison.Ordinal));
        _bench.Own(Printing);

        await _bench.RunAsync();

        Assert.All(_bench.Prices(Printing), p => Assert.Equal(currency == "USD" ? (null, 2m) : (1m, null), (p.Usd, p.Eur)));
    }

    [Fact]
    public async Task ARecordedDayKeepsItsPriceAndASecondRunAddsNothing()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        var recorded = Today.AddDays(-10);
        _bench.Record(Printing, recorded, 9.99m);

        Assert.Equal(89, await _bench.RunAsync());

        var before = _bench.Prices(Printing);
        var kept = before.Single(p => p.CapturedAt == recorded);
        Assert.Equal((9.99m, PriceSource.Scryfall), (kept.Usd, kept.Source));
        Assert.Equal(90, before.Count);

        Assert.Equal(0, await _bench.RunAsync());

        Assert.Equal(before.Select(p => (p.Id, p.Usd)), _bench.Prices(Printing).Select(p => (p.Id, p.Usd)));
        Assert.Equal(2, _bench.Site.Requests.Count); // the two files, once
    }

    [Fact]
    public async Task RestoringTheDatabaseRefillsTheSamePrintingsFromTheUnchangedFiles()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        Assert.Equal(90, await _bench.RunAsync());
        _bench.Own("unknown"); // An import with no new rows must keep the earlier snapshot id.
        Assert.Equal(0, await _bench.RunAsync());

        _bench.With(db => db.CardPriceSnapshots.ExecuteDelete());
        _bench.Record(Printing, Today, 5m);
        Assert.Equal(90, await _bench.RunAsync());

        Assert.Equal(Days(First, Today), _bench.Prices(Printing).Select(p => p.CapturedAt));
        Assert.Equal(2, _bench.Site.Requests.Count(r => r.Answer == HttpStatusCode.OK));
    }

    [Fact]
    public async Task RestoringOnlyTheEarlierImportRefillsTheMostRecentOne()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        Assert.Equal(90, await _bench.RunAsync());
        _bench.Own(Other);
        _bench.Record(Other, Yesterday, 5m);
        Assert.Equal(89, await _bench.RunAsync());

        _bench.With(db => db.CardPriceSnapshots.Where(p => p.ScryfallId == Other && p.Source == PriceSource.Mtgjson).ExecuteDelete());

        Assert.Equal(89, await _bench.RunAsync());
        Assert.Equal(5m, _bench.Prices(Other)[^1].Usd);
    }

    [Fact]
    public async Task AProgressFileCutOffByACrashCostsAReadAndAddsNothingTwice()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        await File.WriteAllTextAsync(Path.Combine(_bench.Folder, "progress.json"), "{\"CheckedAt\":\"2026-12");

        Assert.Equal(0, await _bench.RunAsync());

        Assert.Equal(90, _bench.Prices(Printing).Count);
    }

    [Fact]
    public async Task AWeekWithTheServerOffLeavesNoHole()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        _bench.Record(Printing, Today, 5m);
        _bench.Clock.Advance(TimeSpan.FromDays(8)); // seven days nobody recorded
        _bench.Record(Printing, Today.AddDays(8), 6m);
        ServeFlat(2.5m, built: Today.AddDays(8));

        Assert.Equal(7, await _bench.RunAsync());

        var prices = _bench.Prices(Printing);
        Assert.Equal(Days(First, Today.AddDays(8)), prices.Select(p => p.CapturedAt));
        Assert.Equal([1.25m, 5m, 2.5m, 2.5m, 2.5m, 2.5m, 2.5m, 2.5m, 2.5m, 6m], prices.Skip(89).Select(p => p.Usd!.Value));
    }

    [Fact]
    public async Task RestoringAfterTheImportRefillsAllLostRecorderDays()
    {
        ServeFlat(1m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        for (var day = 0; day < 6; day++)
        {
            _bench.Record(Printing, Today.AddDays(day), 2m);
            _bench.Clock.Advance(TimeSpan.FromDays(1));
            await _bench.RunAsync();
        }

        Assert.Equal(5, _bench.With(db => db.CardPriceSnapshots.Where(s => s.CapturedAt > Today).ExecuteDelete()));
        ServeFlat(3m, Today.AddDays(6));

        Assert.Equal(5, await _bench.RunAsync());
        Assert.Equal(Days(First, Today.AddDays(5)), _bench.Prices(Printing).Select(s => s.CapturedAt));
    }

    [Fact]
    public async Task OldProgressKeepsItsCoverageAndGainsTheNewestSnapshotWithoutDownloading()
    {
        ServeFlat(1m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        var path = Path.Combine(_bench.Folder, "progress.json");
        var old = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        old.Remove("LatestSnapshotId");
        await File.WriteAllTextAsync(path, old.ToJsonString());
        _bench.Record(Printing, Today, 2m);
        _bench.Clock.Advance(TimeSpan.FromDays(1));
        _bench.Site.Requests.Clear();

        await _bench.RunAsync();

        Assert.Empty(_bench.Site.Requests);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(_bench.Prices(Printing)[^1].Id, saved.RootElement.GetProperty("LatestSnapshotId").GetGuid());
    }

    [Fact]
    public async Task OrdinaryDaysNeedNoDownload()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        for (var day = 0; day < 4; day++)
        {
            _bench.Record(Printing, Today.AddDays(day), 1m);
            _bench.Clock.Advance(TimeSpan.FromDays(1));
            Assert.Equal(0, await _bench.RunAsync());
        }

        Assert.Equal(2, _bench.Site.Requests.Count);
    }

    /// <summary>The recorder ran, so a day without a row means the card had no price, not that the day was missed.</summary>
    [Fact]
    public async Task ADayTheRecorderFoundNoPriceIsNotAskedFor()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        _bench.Own(Other);
        await _bench.RunAsync();
        _bench.Record(Printing, Today, 1m);
        _bench.Record(Other, Today, 1m);
        _bench.Record(Other, Today.AddDays(1), 1m);
        _bench.Clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(0, await _bench.RunAsync());

        Assert.Equal(2, _bench.Site.Requests.Count);
    }

    /// <summary>The recorder had already run that day when this card was added.</summary>
    [Fact]
    public async Task ACardAddedAfterTheDaysRecordingGetsThatDayToo()
    {
        ServeFlat(1.25m);
        _bench.Own(Other);
        _bench.Record(Other, Today, 1m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        _bench.Clock.Advance(TimeSpan.FromDays(1));
        _bench.Record(Printing, Today.AddDays(1), 1m);
        _bench.Record(Other, Today.AddDays(1), 1m);
        ServeFlat(2.5m, built: Today.AddDays(1));

        Assert.Equal(1, await _bench.RunAsync());

        Assert.Equal(2.5m, _bench.Prices(Printing).Single(p => p.CapturedAt == Today).Usd);
    }

    [Theory]
    [InlineData(11, 0)]
    [InlineData(16, 2)]
    public async Task ACardAddedLaterIsFilledFromTheFileOnDiskAndTheSourceIsAskedAtMostEvery16Hours(int hours, int conditionalRequests)
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        _bench.Record(Printing, Today, 1m);
        _bench.Clock.Advance(TimeSpan.FromHours(hours));
        _bench.Own(Other);

        Assert.Equal(90, await _bench.RunAsync());

        Assert.Equal(2.5m, _bench.Prices(Other)[0].Usd);
        // Unchanged files are asked for by their tag and not sent again.
        Assert.Equal(
            new[] { (Mtgjson.IdsPath, "\"v1\"", HttpStatusCode.NotModified), (Mtgjson.PricesPath, "\"v2\"", HttpStatusCode.NotModified) }.Take(conditionalRequests),
            _bench.Site.Requests.Skip(2).Select(r => (r.Path, r.Has!, r.Answer)));
    }

    [Fact]
    public async Task AnUnchangedPriceFileIsNotReadAgainForTheSamePrinting()
    {
        ServeFlat(1.25m, built: Today.AddDays(-2));
        _bench.Own(Printing);
        Assert.Equal(89, await _bench.RunAsync());

        // Yesterday is still missing. Keep the ETag but make a second read fail.
        File.WriteAllText(Path.Combine(_bench.Folder, "AllPrices.json.gz"), "invalid gzip");
        _bench.Clock.Advance(TimeSpan.FromMinutes(15));
        _bench.Site.Requests.Clear();

        Assert.Equal(0, await _bench.RunAsync());
        Assert.Empty(_bench.Site.Requests);
    }

    [Fact]
    public async Task ANewerFileFillsTheDaysAfterThePreviousBuildDate()
    {
        var built = Today.AddDays(-3);
        ServeFlat(1.25m, built);
        _bench.Own(Printing);
        Assert.Equal(88, await _bench.RunAsync());

        _bench.Record(Printing, Today, 5m); // Only the two days after the old build are missing.
        _bench.Clock.Advance(TimeSpan.FromHours(16));
        ServeFlat(2.50m, built: Today);

        Assert.Equal(2, await _bench.RunAsync());
        Assert.Equal([(built, 1.25m), (Today.AddDays(-2), 2.50m), (Yesterday, 2.50m), (Today, 5m)],
            _bench.Prices(Printing).TakeLast(4).Select(p => (p.CapturedAt, p.Usd!.Value)));
    }

    [Fact]
    public async Task ADayTheFileDoesNotHaveYetIsFilledWhenANewFileComes()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        _bench.Clock.Advance(TimeSpan.FromDays(2)); // nothing recorded today or tomorrow
        Assert.Equal(1, await _bench.RunAsync()); // the source still has the old file, which ends today
        Assert.Equal(0, await _bench.RunAsync());
        _bench.Clock.Advance(TimeSpan.FromHours(16));
        ServeFlat(2.5m, built: Today.AddDays(2));

        Assert.Equal(2, await _bench.RunAsync());

        Assert.Equal([1.25m, 1.25m, 2.5m, 2.5m], _bench.Prices(Printing).TakeLast(4).Select(p => p.Usd!.Value));
        Assert.Equal(Today.AddDays(2), _bench.Prices(Printing)[^1].CapturedAt);
    }

    [Fact]
    public async Task ACardWithNoChosenPrintingGetsTheNewestAndTheShownOne()
    {
        ServeFlat(1.25m);
        _bench.Cards.Printings["unpinned"] = [
            new PrintingDto { ScryfallId = Printing, SetCode = "NEW", CollectorNumber = "1" },
            new PrintingDto { ScryfallId = "never", SetCode = "OLD", CollectorNumber = "2" },
            new PrintingDto { ScryfallId = Other, SetCode = "OLD", CollectorNumber = "1" }];
        _bench.Cards.Shown["unpinned"] = ("OLD", "1");
        var binder = _bench.AddCollection(Yesterday);
        _bench.Change(binder, Yesterday, null, regular: 1, oracleId: "unpinned");
        _bench.Record("other", Today, 1m);

        await _bench.RunAsync();

        Assert.Equal((90, 90), (_bench.Prices(Printing).Count, _bench.Prices(Other).Count));
        // The app shows, and values, the older printing at 2.50.
        var value = Assert.Single(_bench.Values(binder));
        Assert.Equal((Yesterday, 2.5m, 1), (value.CapturedAt, value.ValueUsd, value.PricedCopies));
    }

    [Fact]
    public async Task ACardUnknownToTheCatalogueOrTheSourceIsNotAskedForAgain()
    {
        ServeFlat(1.25m);
        _bench.Own("not-in-the-id-table");
        var binder = _bench.AddCollection(Yesterday);
        _bench.Change(binder, Yesterday, null, regular: 1, oracleId: "unknown");
        _bench.Record("other", Today, 1m);

        Assert.Equal(0, await _bench.RunAsync());
        Assert.Equal(0, await _bench.RunAsync());

        Assert.Equal(2, _bench.Site.Requests.Count);
        Assert.Empty(_bench.Values(binder)); // no telling what that card was worth
    }

    [Fact]
    public async Task ACardSoldInsideTheWindowIsFilledAndOneSoldBeforeItIsNot()
    {
        ServeFlat(1.25m);
        var binder = _bench.AddCollection(First.AddDays(-30));
        _bench.Change(binder, First.AddDays(-20), Printing, regular: 1);
        _bench.Change(binder, First.AddDays(-20), Other, regular: 1, oracleId: "other");
        _bench.Change(binder, First.AddTicks(-1), Other, regular: -1, oracleId: "other");
        _bench.Change(binder, First, Printing, regular: -1);

        await _bench.RunAsync();

        Assert.Equal((90, 0), (_bench.Prices(Printing).Count, _bench.Prices(Other).Count));
    }

    /// <summary>The event that brought the old printing in is out of the window, so only the re-pin names it.</summary>
    [Fact]
    public async Task ThePrintingACardHadBeforeARePinInsideTheWindowIsFilled()
    {
        ServeFlat(1.25m);
        var binder = _bench.AddCollection(First.AddDays(-30));
        _bench.Change(binder, First.AddDays(-20), Printing, regular: 1);
        await _bench.EditPrintingAsync(binder, First.AddDays(10), from: Printing, to: Other);

        await _bench.RunAsync();

        Assert.Equal(90, _bench.Prices(Printing).Count);
    }

    [Fact]
    public async Task MoreRowsThanOneWriteHoldsAllArrive()
    {
        var printings = Enumerable.Range(0, 60).Select(i => $"printing-{i:000}").ToArray();
        _bench.Site.ServeIds([.. printings.Select(p => ("c" + p, p))]);
        _bench.Site.ServePrices(Today, [.. printings.Select((p, i) => ("c" + p, Card(usd: Flat(i + 1))))]);
        var binder = _bench.AddCollection(_bench.Clock.GetUtcNow().UtcDateTime);
        foreach (var printing in printings)
            _bench.Change(binder, binder.CreatedAt, printing, regular: 1);

        Assert.Equal(60 * 90, await _bench.RunAsync());

        Assert.Equal(printings.Select((_, i) => (90, i + 1m)), printings.Select(p => (_bench.Prices(p).Count, _bench.Prices(p)[0].Usd!.Value)));
    }

    [Fact]
    public void AFailedBatchLeavesOnlyCompleteBatchesAndCanBeRetried()
    {
        var rows = Enumerable.Range(1, 1000).Select(i => new CardPriceSnapshot { ScryfallId = $"p{i}", CapturedAt = Yesterday }).ToArray();
        int Write() => _bench.With(db => PriceSnapshotStore.InsertMissingAsync(db, rows, default).GetAwaiter().GetResult());
        _bench.With(db => db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER refuse BEFORE INSERT ON CardPriceSnapshots WHEN NEW.ScryfallId = 'p750'
            BEGIN SELECT RAISE(FAIL, 'refused'); END
            """));

        Assert.Contains("refused", Assert.Throws<SqliteException>(() => Write()).Message, StringComparison.Ordinal);
        Assert.Equal(500, _bench.With(db => db.CardPriceSnapshots.Count()));
        Assert.Single(_bench.Prices("p500"));
        Assert.Empty(_bench.Prices("p501"));

        _bench.With(db => db.Database.ExecuteSqlRaw("DROP TRIGGER refuse"));
        Assert.Equal(500, _bench.With(db =>
        {
            using var caller = db.Database.BeginTransaction();
            Assert.Equal(500, PriceSnapshotStore.InsertMissingAsync(db, rows, default).GetAwaiter().GetResult());
            Assert.Equal(1000, db.CardPriceSnapshots.Count());
            caller.Rollback();
            return db.CardPriceSnapshots.Count();
        }));
        Assert.Equal(500, Write());
        Assert.Equal(1000, _bench.With(db => db.CardPriceSnapshots.Count()));
    }

    /// <summary>The recorder and the backfill can meet on a day at midnight; neither may fail or overwrite.</summary>
    [Fact]
    public async Task TwoWritersOfTheSameDaysLeaveOneRowADay()
    {
        static CardPriceSnapshot[] Rows() =>
            [.. Enumerable.Range(0, 3000).Select(i => new CardPriceSnapshot { ScryfallId = "p" + (i % 40), CapturedAt = First.AddDays(i / 40), Usd = 1m })];
        Task<int> Write() => Task.Run(() => _bench.With(db => PriceSnapshotStore.InsertMissingAsync(db, Rows(), default).GetAwaiter().GetResult()));

        var added = await Task.WhenAll(Write(), Write());

        Assert.Equal((3000, 3000), (added.Sum(), _bench.With(db => db.CardPriceSnapshots.Count())));
    }

    // ---- When the source misbehaves --------------------------------------------------------

    [Theory]
    [InlineData(0, "gz")]
    [InlineData(1, "larger than the 1048576 byte limit")]
    public async Task AFileOverTheLimitIsRefusedAndLeavesNothingBehind(int over, string reason)
    {
        using var bench = new PriceBackfillBench(("MaxDownloadMegabytes", "1"));
        bench.Site.ServeIds(("card", Printing));
        bench.Site.ServeRaw(Mtgjson.PricesPath, new byte[(1 << 20) + over]);
        bench.Own(Printing);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(bench.RunAsync);

        // At the limit the file is taken, and only then turns out not to be gzip.
        Assert.Equal(over == 0, File.Exists(Path.Combine(bench.Folder, "AllPrices.json.gz")));
        Assert.Equal(over == 1, refused.Message.Contains(reason, StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(bench.Folder, "*.part"));
    }

    [Fact]
    public async Task AFileWithoutAnETagIsRefused()
    {
        ServeFlat(1m);
        _bench.Site.Serve(Mtgjson.PricesPath, "{}", withTag: false);
        _bench.Own(Printing);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(_bench.RunAsync);

        Assert.StartsWith("AllPrices.json.gz came without an ETag", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"data":{}}""", "does not say which day it was built")]
    [InlineData("""{"meta":{"date":"yesterday"},"data":{}}""", "a date that is not a day")]
    [InlineData("""{"meta":{},"data":{}}""", "a date that is not a day")]
    [InlineData("""{"meta":{"date":"2026-12-21"},"data":{"card":{"paper":{"tcgplayer":{"currency":"USD","retail":{"normal":{"soon":1}}}}}}}""", "a date that is not a day")]
    public async Task AFileInAnotherShapeIsRefusedAndTheNextOneIsRead(string text, string reason)
    {
        ServeFlat(1m);
        _bench.Site.Serve(Mtgjson.PricesPath, text);
        _bench.Own(Printing);

        Assert.Contains(reason, (await Assert.ThrowsAsync<InvalidDataException>(_bench.RunAsync)).Message, StringComparison.Ordinal);

        ServeFlat(1.25m);
        Assert.Equal(90, await _bench.RunAsync());
    }

    [Fact]
    public async Task AFileCutOffPartWayFailsAndTheNextOneIsRead()
    {
        ServeFlat(1.25m);
        _bench.Site.Serve(Mtgjson.PricesPath, """{"meta":{"date":"2026-12-21"},"data":{"card":{"paper":{"tcgplayer":""");
        _bench.Own(Printing);

        await Assert.ThrowsAnyAsync<JsonException>(_bench.RunAsync);
        ServeFlat(1.25m);

        Assert.Equal(90, await _bench.RunAsync());
    }

    [Fact]
    public async Task AnEntryLargerThanAnyCardIsRefusedInsteadOfFillingMemory()
    {
        ServeFlat(1m);
        _bench.Site.Serve(Mtgjson.PricesPath, "{\"data\":{\"huge\":\"" + new string('x', MtgjsonPrices.MaxEntryBytes) + "\"}}");
        _bench.Own(Printing);

        Assert.Contains("larger than any card", (await Assert.ThrowsAsync<InvalidDataException>(_bench.RunAsync)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACardBehindAnEntryLargerThanTheFirstBufferIsRead()
    {
        _bench.Site.ServeIds(("card", Printing));
        _bench.Site.Serve(Mtgjson.PricesPath, "{\"meta\":{\"date\":\"2026-12-21\"},\"data\":{\"other\":\"" + new string('x', 900_000) + "\",\"card\":"
            + JsonSerializer.Serialize(Card(usd: Flat(1.25m))) + "}}");
        _bench.Own(Printing);

        Assert.Equal(90, await _bench.RunAsync());
    }

    [Theory]
    [InlineData("uuid,name\n")]
    [InlineData("scryfallId,name\n")]
    [InlineData("")]
    public async Task AnIdTableWithoutTheTwoIdsIsRefused(string table)
    {
        ServeFlat(1m);
        _bench.Site.Serve(Mtgjson.IdsPath, table);
        _bench.Own(Printing);

        Assert.Contains("id table", (await Assert.ThrowsAsync<InvalidDataException>(_bench.RunAsync)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheIdColumnsAreFoundWhereverTheyStand()
    {
        ServeFlat(1.25m);
        _bench.Site.Serve(Mtgjson.IdsPath, $"scryfallId,uuid\n{Printing},card\n");
        _bench.Own(Printing);

        Assert.Equal(90, await _bench.RunAsync());
    }

    /// <summary>With nothing owned there is nothing to fetch, but the pass still keeps its progress.</summary>
    [Fact]
    public async Task WithNothingOwnedNothingIsFetchedAndTheProgressIsKept()
    {
        Assert.Equal(0, await _bench.RunAsync());

        Assert.Empty(_bench.Site.Requests);
        Assert.True(File.Exists(Path.Combine(_bench.Folder, "progress.json")));
    }

    [Fact]
    public async Task AnUnsafeAddressStopsTheBackfillAndSaysWhy()
    {
        var failure = await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(async () =>
        {
            using var bench = new PriceBackfillBench(("BaseUrl", "http://mtgjson.com/api/v5/"));
            await bench.RunAsync();
        });

        Assert.StartsWith("PriceBackfill:BaseUrl must be an absolute https URL", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://mtgjson.com/api/v5/", 400, true)]
    [InlineData("https://mtgjson.com/api/v5/", 1, true)]
    [InlineData("https://mtgjson.com/api/v5/", 0, false)]
    [InlineData("https://mtgjson.com/api/v5", 400, false)]
    [InlineData("http://mtgjson.com/api/v5/", 400, false)]
    [InlineData("http://localhost:9000/", 400, true)]
    [InlineData("ftp://localhost/", 400, false)]
    [InlineData("api/v5/", 400, false)]
    public void OnlyASafeAddressAndARealLimitAreAccepted(string baseUrl, int megabytes, bool valid) =>
        Assert.Equal(valid, new PriceBackfillOptions { BaseUrl = baseUrl, MaxDownloadMegabytes = megabytes }.IsValid());

    // ---- The loop --------------------------------------------------------------------------

    /// <summary>Waits until the worker has asked for this many more timers: it is then waiting again.</summary>
    private async Task TimersAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_bench.Clock.Timers < count)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The worker asked for {_bench.Clock.Timers} timers, expected {count}.");
            await Task.Delay(10);
        }
    }

    // A pass asks for two timers: its own time limit, then the wait after it.
    private const int PerPass = 2;

    [Fact]
    public async Task TheLoopStartsAfterThreeMinutesLooksEvery15AndStopsWithTheHost()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.Worker.StartAsync(default);
        await TimersAsync(1);
        _bench.Clock.Advance(TimeSpan.FromMinutes(3) - TimeSpan.FromSeconds(1));
        Assert.Equal(1, _bench.Clock.Timers);
        Assert.Empty(_bench.Prices(Printing));

        _bench.Clock.Advance(TimeSpan.FromSeconds(1));
        await TimersAsync(1 + PerPass);
        Assert.Equal(90, _bench.Prices(Printing).Count);

        _bench.Own(Other);
        _bench.Clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.Equal(1 + PerPass, _bench.Clock.Timers);
        _bench.Clock.Advance(TimeSpan.FromSeconds(1));
        await TimersAsync(1 + (2 * PerPass));
        Assert.Equal(90, _bench.Prices(Other).Count);
        Assert.Contains(_bench.Log.Entries, e => e.Message == "Price backfill: 90 days of prices added for 1 printings");

        await _bench.Worker.StopAsync(default);
        Assert.True(_bench.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(_bench.Errors);
    }

    [Fact]
    public async Task AFailureIsLoggedAndTriedAgainAfterAnHour()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        _bench.Site.Fail = HttpStatusCode.ServiceUnavailable;
        await _bench.Worker.StartAsync(default);
        await TimersAsync(1);
        _bench.Clock.Advance(TimeSpan.FromMinutes(3));
        await TimersAsync(1 + PerPass);

        Assert.IsType<HttpRequestException>(Assert.Single(_bench.Errors).Exception);
        _bench.Site.Fail = null;
        _bench.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(1 + PerPass, _bench.Clock.Timers);
        Assert.Single(_bench.Site.Requests);
        _bench.Clock.Advance(TimeSpan.FromMinutes(1));
        await TimersAsync(1 + (2 * PerPass));

        Assert.Equal(90, _bench.Prices(Printing).Count);
        Assert.Single(_bench.Errors);
        await _bench.Worker.StopAsync(default);
    }

    [Fact]
    public async Task ADownloadThatStallsIsGivenUpAfterHalfAnHour()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        _bench.Site.Stall = true;
        await _bench.Worker.StartAsync(default);
        await TimersAsync(1);
        _bench.Clock.Advance(TimeSpan.FromMinutes(3));
        await TimersAsync(2); // the pass and its time limit
        _bench.Clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Empty(_bench.Errors);

        _bench.Clock.Advance(TimeSpan.FromMinutes(1));
        await TimersAsync(1 + PerPass);

        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(_bench.Errors).Exception);
        await _bench.Worker.StopAsync(default);
    }

    [Fact]
    public async Task StoppingTheHostDuringADownloadIsNotAnError()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        _bench.Site.Stall = true;
        await _bench.Worker.StartAsync(default);
        await TimersAsync(1);
        _bench.Clock.Advance(TimeSpan.FromMinutes(3));
        await TimersAsync(2);

        await _bench.Worker.StopAsync(default);

        Assert.True(_bench.Worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.Empty(_bench.Errors);
    }

    [Fact]
    public async Task TurnedOffItDoesNothing()
    {
        using var bench = new PriceBackfillBench(("Enabled", "false"));
        bench.Own(Printing);

        await bench.Worker.StartAsync(default);

        await bench.Worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((0, 0), (bench.Clock.Timers, bench.Site.Requests.Count));
    }

    /// <summary>
    /// A newer file that cannot take the old one's place leaves the old copy without a tag, so the next
    /// run asks for the whole file again instead of naming a copy it never finished replacing.
    /// </summary>
    [Fact]
    public async Task AFileThatCouldNotBeReplacedIsAskedForInFullNextTime()
    {
        ServeFlat(1.25m);
        _bench.Own(Printing);
        await _bench.RunAsync();
        _bench.Clock.Advance(TimeSpan.FromHours(16)); // today is missing and the source may be asked again
        ServeFlat(2.5m);
        var path = Path.Combine(_bench.Folder, "AllPrices.json.gz");

        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // held open, so it cannot be replaced
            await Assert.ThrowsAsync<UnauthorizedAccessException>(_bench.RunAsync); // what Windows says to the move

        Assert.False(File.Exists(path + ".etag"));
        _bench.Site.Requests.Clear();
        await _bench.RunAsync();
        Assert.Contains((Mtgjson.PricesPath, (string?)null, HttpStatusCode.OK), _bench.Site.Requests);
    }

    [Fact]
    public void WithoutAFolderSetTheFilesAreKeptBesideTheApp()
    {
        using var http = new HttpClient();

        var files = new MtgjsonFiles(http, Microsoft.Extensions.Options.Options.Create(new PriceBackfillOptions()));

        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "price-history"), files.Folder);
    }

    // ---- Which printings looked up before are wanted again ------------------------------------
    // The window starts on 1 December; yesterday is the 20th.

    private const string Third = "33333333-cccc-4ccc-8ccc-333333333333";

    private static DateTime December(int day) => new(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);

    private void RecordDays(string printing, int first, int last, PriceSource source = PriceSource.Scryfall, params int[] except)
    {
        foreach (var day in Days(December(first), December(last)).Where(d => !except.Contains(d.Day)))
            _bench.Record(printing, day, 1m, source);
    }

    private async Task<(HashSet<string> Due, Dictionary<string, DateTime> Covered)> GapsAsync(params (string Printing, DateTime Covered)[] owned)
    {
        var progress = new BackfillProgress();
        foreach (var (printing, covered) in owned)
            progress.CoveredThrough[printing] = covered;
        var due = await _bench.GapsAsync([.. owned.Select(o => o.Printing)], progress, December(1), Yesterday);
        return (due, progress.CoveredThrough);
    }

    /// <summary>Covered before the window, on its first day, and inside it: each is checked from the day after, or the window.</summary>
    [Theory]
    [InlineData(-11, 1)] // 20 November
    [InlineData(0, 2)]
    [InlineData(9, 11)]
    public async Task ACoveredPrintingIsCheckedFromTheDayAfterItsCoverOrTheWindow(int coveredAfterFirstDay, int pricedFrom)
    {
        var covered = December(1).AddDays(coveredAfterFirstDay);
        RecordDays(Printing, pricedFrom, 20); // and nothing on the days before, which nobody recorded

        var (due, through) = await GapsAsync((Printing, covered));

        Assert.Equal((0, Yesterday), (due.Count, through[Printing]));
    }

    /// <summary>The recorder ran on the 6th and 8th but missed this printing; it began pricing it on the 3rd.</summary>
    [Fact]
    public async Task DaysTheRecorderRanWithoutAPrintingAreNoGap()
    {
        _bench.Record(Printing, December(3), 1m);
        RecordDays(Printing, 7, 20, except: 8);
        foreach (var day in new[] { 6, 8 })
            _bench.Record(Other, December(day), 1m);
        RecordDays(Other, 16, 20);

        var (due, through) = await GapsAsync((Printing, December(5)), (Other, December(15)));

        Assert.Empty(due);
        Assert.Equal((Yesterday, Yesterday), (through[Printing], through[Other]));
    }

    [Fact]
    public async Task ADayOnlyTheHistoryFilledIsADayTheRecorderDidNotRun()
    {
        _bench.Record(Printing, December(5), 1m);
        RecordDays(Printing, 11, 20, except: 15);
        _bench.Record(Other, December(15), 1m, PriceSource.Mtgjson);

        var (due, _) = await GapsAsync((Printing, December(10)));

        Assert.Equal(Printing, Assert.Single(due));
    }

    /// <summary>The recorder began on this printing on the 5th; a price from before the window does not move that.</summary>
    [Fact]
    public async Task DaysBeforeTheRecordersFirstPriceInTheWindowAreWanted()
    {
        _bench.Record(Printing, December(1).AddDays(-6), 1m);
        RecordDays(Printing, 5, 20);
        RecordDays(Other, 1, 4);

        var (due, _) = await GapsAsync((Printing, December(1).AddDays(-11)));

        Assert.Equal(Printing, Assert.Single(due));
    }

    /// <summary>
    /// The recorder ran every day and never priced one printing: nobody sells it, so it is not wanted, and
    /// it stays open. One that only the history file prices is complete and is covered.
    /// </summary>
    [Fact]
    public async Task APrintingNobodySellsStaysOpenAndOneTheHistoryPricesIsCovered()
    {
        RecordDays(Third, 11, 20);
        RecordDays(Other, 11, 20, PriceSource.Mtgjson);

        var (due, through) = await GapsAsync((Printing, December(10)), (Other, December(10)));

        Assert.Empty(due);
        Assert.Equal((December(10), Yesterday), (through[Printing], through[Other]));
    }

    /// <summary>
    /// Read straight from the file: each wanted card comes out once, and the build day is the top-level
    /// "meta" alone, as a UTC midnight.
    /// </summary>
    [Fact]
    public async Task TheReaderHandsOverEachWantedCardOnceAndTakesTheDayFromMetaOnly()
    {
        const string Contents = """
            {"meta":{"date":"2026-12-20"},"other":{"date":"not a day"},
             "data":{"a":{"paper":{"tcgplayer":{"currency":"USD","retail":{"normal":{"2026-12-19":1.5}}}}},"z":{}}}
            """;
        var handed = new List<(string Id, Dictionary<DateTime, DayPrices> Days)>();
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Contents));

        var built = await MtgjsonPrices.ReadAsync(file, new HashSet<string> { "a" }, (id, days) =>
        {
            handed.Add((id, days));
            return Task.CompletedTask;
        }, default);

        Assert.Equal((Today.AddDays(-1), DateTimeKind.Utc), (built, built.Kind));
        var (id, days) = Assert.Single(handed);
        Assert.Equal(("a", 1.5m), (id, days[Today.AddDays(-2)].Usd));
    }
}

using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.PriceBackfillBench;

namespace MtgEngine.Api.Tests;

/// <summary>
/// What a collection was worth on past days (#765): the copies held when each day ended, at that
/// day's price of their own finish. A day the card history cannot account for is left out.
/// </summary>
public sealed class CollectionValueBackfillTests : IDisposable
{
    private const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string B = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    private readonly PriceBackfillBench _bench = new();

    /// <summary>Printing A costs the day of the month in cents, its foil ten times that and etched 100 times; B costs $50.</summary>
    public CollectionValueBackfillTests()
    {
        static Dictionary<string, decimal> ByDay(decimal times) => Days(Today.AddDays(-90), Today).ToDictionary(Iso, d => d.Day * times / 100);
        _bench.Site.ServeIds(("a", A), ("b", B));
        _bench.Record("other", Today, 1m);
        _bench.Site.ServePrices(Today, ("a", Card(ByDay(1), ByDay(10), ByDay(100))), ("b", Card(usd: Flat(50m))));
    }

    public void Dispose() => _bench.Dispose();

    private static DateTime December(int day, int hour = 12) => new(2026, 12, day, hour, 0, 0, DateTimeKind.Utc);

    private async Task<List<(int Day, decimal Value, int Priced)>> ValuesAsync(Collection collection)
    {
        await _bench.RunAsync();
        return [.. _bench.Values(collection).Select(v => (v.CapturedAt.Day, v.ValueUsd, v.PricedCopies))];
    }

    [Fact]
    public async Task TheFirstDayWaitsForTodaysRecorderAndStaysOutWhenACostlyCardWasMissing()
    {
        _bench.Site.ServePrices(Today, ("a", Card(Flat(1m))));
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, binder.CreatedAt, A, regular: 1);
        _bench.Change(binder, binder.CreatedAt, B, regular: 1, oracleId: "b");
        _bench.With(db => db.CardPriceSnapshots.ExecuteDelete());
        _bench.Record("other", Today.AddDays(-1), 1m);

        Assert.Equal(90, await _bench.RunAsync());
        Assert.Empty(_bench.Values(binder));
        var waiting = BackfillProgress.Load(_bench.Folder);
        Assert.True(waiting.ValuesDue);
        Assert.Equal(default, waiting.LastValueRun);

        _bench.Record(B, Today, 50m);
        await _bench.RunAsync();

        Assert.Empty(_bench.Values(binder));
        var finished = BackfillProgress.Load(_bench.Folder);
        Assert.False(finished.ValuesDue);
        Assert.Equal(Today, finished.LastValueRun);
    }

    [Fact]
    public async Task EachPastDayIsTheCopiesHeldThatDayTimesThatDaysPrices()
    {
        var binder = _bench.AddCollection(December(10));
        _bench.Change(binder, December(11), A, regular: 2);
        _bench.Change(binder, December(13), A, foil: 1);
        _bench.Change(binder, December(15, hour: 0), A, regular: -1); // the first moment of the 15th
        _bench.Change(binder, December(17), A, etched: 1);
        _bench.Change(binder, December(19), A, regular: -1, foil: -1, etched: -1);

        var values = await ValuesAsync(binder);

        Assert.Equal([
            (10, 0m, 0), // made that day, still empty
            (11, 0.22m, 2),
            (12, 0.24m, 2),
            (13, 0.26m + 1.30m, 3),
            (14, 0.28m + 1.40m, 3),
            (15, 0.15m + 1.50m, 2),
            (16, 0.16m + 1.60m, 2),
            (17, 0.17m + 1.70m + 17m, 3),
            (18, 0.18m + 1.80m + 18m, 3),
            (19, 0m, 0),
            (20, 0m, 0)], values);
    }

    [Fact]
    public async Task ARecordedValueStaysAndASecondRunAddsNothing()
    {
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.With(db =>
        {
            db.Add(new CollectionValueSnapshot { CollectionId = binder.Id, CapturedAt = December(19, 0), ValueUsd = 99m, PricedCopies = 7 });
            return db.SaveChanges();
        });

        Assert.Equal([(18, 0.18m, 1), (19, 99m, 7), (20, 0.20m, 1)], await ValuesAsync(binder));
        Assert.Contains(_bench.Log.Entries, e => e.Message == "Price backfill: 2 days of collection values added");

        var ids = _bench.Values(binder).Select(v => v.Id).ToList();
        File.Delete(Path.Combine(_bench.Folder, "progress.json")); // everything is looked at again
        await _bench.RunAsync();
        Assert.Equal(ids, _bench.Values(binder).Select(v => v.Id));
    }

    [Fact]
    public async Task ACollectionMadeAfterTheLastValuePassGetsItsFirstDayOnceAtUtcMidnight()
    {
        _bench.Site.ServePrices(December(20), ("a", Card(Flat(1m, December(20)))));
        _bench.Own(A);
        _bench.Record(A, Today, 4m);
        Assert.Equal(90, await _bench.RunAsync());
        _bench.Clock.Advance(TimeSpan.FromHours(8));
        var late = _bench.Own(A);
        _bench.Clock.Advance(TimeSpan.FromHours(4));
        _bench.Record(A, Today.AddDays(1), 5m);

        Assert.Equal(0, await _bench.RunAsync());
        var value = Assert.Single(_bench.Values(late));
        Assert.Equal((Today, 4m, 1), (value.CapturedAt, value.ValueUsd, value.PricedCopies));
        _bench.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(0, await _bench.RunAsync());

        Assert.Equal(["Price backfill: 0 days of collection values added", "Price backfill: 2 days of collection values added"],
            _bench.Log.Entries.Select(e => e.Message).Where(m => m.EndsWith("days of collection values added", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task BeyondTheFileDateOnlyDaysTheRecorderRanGetValues()
    {
        _bench.Site.ServePrices(December(18), ("a", Card(Flat(1m, December(18)))));
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.Record(A, December(19, 0), 2m, PriceSource.Mtgjson);
        _bench.Record(A, December(20, 0), 3m);
        _bench.Record(A, Today, 4m);

        Assert.Equal([(18, 1m, 1), (20, 3m, 1)], await ValuesAsync(binder));
        _bench.Clock.Advance(TimeSpan.FromDays(1));
        _bench.Record(A, Today.AddDays(1), 5m);
        Assert.Equal([(18, 1m, 1), (20, 3m, 1), (21, 4m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task TheSamePrintingOnTwoBoardsCountsTwice()
    {
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), A, regular: 1);
        _bench.Change(binder, December(20), A, regular: 2, board: "side");

        Assert.Equal([(20, 0.60m, 3)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task HalfACentRoundsUpAsTheRecorderDoesIt()
    {
        _bench.Site.ServePrices(Today, ("a", Card(usd: Flat(0.125m))));
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), A, regular: 1);

        Assert.Equal([(20, 0.13m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task ACollectionOlderThanTheWindowStartsAtTheWindow()
    {
        var binder = _bench.AddCollection(Today.AddDays(-400));
        _bench.Change(binder, Today.AddDays(-300), B, regular: 1);

        await _bench.RunAsync();

        Assert.Equal(Days(Today.AddDays(-90), Today.AddDays(-1)), _bench.Values(binder).Select(v => v.CapturedAt));
        Assert.All(_bench.Values(binder), v => Assert.Equal(50m, v.ValueUsd));
    }

    [Fact]
    public async Task DecksWishlistsAndDeletedCollectionsGetNoValues()
    {
        Collection[] none = [
            _bench.AddCollection(December(18), c => c.IsDeck = true),
            _bench.AddCollection(December(18), c => c.Kind = CollectionKinds.Wishlist),
            _bench.AddCollection(December(18), c => c.DeletedAt = December(19))];
        var trade = _bench.AddCollection(December(18), c => c.Kind = CollectionKinds.Trade);
        foreach (var collection in none.Append(trade))
            _bench.Change(collection, December(18), A, regular: 1);

        Assert.Equal(3, (await ValuesAsync(trade)).Count);
        Assert.All(none, c => Assert.Empty(_bench.Values(c)));
    }

    // ---- Days the source has no price for ----------------------------------------------------

    [Fact]
    public async Task APrintingFirstPricedByTheRecorderLeavesEarlierUnderstatedDaysOut()
    {
        _bench.Site.ServePrices(Today, ("a", Card(Flat(1m))));
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 1);
        _bench.Change(binder, December(16), B, regular: 1, oracleId: "b");
        _bench.Record(B, December(20, 0), 50m);

        Assert.Equal([(20, 51m, 2)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task TodaysFirstPriceCanRuleOutYesterdayWithoutAddingToday()
    {
        _bench.Site.ServePrices(Today, ("a", Card(Flat(1m))));
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), A, regular: 1);
        _bench.Change(binder, December(20), B, regular: 1, oracleId: "b");
        _bench.Record(B, Today, 50m);

        Assert.Empty(await ValuesAsync(binder));
    }

    [Fact]
    public async Task MissingFoilsAtExactlyTwoPercentAreKeptButJustOverAreLeftOut()
    {
        var regular = Flat(100m);
        regular["2026-12-19"] = 99.99m;
        _bench.Site.ServePrices(Today, ("a", Card(regular, usdFoil: new() { ["2026-12-20"] = 1m })));
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1, foil: 2);

        Assert.Equal([(18, 100m, 1), (20, 102m, 3)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task TheFirstLaterPriceWeighsTheGapOnlyUntilAnEarlierPriceIsKnown()
    {
        _bench.Site.ServePrices(Today, ("a", Card(Flat(50m), usdEtched: new()
        {
            ["2026-12-20"] = 0.50m,
            ["2026-12-17"] = 2m,
            ["2026-12-19"] = 1m,
        })));
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 1, etched: 1);

        // The 16th and 18th both use the 17th's $2, even though the 19th's $1 would keep them.
        Assert.Equal([(17, 52m, 2), (19, 51m, 2), (20, 50.50m, 2)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task ACardThatNeverHadAPriceIsLeftOutOfTheValueAndTheCount()
    {
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), A, regular: 1);
        _bench.Change(binder, December(20), B, foil: 4, oracleId: "b");

        Assert.Equal([(20, 0.20m, 1)], await ValuesAsync(binder));
    }

    [Theory]
    [InlineData(1.00, true)] // $1 missing beside $50: exactly 2%
    [InlineData(1.01, false)]
    public async Task ADayWhoseMissingPricesWouldShowAFalseDropIsLeftOut(double missing, bool kept)
    {
        var holed = Flat((decimal)missing);
        holed.Remove("2026-12-19");
        _bench.Site.ServePrices(Today, ("a", Card(usd: holed)), ("b", Card(usd: Flat(50m))));
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.Change(binder, December(18), B, regular: 1, oracleId: "b");

        var values = await ValuesAsync(binder);

        Assert.Equal(kept ? [18, 19, 20] : [18, 20], values.Select(v => v.Day));
        Assert.All(values.Where(v => v.Day == 19), v => Assert.Equal((50m, 1), (v.Value, v.Priced)));
    }

    /// <summary>A day without a price is measured at the latest price before it, not the oldest.</summary>
    [Fact]
    public async Task AMissingPriceIsWeighedAtItsLatestPrice()
    {
        var holed = Flat(0.50m);
        holed["2026-12-18"] = 2.00m; // past 2% of $50 once it is missing the next day
        holed.Remove("2026-12-19");
        _bench.Site.ServePrices(Today, ("a", Card(usd: holed)), ("b", Card(usd: Flat(50m))));
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.Change(binder, December(18), B, regular: 1, oracleId: "b");

        Assert.Equal([18, 20], (await ValuesAsync(binder)).Select(v => v.Day));
    }

    /// <summary>A row without a chosen printing is valued as the printing the app shows for it.</summary>
    [Fact]
    public async Task AnUnpinnedRowCountsAsTheShownPrintingBesideThePinnedOnes()
    {
        _bench.Cards.Printings["oracle"] = [
            new PrintingDto { ScryfallId = A, SetCode = "S", CollectorNumber = "1" },
            new PrintingDto { ScryfallId = B, SetCode = "S", CollectorNumber = "2" }];
        _bench.Cards.Shown["oracle"] = ("S", "1");
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), null, regular: 1);
        _bench.Change(binder, December(20), A, regular: 2);
        _bench.Change(binder, December(20), B, regular: 1);

        Assert.Equal([(20, 50.60m, 4)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task AFailedPrintingSearchHoldsBackOnlyThatCollectionUntilItAnswers()
    {
        _bench.Cards.Printings["oracle"] = [new PrintingDto { ScryfallId = A, SetCode = "S", CollectorNumber = "1" }];
        _bench.Cards.Shown["oracle"] = ("S", "1");
        _bench.Cards.Failing.Add("oracle");
        var waiting = _bench.AddCollection(December(20));
        _bench.Change(waiting, December(20), null, regular: 1);
        var other = _bench.AddCollection(December(20));
        _bench.Change(other, December(20), B, regular: 1, oracleId: "b");

        Assert.Equal([(20, 50m, 1)], await ValuesAsync(other));
        Assert.Empty(_bench.Values(waiting));

        _bench.Cards.Failing.Clear();
        _bench.Clock.Advance(TimeSpan.FromDays(1));
        _bench.Record("other", Today.AddDays(1), 1m);
        await _bench.RunAsync();

        Assert.Contains(_bench.Values(waiting), v => v.CapturedAt == December(20, 0) && v.ValueUsd == 0.20m);
    }

    /// <summary>The price of a week before says the first day lacks one; without looking back the day would be worth nothing.</summary>
    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public async Task AFirstDayWithoutAPriceIsNoticedFromTheWeekBefore(int lastPricedDaysBefore, bool kept)
    {
        var early = Flat(1m).Where(p => string.CompareOrdinal(p.Key, Iso(December(20).AddDays(-lastPricedDaysBefore))) <= 0).ToDictionary();
        _bench.Site.ServePrices(Today, ("a", Card(usd: early)));
        var binder = _bench.AddCollection(December(20));
        _bench.Change(binder, December(20), A, regular: 1);

        Assert.Equal(kept, (await ValuesAsync(binder)).Count == 1);
    }

    // ---- What the history can and cannot tell -----------------------------------------------

    [Fact]
    public async Task ACopyMovedToAnotherPrintingIsPricedAsTheOldOneUntilThen()
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17), A, regular: 1);
        _bench.Repin(binder, December(19), from: A, to: B);

        Assert.Equal([(17, 0.17m, 1), (18, 0.18m, 1), (19, 50m, 1), (20, 50m, 1)], await ValuesAsync(binder));
    }

    /// <summary>With two other printings on the board, the event does not say which one moved.</summary>
    [Fact]
    public async Task AMoveBetweenPrintingsThatCouldBeEitherLeavesTheDaysBeforeItOut()
    {
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 1);
        _bench.Change(binder, December(17), "third", regular: 1);
        _bench.Repin(binder, December(19), from: A, to: B);

        Assert.Equal([(19, 50m, 1), (20, 50m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task AnAmbiguousRePinLeavesOutTheDaysUntilTheLastRePin()
    {
        const string C = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        const string D = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
        _bench.Site.ServeIds(("a", A), ("b", B), ("c", C), ("d", D));
        _bench.Site.ServePrices(Today, ("a", Card(Flat(1m))), ("b", Card(Flat(2m))), ("c", Card(Flat(3m))), ("d", Card(Flat(4m))));
        var binder = _bench.AddCollection(December(15));
        _bench.Change(binder, December(15), A, regular: 1);
        _bench.Change(binder, December(15), B, regular: 1);
        _bench.Repin(binder, December(16), from: A, to: C);
        _bench.Change(binder, December(17), B, regular: -1);
        _bench.Repin(binder, December(19), from: C, to: D);

        Assert.Equal([(19, 4m, 1), (20, 4m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task ARePinMovesOnlyTheCopiesOnItsOwnBoard()
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17), A, regular: 1);
        _bench.Change(binder, December(17), A, regular: 1, board: "side");
        _bench.Repin(binder, December(19), from: A, to: B);

        Assert.Equal([(17, 0.34m, 2), (18, 0.36m, 2), (19, 50.19m, 2), (20, 50.20m, 2)], await ValuesAsync(binder));
    }

    /// <summary>One edit that re-pins a row and lowers its count saves both events at one instant.</summary>
    [Fact]
    public async Task ARePinAndANewCountSavedTogetherApplyTheRePinFirst()
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17), A, regular: 2);
        _bench.Repin(binder, December(19), from: A, to: B);
        _bench.Change(binder, December(19), B, regular: -1);

        Assert.Equal([(17, 0.34m, 2), (18, 0.36m, 2), (19, 50m, 1), (20, 50m, 1)], await ValuesAsync(binder));
    }

    /// <summary>After a re-pin the events must account for every copy, on every board.</summary>
    [Fact]
    public async Task ACopyNoEventExplainsBesideARePinLeavesTheDaysBeforeItOut()
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17), A, regular: 1);
        _bench.Repin(binder, December(19), from: A, to: B);
        _bench.Change(binder, December(20), B, regular: 1, board: "side", record: false);

        Assert.Equal([(20, 100m, 2)], await ValuesAsync(binder));
    }

    /// <summary>Two printings share the board. The event says which one moved (#772), so the days before it are known.</summary>
    [Fact]
    public async Task ARePinThatNamesTheOldPrintingFillsTheDaysBeforeItBesideAnotherPrinting()
    {
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 2, foil: 1, etched: 1);
        _bench.Change(binder, December(16), "third", regular: 1);
        await _bench.EditPrintingAsync(binder, December(19), from: A, to: B);

        // Copies without any price add nothing: "third", and the foil and etched copies of B.
        Assert.Equal([
            (16, 0.32m + 1.60m + 16m, 4), (17, 0.34m + 1.70m + 17m, 4), (18, 0.36m + 1.80m + 18m, 4),
            (19, 100m, 2), (20, 100m, 2)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task AnUndoneRePinIsPricedAsTheNewPrintingOnlyWhileItWasHeld()
    {
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 2);
        _bench.Change(binder, December(16), "third", regular: 1);
        var undo = await _bench.EditPrintingAsync(binder, December(18), from: A, to: B, regular: 3);
        await _bench.UndoAsync(binder, December(20), undo);

        Assert.Equal([(16, 0.32m, 2), (17, 0.34m, 2), (18, 150m, 3), (19, 150m, 3), (20, 0.40m, 2)], await ValuesAsync(binder));
    }

    /// <summary>The app records a merge as a loss, a gain and a re-pin. The re-pin must not move the copies again.</summary>
    [Fact]
    public async Task ARePinMergedIntoAPrintingAlreadyHeldMovesItsCopiesOnce()
    {
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 2);
        _bench.Change(binder, December(17), B, regular: 1);
        var undo = await _bench.EditPrintingAsync(binder, December(18), from: A, to: B);
        await _bench.UndoAsync(binder, December(20), undo);

        Assert.Equal([(16, 0.32m, 2), (17, 50.34m, 3), (18, 150m, 3), (19, 150m, 3), (20, 50.40m, 3)], await ValuesAsync(binder));
    }

    /// <summary>Rows in two languages share a printing, and only one of them changes it.</summary>
    [Fact]
    public async Task ARePinMovesOnlyTheCopiesOfItsOwnRow()
    {
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, December(16), A, regular: 1);
        _bench.Change(binder, December(16), A, regular: 2, language: "ja");
        await _bench.EditPrintingAsync(binder, December(18), from: A, to: B);
        await _bench.EditPrintingAsync(binder, December(20), from: A, to: B, language: "ja");

        Assert.Equal([(16, 0.48m, 3), (17, 0.51m, 3), (18, 50.36m, 3), (19, 50.38m, 3), (20, 150m, 3)], await ValuesAsync(binder));
    }

    /// <summary>
    /// Near misses of a merge, each with one of its two events missing before the re-pin: the old
    /// printing only changed count, another printing left, or the new printing gained nothing.
    /// </summary>
    [Theory]
    [InlineData(A, 1, B)]
    [InlineData("third", -1, B)]
    [InlineData(A, -1, "third")]
    public async Task ARePinAfterUnrelatedChangesStillMovesItsCopies(string first, int copies, string second)
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17, hour: 1), "fourth", regular: 1);
        _bench.Change(binder, December(17, hour: 1), A, regular: 1);
        _bench.Change(binder, December(17, hour: 2), first, regular: 1, language: "ja");
        _bench.Change(binder, December(18, hour: 1), first, regular: copies, language: "ja");
        _bench.Change(binder, December(18, hour: 2), second, regular: 1, language: "de");
        await _bench.EditPrintingAsync(binder, December(19), from: A, to: B);

        Assert.Equal([17, 18, 19, 20], (await ValuesAsync(binder)).Select(v => v.Day));
    }

    /// <summary>The re-pinned row held more copies than the history brought in, and later changes hide the difference.</summary>
    [Fact]
    public async Task ARePinOfCopiesTheHistoryNeverSawIsAGap()
    {
        var binder = _bench.AddCollection(December(15));
        _bench.Change(binder, December(15), A, regular: 1);
        _bench.Change(binder, December(16), A, regular: 1, record: false);
        await _bench.EditPrintingAsync(binder, December(17), from: A, to: B);
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.Change(binder, December(19), A, regular: -1, record: false);

        Assert.Equal([(19, 100m, 2), (20, 100m, 2)], await ValuesAsync(binder));
    }

    /// <summary>
    /// A change without an event: the counts no longer add up, so only the days after it are known, with
    /// what the collection holds now on every board.
    /// </summary>
    [Fact]
    public async Task ChangesNobodyRecordedLeaveTheDaysBeforeThemOut()
    {
        var binder = _bench.AddCollection(December(15));
        _bench.Change(binder, December(15), A, regular: 1);
        _bench.Change(binder, December(15), A, regular: 2, board: "side");
        _bench.Change(binder, December(18, hour: 0), A, regular: 1, record: false); // the 17th ended untouched

        Assert.Equal([(18, 0.72m, 4), (19, 0.76m, 4), (20, 0.80m, 4)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task FoilAndEtchedCopiesCountFromTheDayTheyCame()
    {
        var binder = _bench.AddCollection(December(17, hour: 0)); // the 16th ended before it was made
        _bench.Change(binder, December(18), A, foil: 1, etched: 1);

        Assert.Equal([(17, 0m, 0), (18, 19.80m, 2), (19, 20.90m, 2), (20, 22.00m, 2)], await ValuesAsync(binder));
    }

    /// <summary>Two rows of one printing on one board, in two languages, are one place in the history.</summary>
    [Fact]
    public async Task CopiesInTwoLanguagesAddUp()
    {
        var binder = _bench.AddCollection(December(17));
        _bench.Change(binder, December(17), A, regular: 1);
        _bench.Change(binder, December(18), A, regular: 2, language: "ja");

        Assert.Equal([(17, 0.17m, 1), (18, 0.54m, 3), (19, 0.57m, 3), (20, 0.60m, 3)], await ValuesAsync(binder));
    }

    /// <summary>The events of today are not a value yet, but they still have to add up to the rows.</summary>
    [Fact]
    public async Task AChangeMadeTodayKeepsThePastDays()
    {
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 1);
        _bench.Change(binder, Today.AddHours(6), A, regular: 1);

        Assert.Equal([(18, 0.18m, 1), (19, 0.19m, 1), (20, 0.20m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task MoreCopiesTakenOutThanWereEverThereIsAGapInTheHistory()
    {
        var binder = _bench.AddCollection(December(15));
        _bench.Change(binder, December(15), A, regular: 1);
        _bench.Change(binder, December(17), A, regular: 3, record: false);
        _bench.Change(binder, December(19), A, regular: -2);

        Assert.Equal([(19, 0.38m, 2), (20, 0.40m, 2)], await ValuesAsync(binder));
    }

    /// <summary>
    /// Card history began after this collection. Its cards were there on the day recording began,
    /// and nobody knows since when, so the values start there.
    /// </summary>
    [Fact]
    public async Task CardsOlderThanTheHistoryCountFromTheDayItBegan()
    {
        var old = _bench.AddCollection(December(1));
        _bench.Change(old, December(2), A, regular: 2, record: false);
        var other = _bench.AddCollection(December(16));
        _bench.Change(other, December(16), B, regular: 1); // the first event of all
        _bench.Change(old, December(19), A, regular: -1);

        Assert.Equal([(16, 0.32m, 2), (17, 0.34m, 2), (18, 0.36m, 2), (19, 0.19m, 1), (20, 0.20m, 1)], await ValuesAsync(old));
    }

    /// <summary>In the same older collection, a copy added without an event once history ran is a gap.</summary>
    [Theory]
    [InlineData(16)] // the very moment recording began
    [InlineData(18)]
    public async Task ACopyAddedWithoutAnEventAfterTheHistoryBeganIsAGap(int addedOn)
    {
        var old = _bench.AddCollection(December(1));
        _bench.Change(old, December(2), A, regular: 1, record: false);
        var other = _bench.AddCollection(December(16));
        _bench.Change(other, December(16), B, regular: 1); // the first event of all
        _bench.Change(old, December(addedOn), A, regular: 1, board: "side", record: false);
        _bench.Change(old, December(19), A, regular: 1);

        Assert.Equal([(19, 0.57m, 3), (20, 0.60m, 3)], await ValuesAsync(old));
    }

    [Fact]
    public async Task ACollectionMadeWhenRecordingBeganCannotAssumeRemovedCopiesWereThereFromTheStart()
    {
        _bench.Site.ServePrices(Today, ("a", Card(Flat(1m))), ("b", Card(Flat(50m))));
        var binder = _bench.AddCollection(December(16));
        _bench.Change(binder, binder.CreatedAt, A, regular: 1);
        _bench.Change(binder, December(17), B, regular: 2, record: false, oracleId: "b");
        _bench.Change(binder, December(19), B, regular: -2, oracleId: "b");

        Assert.Equal([(19, 1m, 1), (20, 1m, 1)], await ValuesAsync(binder));
    }

    [Fact]
    public async Task AFoilTakenOutWithoutAnEventIsAGapInOlderCardsToo()
    {
        var old = _bench.AddCollection(December(1));
        _bench.Change(old, December(2), A, regular: 2, record: false);
        var other = _bench.AddCollection(December(16));
        _bench.Change(other, December(16), B, regular: 1);
        _bench.Change(old, December(17), A, foil: 1);
        _bench.Change(old, December(18), A, foil: -1, record: false);

        Assert.Equal([(18, 0.36m, 2), (19, 0.38m, 2), (20, 0.40m, 2)], await ValuesAsync(old));
    }

    [Fact]
    public async Task ImportingANewPrintingAfterTodaysValueRunAlsoFillsItsCollectionsPastValues()
    {
        var first = _bench.AddCollection(December(19));
        _bench.Change(first, December(19), A, regular: 1);
        Assert.Equal([(19, 0.19m, 1), (20, 0.20m, 1)], await ValuesAsync(first));

        _bench.Clock.Advance(TimeSpan.FromMinutes(15));
        var second = _bench.AddCollection(December(19));
        _bench.Change(second, December(19), B, regular: 2);

        Assert.Equal([(19, 100m, 2), (20, 100m, 2)], await ValuesAsync(second));
    }

    [Fact]
    public async Task AFailedValueRunRetriesWithoutRereadingPricesEvenWhenYesterdayIsMissing()
    {
        var built = Today.AddDays(-2);
        _bench.Site.ServePrices(built, ("a", Card(Flat(1m, built))));
        var binder = _bench.AddCollection(December(18));
        _bench.Change(binder, December(18), A, regular: 2);
        _bench.With(db => db.Database.ExecuteSqlRaw(
            "CREATE TRIGGER refuse BEFORE INSERT ON CollectionValueSnapshots BEGIN SELECT RAISE(ABORT, 'refused'); END"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(_bench.RunAsync);
        Assert.Equal("The value of 1 collections could not be filled.", failure.Message);
        Assert.Equal(89, _bench.Prices(A).Count);
        Assert.Empty(_bench.Values(binder));

        _bench.With(db => db.Database.ExecuteSqlRaw("DROP TRIGGER refuse"));
        File.WriteAllText(Path.Combine(_bench.Folder, "AllPrices.json.gz"), "invalid gzip");
        _bench.Clock.Advance(TimeSpan.FromMinutes(15));

        Assert.Equal([(18, 2m, 2), (19, 2m, 2)], await ValuesAsync(binder));
    }

    /// <summary>One bad collection does not cost the others, and is tried again without reading the price file again.</summary>
    [Fact]
    public async Task ACollectionThatFailsIsTriedAgainOnItsOwn()
    {
        var bad = _bench.AddCollection(December(19));
        _bench.Change(bad, December(19), A, regular: 1);
        var good = _bench.AddCollection(December(19));
        _bench.Change(good, December(19), A, regular: 1);
        void Sql(string sql) => _bench.With(db => db.Database.ExecuteSqlRaw(sql));
        Sql($"CREATE TRIGGER refuse BEFORE INSERT ON CollectionValueSnapshots WHEN NEW.CollectionId = '{bad.Id.ToString().ToUpperInvariant()}' BEGIN SELECT RAISE(ABORT, 'refused'); END");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(_bench.RunAsync);

        Assert.Equal("The value of 1 collections could not be filled.", failure.Message);
        Assert.Equal((0, 2), (_bench.Values(bad).Count, _bench.Values(good).Count));
        Sql("DROP TRIGGER refuse");
        File.Delete(Path.Combine(_bench.Folder, "AllPrices.json.gz"));
        Assert.Equal([(19, 0.19m, 1), (20, 0.20m, 1)], await ValuesAsync(bad));
    }
}

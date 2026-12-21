using Microsoft.EntityFrameworkCore;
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

        var ids = _bench.Values(binder).Select(v => v.Id).ToList();
        File.Delete(Path.Combine(_bench.Folder, "progress.json")); // everything is looked at again
        await _bench.RunAsync();
        Assert.Equal(ids, _bench.Values(binder).Select(v => v.Id));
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

    /// <summary>A change without an event: the counts no longer add up, so only the days after it are known.</summary>
    [Fact]
    public async Task ChangesNobodyRecordedLeaveTheDaysBeforeThemOut()
    {
        var binder = _bench.AddCollection(December(15));
        _bench.Change(binder, December(15), A, regular: 1);
        _bench.Change(binder, December(18), A, regular: 1, record: false);

        Assert.Equal([(18, 0.36m, 2), (19, 0.38m, 2), (20, 0.40m, 2)], await ValuesAsync(binder));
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

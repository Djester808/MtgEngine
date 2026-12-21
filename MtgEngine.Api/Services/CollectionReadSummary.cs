using System.Globalization;
using MtgEngine.Api.Dtos;
namespace MtgEngine.Api.Services;

/// <summary>
/// The whole-collection totals and the ten Insights sections. Every list has a total order, ending
/// in the label or the card's ids, so two builds over the same rows in another order answer alike.
/// </summary>
public static class CollectionReadSummary
{
    private const int MaxLabels = 10;
    private const int MaxMoversEachWay = 5;
    private const int MaxMonths = 12;
    private const string Unknown = "Unknown";
    private const string Colorless = "Colorless";
    private const string Multicolor = "Multicolor";
    private const string Tail = "Other";

    public static (CollectionValuation, CollectionInsightDto[]) Build(CollectionCardDto[] rows)
    {
        Tally curve = new(), colors = new(), types = new(), rarities = new(), sets = new(), finishes = new(),
            identities = new(), buckets = new(), months = new();
        var printings = new Dictionary<(string OracleId, string? ScryfallId), PrintingTotals>();
        decimal value = 0;
        int copies = 0, priced = 0, lands = 0;
        foreach (var row in rows)
        {
            var count = CollectionReadService.Copies(row);
            if (count <= 0)
                continue;
            copies += count;
            var card = row.CardDetails;
            var rowValue = 0m;
            foreach (var finish in CollectionFinishData.Finishes)
            {
                var quantity = CollectionReadService.Quantity(row, finish);
                if (quantity <= 0)
                    continue;
                row.FinishData.TryGetValue(finish, out var data);
                months.Add((data?.AddedAt ?? row.AddedAt).ToString("yyyy-MM", CultureInfo.InvariantCulture), quantity);
                var price = finish == "foil" ? card?.Prices?.UsdFoil : finish == "etched" ? card?.Prices?.UsdEtched : card?.Prices?.Usd;
                var finishValue = quantity * (price ?? 0);
                finishes.Add(finish == "nonfoil" ? "Nonfoil" : finish == "foil" ? "Foil" : "Etched", quantity, finishValue);
                if (card is null || price is not { } market)
                    continue;
                rowValue += finishValue;
                priced += quantity;
                var original = data is not null ? data.PriceAtAdd : finish == "foil" ? row.PriceUsdFoilAtAdd : finish == "etched" ? row.PriceUsdEtchedAtAdd : row.PriceUsdAtAdd;
                var key = (row.OracleId, row.ScryfallId);
                if (!printings.TryGetValue(key, out var printing))
                    printings[key] = printing = new(row.OracleId, row.ScryfallId, card);
                printing.Add(quantity, market, original);
            }
            value += rowValue;
            curve.Add(card is null ? Unknown : card.ManaValue >= 14 ? "14+" : card.ManaValue.ToString(CultureInfo.InvariantCulture), count, rowValue);
            if (card is { ManaValue: 0 } && card.CardTypes.Contains(CardTypeDto.Land))
                lands += count;
            var printed = card?.Colors ?? card?.ManaCost.Where(c => "WUBRG".Contains(c)).Distinct().Select(c => Enum.Parse<ManaColorDto>(c.ToString())).ToArray() ?? [];
            colors.Add(ColorBucket(printed), count);
            foreach (var type in card?.CardTypes.Select(t => t.ToString()).DefaultIfEmpty(Unknown) ?? [Unknown])
                types.Add(type, count, rowValue);
            rarities.Add(card?.Rarity ?? Unknown, count, rowValue);
            sets.Add(card?.SetCode?.ToUpperInvariant() ?? Unknown, count, rowValue);
            // A card with no details has no known identity. It counts as colorless here because the
            // C filter matches it (CollectionReadService.ColorsMatch), so the two always agree.
            var identity = card?.ColorIdentity ?? [];
            identities.Add(identity.Length > 0 ? string.Concat(identity) : Colorless, count);
            buckets.Add(ColorBucket(identity), count, rowValue);
        }

        CollectionInsightDto Ranked(string title, Tally tally)
        {
            var (points, tail) = Cut(tally.Counts);
            return Section(title, points) with { TailLabels = tail };
        }
        CollectionValueSeries Series(CollectionInsightPoint[] points, int? tail = null) => new(points, tail, priced, copies - priced);
        CollectionInsightDto RankedWithValue(string title, Tally tally)
        {
            var (points, tail) = Cut(tally.Values);
            return Ranked(title, tally) with { ValueSeries = Series(points, tail) };
        }

        string[] identityBuckets = ["W", "U", "B", "R", "G", Colorless, Multicolor];
        var cards = printings.Values.GroupBy(p => p.OracleId).Select(CardTotals.From).ToArray();
        var valuable = Largest(cards.Where(c => c.Value > 0), c => c.Value).Take(MaxLabels).Select(c => c.Point(c.Value, c.Priced)).ToArray();
        var movers = Largest(cards.Where(c => c.Change != 0), c => c.Change).Select(c => c.Point(c.Change, c.Tracked)).ToArray();
        return (new(value, priced, copies),
        [
            Section("Mana curve", ByManaValue(curve.Counts)) with { Lands = lands, ValueSeries = Series(ByManaValue(curve.Values)) },
            Ranked("Colors", colors),
            RankedWithValue("Types", types),
            RankedWithValue("Rarity", rarities),
            RankedWithValue("Sets", sets),
            RankedWithValue("Finish", finishes),
            Ranked("Color identity", identities) with
            {
                Buckets = [.. identityBuckets.Select(b => new CollectionInsightPoint(b, buckets.Copies(b)))],
                ValueSeries = Series([.. identityBuckets.Select(b => new CollectionInsightPoint(b, buckets.Value(b)))]),
            },
            Section("Most valuable", valuable, money: true),
            Section("Movers since added", movers.Take(MaxLabels).ToArray(), money: true) with
            {
                Gains = movers.Where(p => p.Value > 0).Take(MaxMoversEachWay).ToArray(),
                Losses = movers.Where(p => p.Value < 0).Take(MaxMoversEachWay).ToArray(),
            },
            Section("Acquisitions", months.Counts.OrderBy(p => p.Label, StringComparer.Ordinal).TakeLast(MaxMonths).ToArray()),
        ]);
    }

    private static CollectionInsightDto Section(string title, CollectionInsightPoint[] points, bool money = false) =>
        new(title, money, points, Math.Max(1, points.Select(p => Math.Abs(p.Value)).DefaultIfEmpty().Max()));

    private static string ColorBucket(ManaColorDto[] colors) =>
        colors.Length > 1 ? Multicolor : colors.Length == 0 ? Colorless : colors[0].ToString();

    private static CollectionInsightPoint[] ByManaValue(IEnumerable<CollectionInsightPoint> points) =>
        points.OrderBy(p => int.TryParse(p.Label.TrimEnd('+'), out var n) ? n : int.MaxValue).ToArray();

    /// <summary>The largest labels, then one point for the rest and how many labels it holds. The
    /// count is what tells that point from the card type "Other"; null means nothing was cut.</summary>
    private static (CollectionInsightPoint[] Points, int? TailLabels) Cut(IEnumerable<CollectionInsightPoint> points)
    {
        var ranked = points.OrderByDescending(p => p.Value).ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Label, StringComparer.Ordinal).ToArray();
        return ranked.Length <= MaxLabels
            ? (ranked, null)
            : ([.. ranked.Take(MaxLabels), new(Tail, ranked.Skip(MaxLabels).Sum(p => p.Value))], ranked.Length - MaxLabels);
    }

    private static IEnumerable<CardTotals> Largest(IEnumerable<CardTotals> cards, Func<CardTotals, decimal> amount) =>
        cards.OrderByDescending(c => Math.Abs(amount(c))).ThenBy(c => c.Shown.Card.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Shown.OracleId, StringComparer.Ordinal);

    /// <summary>Copies and dollars per label of one chart.</summary>
    private sealed class Tally
    {
        private readonly Dictionary<string, (int Copies, decimal Value)> _labels = [];

        public void Add(string label, int copies, decimal value = 0)
        {
            var sum = _labels.GetValueOrDefault(label);
            _labels[label] = (sum.Copies + copies, sum.Value + value);
        }

        public int Copies(string label) => _labels.GetValueOrDefault(label).Copies;
        public decimal Value(string label) => _labels.GetValueOrDefault(label).Value;
        public IEnumerable<CollectionInsightPoint> Counts => _labels.Select(l => new CollectionInsightPoint(l.Key, l.Value.Copies));
        public IEnumerable<CollectionInsightPoint> Values => _labels.Where(l => l.Value.Value > 0).Select(l => new CollectionInsightPoint(l.Key, l.Value.Value));
    }

    /// <summary>The priced copies of one printing, over every row, finish and language that holds it.</summary>
    private sealed class PrintingTotals(string oracleId, string? scryfallId, CardDto card)
    {
        public string OracleId { get; } = oracleId;
        public string? ScryfallId { get; } = scryfallId;
        public CardDto Card { get; } = card;
        public decimal Value { get; private set; }
        public int Priced { get; private set; }
        public decimal Change { get; private set; }
        public int Tracked { get; private set; }

        public void Add(int quantity, decimal market, decimal? original)
        {
            Value += quantity * market;
            Priced += quantity;
            if (original is not { } baseline)
                return;
            Change += quantity * (market - baseline);
            Tracked += quantity;
        }
    }

    /// <summary>One card over all its printings, shown as the printing that adds the most value. On a
    /// tie a row that names its printing wins, then the lowest Scryfall id.</summary>
    private sealed record CardTotals(PrintingTotals Shown, decimal Value, int Priced, decimal Change, int Tracked)
    {
        public static CardTotals From(IEnumerable<PrintingTotals> printings) => new(
            // mutation-gate equivalent `printings.OrderByDescending(p => p.Value).ThenBy(p => p.ScryfallId is null).ThenBy(p => p.ScryfallId, StringComparer.Ordinal).FirstOrDefault`: a GroupBy group is never empty.
            printings.OrderByDescending(p => p.Value).ThenBy(p => p.ScryfallId is null).ThenBy(p => p.ScryfallId, StringComparer.Ordinal).First(),
            printings.Sum(p => p.Value), printings.Sum(p => p.Priced), printings.Sum(p => p.Change), printings.Sum(p => p.Tracked));

        public CollectionInsightPoint Point(decimal amount, int copies) => new(Shown.Card.Name, amount)
        {
            OracleId = Shown.OracleId,
            ScryfallId = Shown.ScryfallId,
            ArtUri = Shown.Card.ImageUriArtCrop,
            Copies = copies,
        };
    }
}

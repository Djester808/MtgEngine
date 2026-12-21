using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The Insights payload the redesign reads (#753): card points, tails, identity buckets, lands, the
/// dollar series, matching copies, and one build per snapshot. The mixed binder below holds every
/// rarity, all three finishes, two printings of one card, two-type cards, a card with no price, one
/// priced at zero, one with no details and one row with no copies.
/// </summary>
public sealed class CollectionInsightsTests
{
    private static readonly DateTime Added = new(2026, 11, 3);

    private static CollectionCardDto Row(string oracle, int nonfoil = 0, int foil = 0, int etched = 0, CardDto? card = null,
        string? printing = null, decimal? paid = null) => new()
        {
            Id = Guid.NewGuid(),
            OracleId = oracle,
            ScryfallId = printing,
            Quantity = nonfoil,
            QuantityFoil = foil,
            QuantityEtched = etched,
            AddedAt = Added,
            PriceUsdAtAdd = paid,
            PriceUsdEtchedAtAdd = paid,
            CardDetails = card,
        };

    private static CardDto Card(string name, string identity, int manaValue, string rarity, string set, CardTypeDto[] types,
        decimal? usd = null, decimal? foil = null, decimal? etched = null) => new()
        {
            Name = name,
            ColorIdentity = identity.Select(c => Enum.Parse<ManaColorDto>(c.ToString())).ToArray(),
            ManaValue = manaValue,
            Rarity = rarity,
            SetCode = set,
            CardTypes = types,
            ImageUriArtCrop = $"https://art.test/{set}/{name}",
            Prices = usd is null && foil is null && etched is null ? null : new() { Usd = usd, UsdFoil = foil, UsdEtched = etched },
        };

    private static CollectionDetailDto Mixed() => new()
    {
        Cards =
        [
            Row("bolt", nonfoil: 1, foil: 1, printing: "bolt-m11", card: Card("Bolt", "R", 1, "common", "m11", [CardTypeDto.Instant], usd: 2, foil: 10))
                with
            { FinishData = new() { ["foil"] = new(null, [], Added, 4) } },
            Row("bolt", nonfoil: 2, printing: "bolt-lea", paid: 60, card: Card("Bolt", "R", 1, "common", "lea", [CardTypeDto.Instant], usd: 100)),
            Row("warg", nonfoil: 5, printing: "warg-hob", paid: 1.5m, card: Card("Warg", "BG", 4, "uncommon", "hob", [CardTypeDto.Creature], usd: 1)),
            Row("arbor", etched: 1, printing: "arbor-fut", paid: 10, card: Card("Arbor", "G", 0, "uncommon", "fut", [CardTypeDto.Creature, CardTypeDto.Land], etched: 7)),
            Row("wastes", nonfoil: 3, foil: 1, paid: 0.5m, card: Card("Wastes", "", 0, "common", "ogw", [CardTypeDto.Land], usd: 0.5m)),
            Row("emrakul", foil: 1, printing: "emrakul-roe", card: Card("Emrakul", "", 15, "mythic", "roe", [CardTypeDto.Creature], foil: 50)),
            Row("angel", nonfoil: 2, card: Card("Angel", "W", 7, "special", "sld", [CardTypeDto.Creature])),
            Row("walk", nonfoil: 1, printing: "walk-vma", paid: 30, card: Card("Walk", "U", 2, "bonus", "vma", [CardTypeDto.Sorcery], usd: 30)),
            Row("scheme", nonfoil: 1, card: Card("Scheme", "B", 6, "rare", "arc", [CardTypeDto.Other], usd: 0)),
            Row("lost", nonfoil: 3),
            Row("gone", card: Card("Gone", "G", 3, "rare", "zen", [CardTypeDto.Battle], usd: 999)),
        ],
    };

    private static CollectionDetailDto With(CollectionDetailDto binder, params CollectionCardDto[] more) =>
        binder with { Cards = [.. binder.Cards, .. more] };

    private static CollectionInsightDto Section(CollectionDetailDto binder, string title) =>
        CollectionReadService.Summarize(binder).Insights.Single(s => s.Title == title);

    private static string[] Text(IEnumerable<CollectionInsightPoint> points) =>
        points.Select(p => FormattableString.Invariant($"{p.Label} {p.Value:0.##}")).ToArray();

    private static string[] CardText(IEnumerable<CollectionInsightPoint> points) =>
        points.Select(p => FormattableString.Invariant($"{p.Label} {p.Value:0.##} x{p.Copies} {p.OracleId} {p.ScryfallId ?? "-"} {p.ArtUri}")).ToArray();

    [Fact]
    public void The_ten_sections_keep_their_titles_order_and_count_points()
    {
        var sections = CollectionReadService.Summarize(Mixed()).Insights;

        Assert.Equal(["Mana curve", "Colors", "Types", "Rarity", "Sets", "Finish", "Color identity", "Most valuable", "Movers since added", "Acquisitions"],
            sections.Select(s => s.Title));
        Assert.Equal(["Most valuable", "Movers since added"], sections.Where(s => s.Money).Select(s => s.Title));
        Assert.Equal(["0 5", "1 4", "2 1", "4 5", "6 1", "7 2", "14+ 1", "Unknown 3"], Text(sections[0].Points));
        Assert.Equal(["Creature 9", "Land 5", "Instant 4", "Unknown 3", "Other 1", "Sorcery 1"], Text(sections[2].Points));
        Assert.Equal(["common 8", "uncommon 6", "Unknown 3", "special 2", "bonus 1", "mythic 1", "rare 1"], Text(sections[3].Points));
        // Ten labels is the most a section lists before it cuts, so this one has no tail.
        Assert.Equal(["HOB 5", "OGW 4", "Unknown 3", "LEA 2", "M11 2", "SLD 2", "ARC 1", "FUT 1", "ROE 1", "VMA 1"], Text(sections[4].Points));
        Assert.Null(sections[4].TailLabels);
        Assert.Equal(["Nonfoil 18", "Foil 3", "Etched 1"], Text(sections[5].Points));
        Assert.Equal(["Colorless 8", "BG 5", "R 4", "W 2", "B 1", "G 1", "U 1"], Text(sections[6].Points));
        Assert.Equal(["2026-11 22"], Text(sections[9].Points));
        Assert.Equal([5m + 4, 212m, 86m], new[] { sections[2].Max, sections[7].Max, sections[8].Max });
    }

    [Fact]
    public void Printed_colors_come_from_the_mana_cost_when_the_card_lists_none()
    {
        var binder = new CollectionDetailDto
        {
            Cards =
            [
                Row("a", 1, card: new CardDto { ManaCost = "{1}{G}{G}" }),
                Row("b", 2, card: new CardDto { ManaCost = "{B}{G}" }),
                Row("c", 3, card: new CardDto { ManaCost = "{B}{G}", Colors = [ManaColorDto.U] }),
                Row("d", 4, card: new CardDto { ManaCost = "{4}" }),
            ],
        };

        Assert.Equal(["Colorless 4", "U 3", "Multicolor 2", "G 1"], Text(Section(binder, "Colors").Points));
    }

    [Fact]
    public void Lands_are_the_land_copies_counted_at_mana_value_zero()
    {
        var binder = With(Mixed(),
            Row("mox", 7, card: Card("Mox", "", 0, "rare", "lea", [CardTypeDto.Artifact])),
            Row("mdfc", 9, card: Card("Turn // Land", "G", 3, "rare", "znr", [CardTypeDto.Land])));

        Assert.Equal(5, Section(binder, "Mana curve").Lands);
    }

    [Fact]
    public void Color_identity_sends_all_seven_buckets_in_a_fixed_order_even_when_empty()
    {
        var section = Section(Mixed(), "Color identity");

        Assert.Equal(["W 2", "U 1", "B 1", "R 4", "G 1", "Colorless 8", "Multicolor 5"], Text(section.Buckets!));
        Assert.Equal(["W 0", "U 30", "B 0", "R 212", "G 7", "Colorless 51.5", "Multicolor 5"], Text(section.ValueSeries!.Points));
        Assert.Equal(["W 0", "U 0", "B 0", "R 0", "G 0", "Colorless 0", "Multicolor 0"], Text(Section(new(), "Color identity").Buckets!));
    }

    [Theory]
    [InlineData("Mana curve", "0 8.5,1 212,2 30,4 5,14+ 50")]
    [InlineData("Rarity", "common 213.5,mythic 50,bonus 30,uncommon 12")]
    [InlineData("Sets", "LEA 200,ROE 50,VMA 30,M11 12,FUT 7,HOB 5,OGW 1.5")]
    [InlineData("Finish", "Nonfoil 238.5,Foil 60,Etched 7")]
    [InlineData("Color identity", "W 0,U 30,B 0,R 212,G 7,Colorless 51.5,Multicolor 5")]
    public void Each_value_series_adds_up_to_the_header_total(string title, string expected)
    {
        var binder = Mixed();
        var series = Section(binder, title).ValueSeries!;

        Assert.Equal(expected.Split(','), Text(series.Points));
        Assert.Equal(new CollectionValuation(305.5m, 16, 22), CollectionReadService.Summarize(binder).Valuation);
        Assert.Equal(305.5m, series.Points.Sum(p => p.Value));
        Assert.Equal((16, 6), (series.Priced, series.Unpriced));
        Assert.Null(series.TailLabels);
    }

    [Fact]
    public void A_two_type_card_puts_its_value_in_both_types()
    {
        Assert.Equal(["Instant 212", "Creature 62", "Sorcery 30", "Land 8.5"], Text(Section(Mixed(), "Types").ValueSeries!.Points));
    }

    [Fact]
    public void Top_sets_by_value_have_their_own_order_cut_and_tail()
    {
        // S01 holds 13 copies at $1.01, S13 one copy at $13.13: the two rankings run in opposite directions.
        var binder = new CollectionDetailDto
        {
            Cards = Enumerable.Range(1, 13).Select(i =>
                Row($"o{i}", 14 - i, card: Card($"C{i}", "W", 1, "common", $"s{i:D2}", [CardTypeDto.Instant], usd: i * i * 1.01m))).ToArray(),
        };
        var section = Section(binder, "Sets");
        var series = section.ValueSeries!;

        Assert.Equal(["S01 13", "S02 12", "S03 11", "S04 10", "S05 9", "S06 8", "S07 7", "S08 6", "S09 5", "S10 4", "Other 6"], Text(section.Points));
        Assert.Equal(3, section.TailLabels);
        Assert.Equal(["S09", "S10", "S08", "S11", "S07", "S06", "S12", "S05", "S13", "S04", "Other"], series.Points.Select(p => p.Label));
        Assert.Equal(3, series.TailLabels);
        Assert.Equal((13 * 1 + 12 * 4 + 11 * 9) * 1.01m, series.Points[^1].Value);
        Assert.Equal(CollectionReadService.Summarize(binder).Valuation.Value, series.Points.Sum(p => p.Value));
    }

    [Fact]
    public void The_card_type_Other_is_not_the_tail()
    {
        // Eleven types: "Other" is a real type with the most copies, and Token is the one label cut.
        var binder = new CollectionDetailDto
        {
            Cards = Enum.GetValues<CardTypeDto>().Select(t =>
                Row($"o-{t}", t == CardTypeDto.Other ? 9 : t == CardTypeDto.Token ? 1 : 2, card: Card($"{t}", "", 1, "common", "one", [t]))).ToArray(),
        };
        var section = Section(binder, "Types");

        Assert.Equal(11, section.Points.Length);
        Assert.Equal(("Other", 9m), (section.Points[0].Label, section.Points[0].Value));
        Assert.Equal(("Other", 1m), (section.Points[^1].Label, section.Points[^1].Value));
        Assert.Equal(1, section.TailLabels);
    }

    [Fact]
    public void Most_valuable_shows_one_point_per_card_with_the_printing_worth_more()
    {
        Assert.Equal(
            [
                "Bolt 212 x4 bolt bolt-lea https://art.test/lea/Bolt",
                "Emrakul 50 x1 emrakul emrakul-roe https://art.test/roe/Emrakul",
                "Walk 30 x1 walk walk-vma https://art.test/vma/Walk",
                "Arbor 7 x1 arbor arbor-fut https://art.test/fut/Arbor",
                "Warg 5 x5 warg warg-hob https://art.test/hob/Warg",
                // The foil copy has no price, so the amount covers three of the four copies.
                "Wastes 1.5 x3 wastes - https://art.test/ogw/Wastes",
            ],
            CardText(Section(Mixed(), "Most valuable").Points));
    }

    [Fact]
    public void Cards_worth_the_same_go_by_name_and_two_cards_with_one_name_stay_apart_by_oracle_id()
    {
        var binder = new CollectionDetailDto
        {
            Cards =
            [
                Row("m", 1, card: Card("Zebra", "", 1, "common", "one", [], usd: 3)),
                Row("z", 1, card: Card("Twin", "", 1, "common", "one", [], usd: 3)),
                Row("a", 1, card: Card("twin", "", 1, "common", "two", [], usd: 3)),
            ],
        };

        Assert.Equal(["a", "z", "m"], Section(binder, "Most valuable").Points.Select(p => p.OracleId));
    }

    [Theory]
    [InlineData("b", "a", "a")]
    [InlineData(null, "b", "b")]
    public void Printings_worth_the_same_are_settled_by_a_named_printing_then_the_lowest_id(string? first, string? second, string expected)
    {
        CollectionCardDto Printing(string? id) => Row("o", 1, printing: id, card: Card("Tie", "", 1, "common", "one", [], usd: 3));

        foreach (var cards in new[] { new[] { Printing(first), Printing(second) }, [Printing(second), Printing(first)] })
            Assert.Equal(expected, Assert.Single(Section(new() { Cards = cards }, "Most valuable").Points).ScryfallId);
    }

    [Fact]
    public void The_answer_does_not_depend_on_the_order_the_rows_were_read_in()
    {
        var rows = Mixed().Cards.Append(Row("upper", 2, card: Card("bolt", "R", 1, "COMMON", "lea", [CardTypeDto.Instant], usd: 106)))
            .Append(Row("lower", 6, card: Card("BOLT", "R", 1, "Common", "lea", [CardTypeDto.Instant], usd: 0))).ToArray();
        // "COMMON" and "Common" differ only in case and tie on copies.
        rows[^1] = rows[^1] with { Quantity = 2 };

        string Answer(IEnumerable<CollectionCardDto> cards) =>
            JsonSerializer.Serialize(CollectionReadService.Summarize(new() { Cards = [.. cards] }));

        Assert.Equal(Answer(rows), Answer(rows.Reverse()));
        Assert.Equal(["COMMON", "Common"], Section(new() { Cards = rows }, "Rarity").Points.Where(p => p.Value == 2).Take(2).Select(p => p.Label));
    }

    [Fact]
    public void Movers_leave_out_a_card_whose_changes_cancel()
    {
        var binder = With(Mixed(),
            Row("even", 1, printing: "up", paid: 1, card: Card("Even", "", 1, "common", "one", [], usd: 3)),
            Row("even", 1, printing: "down", paid: 5, card: Card("Even", "", 1, "common", "two", [], usd: 3)));
        var movers = Section(binder, "Movers since added");

        string[] expected =
        [
            // Three of the four Bolts have a price from when they were added. The art is the Alpha one, as in Most valuable.
            "Bolt 86 x3 bolt bolt-lea https://art.test/lea/Bolt",
            "Arbor -3 x1 arbor arbor-fut https://art.test/fut/Arbor",
            "Warg -2.5 x5 warg warg-hob https://art.test/hob/Warg",
        ];
        Assert.Equal(expected, CardText(movers.Points));
        Assert.Equal(expected[..1], CardText(movers.Gains!));
        Assert.Equal(expected[1..], CardText(movers.Losses!));
    }

    [Fact]
    public void Movers_send_five_each_way_beside_the_ten_largest_changes()
    {
        // Gains of 101 to 112 and losses of 1 to 6: the ten largest changes are all gains.
        var gains = Enumerable.Range(101, 12).Select(i => Row($"g{i}", 1, paid: 0, card: Card($"G{i}", "", 1, "common", "one", [], usd: i)));
        var losses = Enumerable.Range(1, 6).Select(i => Row($"l{i}", 1, paid: 10 + i, card: Card($"L{i}", "", 1, "common", "one", [], usd: 10)));
        var movers = Section(new() { Cards = [.. gains, .. losses] }, "Movers since added");

        Assert.Equal(["G112 112", "G111 111", "G110 110", "G109 109", "G108 108", "G107 107", "G106 106", "G105 105", "G104 104", "G103 103"], Text(movers.Points));
        Assert.Equal(["G112 112", "G111 111", "G110 110", "G109 109", "G108 108"], Text(movers.Gains!));
        Assert.Equal(["L6 -6", "L5 -5", "L4 -4", "L3 -3", "L2 -2"], Text(movers.Losses!));
    }

    [Fact]
    public void Each_finish_is_compared_with_its_own_price_at_add()
    {
        var card = Card("Three", "", 1, "common", "one", [], usd: 10, foil: 20, etched: 40);
        var binder = new CollectionDetailDto
        {
            Cards =
            [
                Row("legacy", 1, 1, 1, card) with { PriceUsdAtAdd = 9, PriceUsdFoilAtAdd = 18, PriceUsdEtchedAtAdd = 36 },
                // A stored finish entry wins over the row, also when it has no price.
                Row("stored", 1, 1, 0, card) with { PriceUsdAtAdd = 9, PriceUsdFoilAtAdd = 18, FinishData = new() { ["nonfoil"] = new(null, [], null, null), ["foil"] = new(null, [], null, 15) } },
            ],
        };

        Assert.Equal(["legacy 7 3", "stored 5 1"], Section(binder, "Movers since added").Points.Select(p => FormattableString.Invariant($"{p.OracleId} {p.Value} {p.Copies}")));
    }

    [Fact]
    public void Acquisitions_keep_the_last_twelve_months_by_each_finish_date()
    {
        var rows = Enumerable.Range(1, 12).Select(m => Row($"o{m}", m) with { AddedAt = new DateTime(2025, m, 1) }).ToList();
        rows.Add(Row("late", 1, 2) with { AddedAt = new DateTime(2025, 12, 5), FinishData = new() { ["foil"] = new(null, [], new DateTime(2026, 1, 9), null) } });
        var points = Section(new() { Cards = [.. rows] }, "Acquisitions").Points;

        Assert.Equal(12, points.Length);
        Assert.Equal(["2025-02 2", "2025-03 3"], Text(points.Take(2)));
        Assert.Equal(["2025-12 13", "2026-01 2"], Text(points.TakeLast(2)));
    }

    [Fact]
    public void Only_card_sections_carry_ids_and_absent_fields_stay_out_of_the_json()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(CollectionReadService.Summarize(Mixed()).Insights, JsonSerializerOptions.Web));
        string[] Fields(int section) => json.RootElement[section].EnumerateObject().Select(p => p.Name).ToArray();
        string[] PointFields(int section) => json.RootElement[section].GetProperty("points")[0].EnumerateObject().Select(p => p.Name).ToArray();

        string[] always = ["title", "money", "points", "max"];
        Assert.Equal([.. always, "lands", "valueSeries"], Fields(0));
        Assert.Equal(always, Fields(1));
        Assert.Equal([.. always, "valueSeries"], Fields(4));
        Assert.Equal([.. always, "buckets", "valueSeries"], Fields(6));
        Assert.Equal(always, Fields(7));
        Assert.Equal([.. always, "gains", "losses"], Fields(8));
        Assert.Equal(["label", "value"], PointFields(4));
        Assert.Equal(["label", "value", "oracleId", "scryfallId", "artUri", "copies"], PointFields(7));
        Assert.Equal(["points", "priced", "unpriced"], json.RootElement[0].GetProperty("valueSeries").EnumerateObject().Select(p => p.Name));
    }

    // ---- the filters agree with the charts ----

    private static CollectionPageData Page(CollectionDetailDto binder, CollectionPageQuery query) => CollectionReadService.Project(binder, query).PageData!;

    [Fact]
    public void Every_mark_filters_to_the_copies_it_counts()
    {
        var binder = Mixed();
        void Agrees(string title, CollectionInsightPoint point, CollectionPageQuery query) =>
            Assert.True(point.Value == Page(binder, query).MatchingCopies, $"{title} {point.Label}: {point.Value} != {Page(binder, query).MatchingCopies}");

        foreach (var bucket in Section(binder, "Color identity").Buckets!)
            Agrees("Color identity", bucket, new() { Colors = [bucket.Label == "Colorless" ? "C" : bucket.Label == "Multicolor" ? "M" : bucket.Label] });
        foreach (var type in Section(binder, "Types").Points.Where(p => p.Label != "Unknown"))
            Agrees("Types", type, new() { Types = [type.Label] });
        foreach (var rarity in Section(binder, "Rarity").Points.Where(p => p.Label != "Unknown"))
            Agrees("Rarity", rarity, new() { Rarities = [rarity.Label] });
        foreach (var set in Section(binder, "Sets").Points.Where(p => p.Label != "Unknown"))
            Agrees("Sets", set, new() { Set = set.Label });
        foreach (var finish in Section(binder, "Finish").Points)
            Agrees("Finish", finish, new() { Finish = finish.Label });
        foreach (var cost in Section(binder, "Mana curve").Points.Where(p => p.Label is not ("14+" or "Unknown")))
            Agrees("Mana curve", cost, new() { Cmc = cost.Label });
    }

    [Theory]
    [InlineData("0", 5)] // Two lands. The card with no details is Unknown on the curve, so it is not here.
    [InlineData("6", 1)]
    [InlineData("7", 2)]
    [InlineData("6+", 4)]
    [InlineData("7+", 3)]
    [InlineData("8+", 0)]
    public void The_mana_value_filter_takes_exact_values_and_open_ends(string cmc, int copies)
    {
        Assert.Equal(copies, Page(Mixed(), new() { Cmc = cmc }).MatchingCopies);
    }

    [Theory]
    [InlineData(null, null, null, 6)]
    [InlineData("foil", null, null, 1)]
    [InlineData("nonfoil", null, null, 3)]
    [InlineData(null, "LP", null, 3)]
    [InlineData(null, "NM", null, 3)]
    [InlineData(null, null, "trade", 4)]
    [InlineData(null, "LP", "trade", 1)]
    [InlineData("etched", "LP", null, 2)]
    [InlineData("foil", "NM", null, 0)]
    [InlineData("foil", "LP", "TRADE", 1)]
    public void Matching_copies_count_only_the_finishes_that_pass_all_three_filters(string? finish, string? condition, string? tag, int copies)
    {
        // Nonfoil has no entry of its own, so it reads the row: NM and "trade". Etched is LP and tagged "keep".
        var binder = new CollectionDetailDto
        {
            Cards =
            [
                Row("mixed", 3, 1, 2, card: Card("Mixed", "", 1, "common", "one", [])) with
                {
                    Condition = "NM",
                    Tags = ["trade"],
                    FinishData = new() { ["foil"] = new("LP", ["trade"], null, null), ["etched"] = new("LP", ["keep"], null, null) },
                },
            ],
        };
        var page = Page(binder, new() { Finish = finish, Condition = condition, Tag = tag });

        Assert.Equal(copies, page.MatchingCopies);
        Assert.Equal(copies > 0 ? 1 : 0, page.Total);
    }

    [Fact]
    public void Matching_copies_cover_every_page_and_are_zero_when_the_search_fails()
    {
        var binder = new CollectionDetailDto { Cards = Enumerable.Range(0, 45).Select(i => Row($"o{i}", 2, card: Card($"C{i:D2}", "", 1, "common", "one", []))).ToArray() };
        var page = Page(binder, new() { Page = 2, PageSize = 20 });

        Assert.Equal((45, 90), (page.Total, page.MatchingCopies));
        Assert.Equal(0, Page(binder, new() { Query = "[", Regex = true }).MatchingCopies);
    }

    // ---- one build per snapshot ----

    /// <summary>Counts reads of a row's finish metadata. A build reads it once for a row that holds one
    /// finish, and a page that filters the row out by language reads it never, so this is the build count.</summary>
    private sealed class BuildCounter(int delayMs = 0) : IEqualityComparer<string>
    {
        private int _builds;
        public int Builds => _builds;
        public bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);
        public int GetHashCode(string value)
        {
            Interlocked.Increment(ref _builds);
            Thread.Sleep(delayMs);
            return value.GetHashCode(StringComparison.Ordinal);
        }

        public CollectionDetailDto Binder(decimal price)
        {
            var finishes = new Dictionary<string, CollectionFinishSummary>(this) { ["foil"] = new(null, [], Added, 1) };
            _builds = 0; // Filling the dictionary hashed once.
            return new() { Cards = [Row("one", 1, card: Card("One", "", 1, "common", "one", [], usd: price)) with { FinishData = finishes }] };
        }
    }

    private sealed class Reader(Func<string, CollectionDetailDto> read) : ICollectionReader
    {
        public Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct = default) =>
            Task.FromResult<CollectionDetailDto?>(read(userId));
    }

    private sealed class Lookup : StubScryfallService { public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) => Task.FromResult<CardDefinition?>(null); }

    private static readonly CollectionPageQuery NoRows = new() { Language = "none" };

    [Fact]
    public async Task Page_turns_on_one_snapshot_build_the_summary_once_and_a_card_change_builds_it_again()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var mine = new Collection("owner", "Mine");
        var theirs = new Collection("other", "Theirs");
        db.Collections.AddRange(mine, theirs);
        await db.SaveChangesAsync();
        using var cache = new CollectionReadCache();
        var counter = new BuildCounter();
        var other = new BuildCounter();
        var price = 5m;
        var service = new CollectionReadService(db, new Reader(user => user == "owner" ? counter.Binder(price) : other.Binder(70)), new Lookup(), cache);

        var first = await service.PageAsync(mine.Id, "owner", NoRows, default);
        var second = await service.PageAsync(mine.Id, "owner", NoRows with { Page = 2 }, default);
        var summary = await service.SummaryAsync(mine.Id, "owner", default);

        Assert.Equal(1, counter.Builds);
        Assert.Equal([5m, 5m, 5m], new[] { first!.PageData!.Valuation.Value, second!.PageData!.Valuation.Value, summary!.Valuation.Value });
        Assert.Equal(70m, (await service.SummaryAsync(theirs.Id, "other", default))!.Valuation.Value);
        Assert.Null(await service.SummaryAsync(mine.Id, "other", default));

        price = 8m;
        mine.UpdatedAt = mine.UpdatedAt.AddSeconds(1);
        await db.SaveChangesAsync();

        Assert.Equal(8m, (await service.PageAsync(mine.Id, "owner", NoRows, default))!.PageData!.Valuation.Value);
        Assert.Equal(1, counter.Builds); // One for the new snapshot: Binder starts the count again.
    }

    [Fact]
    public void Concurrent_first_readers_share_one_build()
    {
        var counter = new BuildCounter(delayMs: 100);
        var binder = counter.Binder(5);
        using var start = new Barrier(8);
        var answers = new CollectionSummaryDto[8];
        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            answers[i] = CollectionReadService.Summarize(binder);
        })).ToArray();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();

        Assert.Equal(1, counter.Builds);
        Assert.All(answers, a => Assert.Same(answers[0], a));
    }

    [Fact]
    public void A_dropped_snapshot_takes_its_summary_with_it()
    {
        var (snapshot, insights) = SummarizeAndDrop();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(snapshot.IsAlive, "the snapshot is still held");
        Assert.False(insights.IsAlive, "the summary is still held");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Snapshot, WeakReference Insights) SummarizeAndDrop()
    {
        var binder = Mixed();
        return (new(binder), new(CollectionReadService.Summarize(binder).Insights));
    }
}

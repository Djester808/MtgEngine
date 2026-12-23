using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Commander deck construction, rule by rule, from MtgEngine.Api/Knowledge/comprehensive-rules.txt
/// (CR 903.3–903.5, 702.124, 113.6n). Each test names the rule it holds.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class CommanderDeckLegalityTests
{
    private static readonly CardDefinition Leader = Card("leader", CardType.Creature, ["Legendary"], [ManaColor.Red]);
    private static readonly CardDefinition Mountain = Card("Mountain", CardType.Land, ["Basic"], [ManaColor.Red], subtypes: ["Mountain"]);

    // Oracle text as Scryfall publishes it.
    private static readonly CardDefinition RelentlessRats = Card("Relentless Rats", CardType.Creature, colors: [ManaColor.Black],
        text: "This creature gets +1/+1 for each other creature on the battlefield named Relentless Rats.\nA deck can have any number of cards named Relentless Rats.");
    private static readonly CardDefinition SevenDwarves = Card("Seven Dwarves", CardType.Creature, colors: [ManaColor.Red],
        text: "This creature gets +1/+1 for each other creature you control named Seven Dwarves.\nA deck can have up to seven cards named Seven Dwarves.");

    private static DeckLegalityDto Judge(IReadOnlyList<DeckLegalityEntry> main, string? commander, string? partner) =>
        DeckLegality.Commander.Evaluate(main, [], commander, partner);

    private static DeckLegalityDto Evaluate(IEnumerable<(CardDefinition? Card, int Copies)> deck, string? commander = "leader", string? partner = null) =>
        Judge([.. deck.Select((e, i) => new DeckLegalityEntry(e.Card?.OracleId ?? $"unresolved-{i}", e.Card, e.Copies))], commander, partner);

    private static (CardDefinition?, int)[] LeaderDeck(params (CardDefinition? Card, int Copies)[] rest) =>
        [(Leader, 1), .. rest, (Mountain, 99 - rest.Sum(e => e.Copies))];

    private static CardLegalityIssue[] IssuesOf(DeckLegalityDto legality, string oracleId) =>
        legality.Cards.SingleOrDefault(c => c.OracleId == oracleId)?.Issues ?? [];

    [Fact]
    public void A_hundred_card_deck_with_an_eligible_commander_and_basic_lands_is_legal()
    {
        var legality = Evaluate(LeaderDeck());

        Assert.True(legality.IsLegal);
        Assert.Equal(100, legality.CardCount);
        Assert.Empty(legality.Issues);
        Assert.Empty(legality.Cards);
    }

    [Theory] // CR 903.5a: exactly 100 cards, including its commander.
    [InlineData(98)]
    [InlineData(100)]
    public void Cr903_5a_the_deck_has_exactly_one_hundred_cards_including_the_commander(int lands)
    {
        var legality = Evaluate([(Leader, 1), (Mountain, lands)]);

        Assert.False(legality.IsLegal);
        Assert.Equal(lands + 1, legality.CardCount);
        Assert.Equal([DeckLegalityIssue.DeckSize], legality.Issues);
    }

    [Fact] // CR 903.3; with no commander the colour identity is undefined (CR 903.4f), so nothing is outside it.
    public void Cr903_3_a_deck_without_a_designated_commander_is_reported_and_colors_are_not_judged()
    {
        var blue = Card("blue", CardType.Instant, colors: [ManaColor.Blue]);

        var legality = Evaluate(LeaderDeck((blue, 1)), commander: null);

        Assert.Equal([DeckLegalityIssue.NoCommander], legality.Issues);
        Assert.Empty(legality.Cards);
    }

    [Fact] // CR 903.5a: the 100 cards include the commander.
    public void Cr903_5a_a_commander_that_is_not_in_the_deck_is_reported()
    {
        var legality = Evaluate(LeaderDeck(), commander: "somewhere-else");

        Assert.Equal([DeckLegalityIssue.CommanderNotInDeck], legality.Issues);
    }

    [Fact] // CR 903.3: the commander is a legendary creature (or a card that says it can be, CR 903.3a).
    public void Cr903_3_a_nonlegendary_creature_cannot_be_the_commander()
    {
        var creature = Card("leader", CardType.Creature, colors: [ManaColor.Red]);

        var legality = Evaluate([(creature, 1), (Mountain, 99)]);

        Assert.Equal([DeckLegalityIssue.IneligibleCommander], legality.Issues);
    }

    [Fact]
    public void Cr903_3a_a_card_that_says_it_can_be_your_commander_is_eligible()
    {
        var walker = Card("leader", CardType.Planeswalker, ["Legendary"], [ManaColor.Red], "Leader can be your commander.");

        Assert.True(Evaluate([(walker, 1), (Mountain, 99)]).IsLegal);
    }

    [Fact] // CR 702.124h, 702.124c: two partners are both in the 100 and combine their colour identities.
    public void Cr702_124_a_partner_pair_combines_its_color_identities()
    {
        var red = Card("red", CardType.Creature, ["Legendary"], [ManaColor.Red], "Partner");
        var blue = Card("blue", CardType.Creature, ["Legendary"], [ManaColor.Blue], "Partner");
        var island = Card("Island", CardType.Land, ["Basic"], [ManaColor.Blue], subtypes: ["Island"]);

        var legality = Evaluate([(red, 1), (blue, 1), (island, 1), (Mountain, 97)], "red", "blue");

        Assert.True(legality.IsLegal);
    }

    [Fact] // CR 702.124f: different partner abilities cannot be combined.
    public void Cr702_124f_an_incompatible_pair_is_reported()
    {
        var red = Card("red", CardType.Creature, ["Legendary"], [ManaColor.Red], "Partner");
        var other = Card("other", CardType.Creature, ["Legendary"], [ManaColor.Red], "Partner with someone else");

        var legality = Evaluate([(red, 1), (other, 1), (Mountain, 98)], "red", "other");

        Assert.Equal([DeckLegalityIssue.IncompatiblePair], legality.Issues);
        Assert.Empty(legality.Cards);
    }

    [Fact] // CR 903.5b: other than basic lands, each card has a different English name.
    public void Cr903_5b_a_second_copy_of_a_nonbasic_name_is_too_many()
    {
        var spell = Card("spell", CardType.Instant, colors: [ManaColor.Red]);

        var legality = Evaluate(LeaderDeck((spell, 2)));

        var card = Assert.Single(legality.Cards);
        Assert.Equal(("spell", 2), (card.Name, card.Copies));
        Assert.Equal([CardLegalityIssue.TooManyCopies], card.Issues);
    }

    [Fact] // CR 903.5b counts by name: two printings of one card are not two different cards.
    public void Cr903_5b_copies_are_counted_by_name_across_rows()
    {
        var spell = Card("spell", CardType.Instant, colors: [ManaColor.Red]);

        var legality = Judge(
            [new("leader", Leader, 1), new("spell", spell, 1), new("spell", spell, 1), new("Mountain", Mountain, 97)], "leader", null);

        Assert.Equal(2, Assert.Single(legality.Cards).Copies);
    }

    [Fact] // CR 113.6n / 101.1: "A deck can have any number of cards named ..." modifies CR 903.5b for that card.
    public void Relentless_rats_times_thirty_is_legal_in_a_black_deck()
    {
        var leader = Card("leader", CardType.Creature, ["Legendary"], [ManaColor.Black]);
        var swamp = Card("Swamp", CardType.Land, ["Basic"], [ManaColor.Black], subtypes: ["Swamp"]);

        var legality = Evaluate([(leader, 1), (RelentlessRats, 30), (swamp, 69)]);

        Assert.True(legality.IsLegal);
        Assert.Equal(100, legality.CardCount);
    }

    [Theory] // CR 113.6n: "up to seven" is a limit, not an exemption.
    [InlineData(7, false)]
    [InlineData(8, true)]
    public void Seven_dwarves_allows_seven_copies_and_no_more(int copies, bool tooMany) =>
        Assert.Equal(tooMany, IssuesOf(Evaluate(LeaderDeck((SevenDwarves, copies))), SevenDwarves.OracleId).Contains(CardLegalityIssue.TooManyCopies));

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void A_numeric_copy_limit_is_read_as_a_number(int copies, bool tooMany)
    {
        var card = Card("numbered", CardType.Creature, text: "A deck can have up to 3 cards named numbered.");

        Assert.Equal(tooMany, IssuesOf(Evaluate(LeaderDeck((card, copies))), "numbered").Contains(CardLegalityIssue.TooManyCopies));
    }

    [Fact] // The permission belongs to the card it names; text naming another card does not lift the limit.
    public void A_copy_permission_naming_another_card_does_not_apply()
    {
        var card = Card("imitator", CardType.Creature, text: "A deck can have any number of cards named Relentless Rats.");

        Assert.Equal([CardLegalityIssue.TooManyCopies], IssuesOf(Evaluate(LeaderDeck((card, 2))), "imitator"));
    }

    [Theory] // CR 113.6n: printed limits are words ("up to seven", Seven Dwarves; "up to nine", Nazgûl).
    [InlineData("two", 2)]
    [InlineData("three", 3)]
    [InlineData("four", 4)]
    [InlineData("five", 5)]
    [InlineData("six", 6)]
    [InlineData("seven", 7)]
    [InlineData("eight", 8)]
    [InlineData("nine", 9)]
    [InlineData("ten", 10)]
    public void A_copy_limit_written_as_a_word_allows_that_many_and_no_more(string word, int limit)
    {
        var card = Card("worded", CardType.Creature, text: $"A deck can have up to {word} cards named worded.");

        Assert.Empty(IssuesOf(Evaluate(LeaderDeck((card, limit))), "worded"));
        Assert.Equal([CardLegalityIssue.TooManyCopies], IssuesOf(Evaluate(LeaderDeck((card, limit + 1))), "worded"));
    }

    [Fact] // CR 903.5b: only basic lands are exempt; a nonbasic land is still one copy.
    public void Cr903_5b_a_nonbasic_land_is_still_singleton()
    {
        var tower = Card("Command Tower", CardType.Land);

        Assert.Equal([CardLegalityIssue.TooManyCopies], IssuesOf(Evaluate(LeaderDeck((tower, 2))), "Command Tower"));
    }

    [Fact] // CR 903.5b is by English name: two oracle ids that share a name share one limit.
    public void Cr903_5b_two_oracle_ids_with_one_name_share_the_limit()
    {
        var spell = Card("spell", CardType.Instant, colors: [ManaColor.Red]);

        var legality = Judge(
            [new("leader", Leader, 1), new("spell-a", spell, 1), new("spell-b", spell, 1), new("Mountain", Mountain, 97)], "leader", null);

        Assert.All(legality.Cards, card => Assert.Equal([CardLegalityIssue.TooManyCopies], card.Issues));
        Assert.Equal(2, legality.Cards.Length);
    }

    [Fact] // CR 903.5a, 702.124: both partners are among the 100; one missing is reported.
    public void Cr702_124_a_partner_that_is_not_in_the_deck_is_reported()
    {
        var red = Card("red", CardType.Creature, ["Legendary"], [ManaColor.Red], "Partner");

        var legality = Evaluate([(red, 1), (Mountain, 99)], "red", "absent");

        Assert.Equal([DeckLegalityIssue.CommanderNotInDeck], legality.Issues);
    }

    [Theory] // CR 903.5d: each basic land type stands for its colour.
    [InlineData("Plains")]
    [InlineData("Island")]
    [InlineData("Swamp")]
    [InlineData("Forest")]
    public void Cr903_5d_each_basic_land_type_outside_a_red_identity_is_reported(string type)
    {
        var land = Card($"{type} land", CardType.Land, subtypes: [type]);

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(Evaluate(LeaderDeck((land, 1))), $"{type} land"));
    }

    [Fact] // CR 903.5d: the Mountain type stands for red, so it is outside a blue identity.
    public void Cr903_5d_a_mountain_typed_land_is_outside_a_blue_identity()
    {
        var blueLeader = Card("blue leader", CardType.Creature, ["Legendary"], [ManaColor.Blue]);
        var land = Card("Mountain land", CardType.Land, subtypes: ["Mountain"]);
        var island = Card("Island", CardType.Land, ["Basic"], [ManaColor.Blue], subtypes: ["Island"]);

        var legality = Evaluate([(blueLeader, 1), (land, 1), (island, 98)], "blue leader");

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(legality, "Mountain land"));
    }

    [Fact] // CR 903.5d: a land with two basic land types needs both colours, not only one.
    public void Cr903_5d_a_dual_typed_land_needs_both_colors()
    {
        var dual = Card("Taiga-ish", CardType.Land, subtypes: ["Mountain", "Forest"]);

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(Evaluate(LeaderDeck((dual, 1))), "Taiga-ish"));
    }

    private static ManaColorDto[] OutsideOf(DeckLegalityDto legality, string oracleId) =>
        legality.Cards.Single(c => c.OracleId == oracleId).OutsideColors;

    [Fact] // CR 702.124c, 903.5c: Thrasios (G/U) + Tymna (W/B) is WUBG; Rakdos Charm (B/R) is outside by red only.
    public void Cr702_124c_outside_colors_are_measured_against_both_partners()
    {
        var thrasios = Card("Thrasios", CardType.Creature, ["Legendary"], [ManaColor.Green, ManaColor.Blue], "Partner");
        var tymna = Card("Tymna", CardType.Creature, ["Legendary"], [ManaColor.White, ManaColor.Black], "Partner");
        var charm = Card("Rakdos Charm", CardType.Instant, colors: [ManaColor.Black, ManaColor.Red]);
        var forest = Card("Forest", CardType.Land, ["Basic"], [ManaColor.Green], subtypes: ["Forest"]);

        var legality = Evaluate([(thrasios, 1), (tymna, 1), (charm, 1), (forest, 97)], "Thrasios", "Tymna");

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(legality, "Rakdos Charm"));
        Assert.Equal([ManaColorDto.R], OutsideOf(legality, "Rakdos Charm"));
    }

    [Fact] // CR 903.5c, 903.5d: identity colours and basic land types are merged, once each, in WUBRG order.
    public void Cr903_5d_outside_colors_merge_land_types_once_in_wubrg_order()
    {
        var land = Card("odd land", CardType.Land, colors: [ManaColor.Green, ManaColor.Red, ManaColor.Colorless],
            subtypes: ["Forest", "Plains", "Mountain"]);

        Assert.Equal([ManaColorDto.W, ManaColorDto.G], OutsideOf(Evaluate(LeaderDeck((land, 1))), "odd land"));
    }

    [Fact] // CR 903.5d applies to lands only, so a non-land with a land subtype adds no colour.
    public void Cr903_5d_a_non_land_subtype_adds_no_outside_color()
    {
        var spirit = Card("Island Spirit", CardType.Creature, colors: [ManaColor.Black], subtypes: ["Island"]);

        Assert.Equal([ManaColorDto.B], OutsideOf(Evaluate(LeaderDeck((spirit, 1))), "Island Spirit"));
    }

    [Fact] // A card listed for another reason (CR 100.6) has no outside colours to show.
    public void A_card_inside_the_identity_lists_no_outside_colors()
    {
        var card = Card("card", CardType.Creature, colors: [ManaColor.Red], legality: "banned");

        Assert.Empty(OutsideOf(Evaluate(LeaderDeck((card, 1))), "card"));
    }

    [Fact] // CR 903.4f: with no commander the identity is undefined, so no colour is called outside it.
    public void Cr903_4f_no_commander_lists_no_outside_colors()
    {
        var card = Card("card", CardType.Creature, colors: [ManaColor.Blue], legality: "banned");

        Assert.Empty(OutsideOf(Evaluate(LeaderDeck((card, 1)), commander: null), "card"));
    }

    [Fact] // CR 903.5c.
    public void Cr903_5c_a_card_outside_the_commanders_color_identity_is_reported()
    {
        var blue = Card("blue", CardType.Instant, colors: [ManaColor.Blue]);
        var artifact = Card("artifact", CardType.Artifact, colors: [ManaColor.Colorless]);

        var legality = Evaluate(LeaderDeck((blue, 1), (artifact, 1)));

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(legality, "blue"));
        Assert.Empty(IssuesOf(legality, "artifact"));
    }

    [Fact] // CR 903.5d: a basic land type counts even when the colour identity metadata is empty.
    public void Cr903_5d_a_basic_land_type_outside_the_identity_is_reported()
    {
        var island = Card("Island", CardType.Land, ["Basic"], subtypes: ["Island"]);
        var nonLandIsland = Card("Island Spirit", CardType.Creature, subtypes: ["Island"]);

        var legality = Evaluate(LeaderDeck((island, 1), (nonLandIsland, 1)));

        Assert.Equal([CardLegalityIssue.ColorIdentity], IssuesOf(legality, "Island"));
        Assert.Empty(IssuesOf(legality, "Island Spirit"));
    }

    [Theory] // Format legality is the format's list (CR 100.6); no card text can change it (CR 113.6n).
    [InlineData("banned", CardLegalityIssue.Banned)]
    [InlineData("not_legal", CardLegalityIssue.NotLegal)]
    [InlineData("restricted", CardLegalityIssue.NotLegal)]
    [InlineData(null, CardLegalityIssue.NotLegal)]
    public void A_card_that_is_not_legal_in_commander_is_reported(string? status, CardLegalityIssue expected)
    {
        var card = Card("card", CardType.Creature, colors: [ManaColor.Red], legality: status);

        var legality = Evaluate(LeaderDeck((card, 1)));

        Assert.False(legality.IsLegal);
        Assert.Equal([expected], IssuesOf(legality, "card"));
    }

    [Fact]
    public void Every_problem_with_one_card_is_reported_together()
    {
        var card = Card("card", CardType.Creature, colors: [ManaColor.Blue], legality: "banned");

        Assert.Equal([CardLegalityIssue.Banned, CardLegalityIssue.TooManyCopies, CardLegalityIssue.ColorIdentity],
            IssuesOf(Evaluate(LeaderDeck((card, 2))), "card"));
    }

    [Fact]
    public void An_unresolved_card_counts_toward_the_size_but_is_not_judged()
    {
        var legality = Evaluate(LeaderDeck((null, 1)));

        Assert.True(legality.IsLegal);
        Assert.Equal(100, legality.CardCount);
    }

    [Fact]
    public void An_unresolved_commander_is_in_the_deck_but_its_eligibility_and_colors_are_not_judged()
    {
        var blue = Card("blue", CardType.Instant, colors: [ManaColor.Blue]);

        var legality = Judge(
            [new("leader", null, 1), new("blue", blue, 1), new("Mountain", Mountain, 98)], "leader", null);

        Assert.True(legality.IsLegal);
    }

    private static CardDefinition Card(
        string name, CardType type, string[]? supertypes = null, ManaColor[]? colors = null, string text = "",
        string[]? subtypes = null, string? legality = "legal") => new()
        {
            OracleId = name,
            Name = name,
            CardTypes = type,
            Supertypes = supertypes ?? [],
            Subtypes = subtypes ?? [],
            ColorIdentity = colors ?? [],
            OracleText = text,
            Legalities = legality is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["commander"] = legality },
        };
}

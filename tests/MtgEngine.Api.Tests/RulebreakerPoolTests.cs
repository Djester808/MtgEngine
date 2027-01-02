using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The card pools, suggestions and scoring facts give the same answer as the deck's legality for a
/// commander whose text changes colour identity (#240), over the real catalogue reader.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class RulebreakerPoolTests : IDisposable
{
    private const string Seluma = "Rulebreaker — A deck with this commander can have Angel cards of any color identity and any basic land cards.";
    private const string Tolabow = "Rulebreaker — If Tolabow, Loch Rascal is your commander, the color identity of instant and sorcery cards in your deck can include one color of your choice not in your commander's color identity, and your deck can have any basic land cards.";

    private readonly string _dir = Directory.CreateTempSubdirectory("rulebreaker-").FullName;
    private readonly ApiFactory _api;

    public RulebreakerPoolTests() => _api = new ApiFactory(("BulkData:Directory", _dir));

    public void Dispose()
    {
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static CardDefinition Card(string name, string type, string identity, string text = "", double cmc = 3) =>
        CardParser.Parse(JsonSerializer.SerializeToElement(Row(name, type, identity, text, cmc)))!;

    private static object Row(string name, string type, string identity, string text = "", double cmc = 3) => new
    {
        oracle_id = name,
        name,
        type_line = type,
        cmc,
        oracle_text = text,
        color_identity = identity.Select(c => c.ToString()),
        legalities = new { commander = "legal" },
    };

    private async Task<BulkDataService> CatalogAsync()
    {
        object[] cards =
        [
            Row("Off Angel", "Creature — Angel", "B"),
            Row("Off Bird", "Creature — Bird", "B"),
            Row("Off Spell", "Instant", "B"),
            Row("Own Bird", "Creature — Bird", "W"),
            Row("Colourless Relic", "Artifact", ""),
        ];
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), cards.Select(c => JsonSerializer.Serialize(c)));
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"), cards.Select((c, i) =>
            JsonSerializer.Serialize(new { id = $"print{i}", oracle_id = JsonSerializer.SerializeToElement(c).GetProperty("oracle_id").GetString(), set = "new", set_name = "New", rarity = "rare", image_uris = new { normal = "https://img.invalid/card" }, released_at = "2026-12-01" })));
        var catalog = _api.Services.GetRequiredService<BulkDataService>();
        await catalog.RebuildIndexesAsync();
        return catalog;
    }

    [Theory]
    [InlineData(Seluma, null, "Colourless Relic,Off Angel,Own Bird")]
    [InlineData(Tolabow, "B", "Colourless Relic,Off Spell,Own Bird")]
    [InlineData(Tolabow, "R", "Colourless Relic,Own Bird")]
    [InlineData(Tolabow, null, "Colourless Relic,Own Bird")]
    [InlineData("Flying", "B", "Colourless Relic,Own Bird")]
    [InlineData("Rulebreaker — A deck with this commander can have Angel cards of any color identity. Your opponents choose which.", null, "Colourless Relic,Own Bird")] // Half read allows nothing.
    public async Task The_build_pools_hold_what_the_deck_may_play(string text, string? color, string expected)
    {
        var catalog = await CatalogAsync();
        var leader = Card("Leader", "Legendary Creature — Otter", "W", text);
        var exceptions = CommanderExceptions.For([leader], color);
        var white = new HashSet<ManaColor> { ManaColor.White };

        var legal = await catalog.GetLegalCardsByRoleAsync(white, 3, exceptions: exceptions);
        var recent = await catalog.GetRecentCardNamesAsync(new HashSet<string> { "new" }, white, exceptions: exceptions);

        Assert.Equal(expected.Split(','), legal.SelectMany(role => role.Value).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Split(','), recent.Order(StringComparer.Ordinal));
    }

    /// <summary>No colours is an identity too: only what its text allows joins the colourless cards.</summary>
    [Fact]
    public async Task A_colourless_leader_gets_no_cards_of_other_colours()
    {
        var catalog = await CatalogAsync();
        var leader = Card("Leader", "Legendary Artifact Creature — Construct", "", Seluma);
        var none = new HashSet<ManaColor>();
        var exceptions = CommanderExceptions.For([leader]);

        var legal = await catalog.GetLegalCardsByRoleAsync(none, 3, exceptions: exceptions);
        var recent = await catalog.GetRecentCardNamesAsync(new HashSet<string> { "new" }, none, exceptions: exceptions);
        var (browse, _) = await catalog.GetCandidatePoolAsync(none, leader);
        var (all, _) = await catalog.GetCandidatePoolAsync(none);

        string[] expected = ["Colourless Relic", "Off Angel"];
        Assert.Equal(expected, legal.SelectMany(role => role.Value).Order(StringComparer.Ordinal));
        Assert.Equal(expected, recent.Order(StringComparer.Ordinal));
        Assert.Equal(expected, browse.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(5, all.Length); // No commander, no filter.
        Assert.Equal(5, (await catalog.GetLegalCardsByRoleAsync(none, 3)).Sum(role => role.Value.Length));
        Assert.Equal(5, (await catalog.GetRecentCardNamesAsync(new HashSet<string> { "new" }, none)).Length);
    }

    /// <summary>
    /// "Is every creature type" counts outside the game only when the card says so (CR 604.3). The
    /// texts are real. Maskwood Nexus is colourless, so a black identity stands in to see the answer.
    /// </summary>
    [Theory]
    [InlineData("Mistform Ultimus", "Legendary Creature — Illusion", "U", "Mistform Ultimus is every creature type (even if this card isn't on the battlefield).", true)]
    [InlineData("Maskwood Nexus", "Artifact", "B", "Creatures you control are every creature type. The same is true for creature spells you control and creature cards you own that aren't on the battlefield.\n{3}, {T}: Create a 2/2 blue Shapeshifter creature token with changeling. (It is every creature type.)", false)]
    public void Only_a_card_that_is_every_creature_type_itself_counts_as_an_angel(string name, string type, string identity, string text, bool angel) =>
        Assert.Equal(angel, CommanderExceptions.For([Card("Leader", "Legendary Creature — Angel", "W", Seluma)]).Allows(Card(name, type, identity, text)));

    [Theory]
    [InlineData(Seluma, "Colourless Relic,Off Angel,Own Bird")]
    [InlineData(Tolabow, "Colourless Relic,Own Bird")] // No deck is known here, so no chosen colour either.
    public async Task The_browse_pool_reads_the_commanders_own_text(string text, string expected)
    {
        var catalog = await CatalogAsync();

        var (cards, total) = await catalog.GetCandidatePoolAsync(new HashSet<ManaColor> { ManaColor.White },
            Card("Leader", "Legendary Creature — Otter", "W", text));

        Assert.Equal(expected.Split(','), cards.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(cards.Length, total);
    }

    private sealed class Played : IEdhrecPoolService
    {
        public Task<IReadOnlyList<EdhrecCard>> GetCommanderPoolAsync(string commanderName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EdhrecCard>>([new("Off Angel", "top"), new("Off Bird", "top"), new("Own Bird", "top")]);
    }

    private sealed class Known : StubScryfallService
    {
        private static readonly CardDefinition[] All =
        [
            Card("Leader", "Legendary Creature — Otter", "W", Seluma),
            Card("Off Angel", "Creature — Angel", "B"),
            Card("Off Bird", "Creature — Bird", "B"),
            Card("Own Bird", "Creature — Bird", "W"),
        ];

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) => GetByNameAsync(oracleId);
        public override Task<CardDefinition?> GetByNameAsync(string name) => Task.FromResult(All.FirstOrDefault(c => c.Name == name));
        public override Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null) =>
            Task.FromResult<IReadOnlyList<RecentSetDto>>([]);
        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) => Task.FromResult<PrintingDto[]>([]);
    }

    /// <summary>Gives every candidate the service hands over the same score.</summary>
    private sealed class Everyone : ICandidateRanking
    {
        public Task<RankedPool> RankAsync(RankRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RankedPool>> RankManyAsync(IReadOnlyList<RankRequest> requests, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RankedPool>>([.. requests.Select(r => (r.Candidates ?? []).ToArray())
                .Select(cards => new RankedPool([.. cards.Select(c => new RankedCard(c, 80, "r"))], cards.Length, cards.Length))]);
    }

    [Fact]
    public async Task The_suggestions_keep_an_off_colour_card_the_commander_lets_in()
    {
        var service = new DeckSuggestionsService(new Known(), new Recorder(), TestModels.Options, new PassThroughCache(), new NoSynergy(),
            new Everyone(), new Doctrine(), new Played(), NullLogger<DeckSuggestionsService>.Instance);

        var result = await service.GetSuggestionsAsync(new DeckSuggestionsRequest { CommanderOracleId = "Leader" });

        Assert.Equal(["Off Angel", "Own Bird"], result.TopSynergy.Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(Seluma, "Creature — Angel", "BR", "colour identity BlackRed is outside the commander's White, but the commander's own text allows it")]
    [InlineData(Seluma, "Basic Land — Swamp", "B", "colour identity Black is outside the commander's White, but the commander's own text allows it")]
    [InlineData(Tolabow, "Instant", "B", "colour identity Black is outside the commander's White, but the commander's own text allows it when it has the one colour chosen for the deck")]
    [InlineData(Tolabow, "Instant", "BR", "ILLEGAL")]
    [InlineData(Seluma, "Land — Swamp", "B", "ILLEGAL")]
    [InlineData("Flying", "Creature — Angel", "B", "ILLEGAL")]
    public async Task The_scorer_is_told_what_the_commanders_text_allows(string text, string type, string identity, string expected)
    {
        var analysis = new CommanderAnalysis(new PassThroughCache(), new Recorder(), TestModels.Options, NullLogger<CommanderAnalysis>.Instance);
        var requirements = await analysis.AnalyseAsync(Card("Leader", "Legendary Creature — Otter", "W", text), default);

        var facts = CardFactSheet.For(CardFactSheet.From("card", Card("Card", type, identity)), requirements, null);

        Assert.Contains(expected, facts, StringComparison.Ordinal);
        Assert.Equal(expected == "ILLEGAL", facts.Contains("ILLEGAL", StringComparison.Ordinal));
        Assert.Equal(expected.EndsWith("for the deck", StringComparison.Ordinal), facts.Contains("chosen for the deck", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_scorer_is_told_a_changeling_has_the_type()
    {
        var analysis = new CommanderAnalysis(new PassThroughCache(), new Recorder(), TestModels.Options, NullLogger<CommanderAnalysis>.Instance);
        var requirements = await analysis.AnalyseAsync(Card("Leader", "Legendary Creature — Otter", "W", Seluma), default);

        var facts = CardFactSheet.For(CardFactSheet.From("card", Card("Mauler", "Creature — Shapeshifter", "R", "Changeling")), requirements, null);

        Assert.Contains("but the commander's own text allows it", facts, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("artifact", "Artifact")]
    [InlineData("creature", "Creature — Bird")]
    [InlineData("enchantment", "Enchantment — Saga")]
    [InlineData("instant", "Instant")]
    [InlineData("planeswalker", "Legendary Planeswalker — Jace")]
    [InlineData("sorcery", "Sorcery")]
    public void Each_card_type_in_the_sentence_lets_in_that_type_only(string word, string type)
    {
        var exceptions = CommanderExceptions.For([Card("Leader", "Legendary Creature — Otter", "W",
            $"Rulebreaker — A deck with this commander can have {word} cards of any color identity.")]);

        Assert.True(exceptions.Allows(Card("Card", type, "B")));
        Assert.False(exceptions.Allows(Card("Land", "Land", "B")));
    }

    [Theory]
    [InlineData("W")]
    [InlineData("U")]
    [InlineData("B")]
    [InlineData("R")]
    [InlineData("G")]
    public void Each_colour_can_be_the_chosen_one(string color)
    {
        var exceptions = CommanderExceptions.For([Card("Leader", "Legendary Creature — Otter", "", Tolabow)], color);

        Assert.Equal([color], "WUBRG".Select(c => c.ToString()).Where(c => exceptions.Allows(Card("Card", "Instant", c))));
    }

    [Fact]
    public void A_prompt_says_nothing_about_an_ordinary_commander() =>
        Assert.Empty(CommanderExceptions.For([Card("Leader", "Legendary Creature — Otter", "W", "Flying")], "B").Describe());

    /// <summary>CR 702.73a with 205.3: a changeling has every creature type and no other subtype.</summary>
    [Fact]
    public void A_changeling_counts_for_each_creature_type_and_for_no_other_subtype()
    {
        var rules = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Knowledge", "comprehensive-rules.txt"));
        string[] Types(string rule, string start) => [.. Regex.Replace(
                rules.First(line => line.StartsWith(rule, StringComparison.Ordinal)).Split(start)[1], @"\([^)]*\)", "")
            .TrimEnd('.').Split(',').Select(type => type.Replace("and ", "", StringComparison.Ordinal).Trim())];
        var changeling = Card("Changeling", "Creature — Shapeshifter", "B", "Changeling (This card is every creature type.)");
        bool LetsIn(string type) => CommanderExceptions.For([Card("Leader", "Legendary Creature — Otter", "W",
            $"Rulebreaker — A deck with this commander can have {type} cards of any color identity.")]).Allows(changeling);

        var creatures = Types("205.3m", "one word long: ");
        Assert.True(creatures.Length > 250);
        Assert.DoesNotContain(creatures, type => !LetsIn(type));
        Assert.DoesNotContain(Types("205.3g", "artifact types are ").Concat(Types("205.3h", "enchantment types are ")), LetsIn);
    }
}

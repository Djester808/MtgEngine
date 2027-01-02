using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>The same wire contract on deck detail and on the builder's standalone recheck.</summary>
[Trait("Scope", "Deck")]
public sealed class DeckRulesTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly string[] CommanderChecks =
    [
        "DeckSize", "NoCommander", "CommanderNotInDeck", "IneligibleCommander", "IncompatiblePair",
        "NotLegal", "Banned", "TooManyCopies", "ColorIdentity",
    ];
    private static readonly string[] ConstructedChecks =
        ["DeckSize", "SideboardSize", "NotLegal", "Banned", "TooManyCopies", "Restricted"];

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _service;
    private readonly Collection _deck = new("owner", "Deck", isDeck: true) { Format = "modern" };
    private readonly Lookup _lookup = new();
    private int _commands;

    private sealed class LoadedRows : IMaterializationInterceptor
    {
        public List<string> Boards { get; } = [];

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (entity is CollectionCard row)
                Boards.Add(row.Board);
            return entity;
        }
    }

    private sealed class Lookup : StubScryfallService
    {
        public Dictionary<string, CardDefinition> Cards { get; } = [];
        public List<string> Reads { get; } = [];

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Reads.Add(oracleId);
            return Task.FromResult(Cards.GetValueOrDefault(oracleId));
        }
    }

    public DeckRulesTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection);
        options.LogTo(_ => _commands++, [RelationalEventId.CommandExecuted]);
        _db = new MtgEngineDbContext(options.Options);
        _db.Database.EnsureCreated();
        _service = new CollectionService(_db, _lookup, new CardHistoryService(_db));
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private void Add(string id, int count = 1, string board = "main", string? status = "legal",
        CardType type = CardType.Creature, string[]? supertypes = null, string[]? subtypes = null,
        ManaColor[]? colors = null, string text = "", int? power = null, int? toughness = null,
        int foil = 0, int etched = 0, string? name = null)
    {
        _deck.Cards.Add(new CollectionCard(_deck.Id, id, quantity: count, quantityFoil: foil, board: board)
        {
            QuantityEtched = etched,
        });
        var key = _deck.Format == "brawl" ? "standardbrawl" : _deck.Format ?? "";
        var legalities = new Dictionary<string, string>();
        if (status != null)
            legalities[key] = status;
        _lookup.Cards[id] = new CardDefinition
        {
            OracleId = id,
            Name = name ?? id,
            CardTypes = type,
            Supertypes = supertypes ?? [],
            Subtypes = subtypes ?? [],
            ColorIdentity = colors ?? [],
            OracleText = text,
            Legalities = legalities,
            Power = power,
            Toughness = toughness,
        };
    }

    private void Lands(int count, string board = "main") => Add("Wastes", count, board, type: CardType.Land, supertypes: ["Basic"]);

    private async Task SaveAsync()
    {
        _db.Collections.Add(_deck);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private static object Problem(string oracleId, int copies, string issue, int? limit = null,
        string[]? outsideColors = null, string? name = null, params string[] additional) =>
        new { oracleId, name = name ?? oracleId, copies, issues = new[] { issue }.Concat(additional), outsideColors = outsideColors ?? [], limit };

    private static void AssertJson(object expected, JsonElement actual)
    {
        var wanted = JsonSerializer.SerializeToElement(expected, Json);
        Assert.True(JsonElement.DeepEquals(wanted, actual), $"Expected {wanted.GetRawText()}, got {actual.GetRawText()}");
    }

    private async Task CheckAsync(int cardCount, int sideboardCount = 0, string[]? issues = null, object[]? cards = null,
        int unread = 0)
    {
        await SaveAsync();
        (int? Min, int? Max, int? Side, string[] Checks) rules = _deck.Format switch
        {
            "commander" => (100, 100, null, CommanderChecks),
            "brawl" => (60, 60, null, CommanderChecks),
            "oathbreaker" => (null, null, null, new[] { "NotLegal", "Banned" }),
            _ => (60, null, 15, ConstructedChecks),
        };
        var expected = new
        {
            isLegal = issues == null && cards == null,
            cardCount,
            issues = issues ?? [],
            cards = cards ?? [],
            minCards = rules.Min,
            maxCards = rules.Max,
            sideboardCount,
            sideboardLimit = rules.Side,
            @checked = rules.Checks,
            isComplete = _deck.Format != "oathbreaker" && unread == 0,
            unreadCopies = unread,
        };
        var detail = await _service.GetDeckAsync(_deck.Id, "owner", default);
        AssertJson(expected, JsonSerializer.SerializeToElement(detail, Json).GetProperty("legality"));
        Assert.Equal(_deck.Cards.Count, _lookup.Reads.Count);
        _lookup.Reads.Clear();
        var verdict = await _service.GetDeckLegalityAsync(_deck.Id, "owner", default);
        AssertJson(expected, JsonSerializer.SerializeToElement(verdict, Json));
        var judged = _deck.Cards.Where(row => row.Board != "maybe"
            && (row.Board != "side" || _deck.Format is not ("commander" or "brawl")));
        Assert.Equal(judged.Select(row => row.OracleId).Order(StringComparer.Ordinal), _lookup.Reads.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("pioneer")]
    [InlineData("modern")]
    [InlineData("legacy")]
    [InlineData("vintage")]
    [InlineData("pauper")]
    [InlineData("historic")]
    [InlineData("timeless")]
    public async Task Constructed_uses_its_own_pool_and_counts_all_finishes_at_both_boundaries(string format)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "absent";
        _deck.SecondaryCommanderOracleId = "other";
        Lands(57);
        Add("spell", 1, "commander", colors: [ManaColor.Green], foil: 1, etched: 1);
        Add("spell", 1, "side", colors: [ManaColor.Green]);
        Add("Wastes", 10, "side", type: CardType.Land, supertypes: ["Basic"], foil: 1, etched: 3);
        Add("ignored", 99, "maybe", "banned");

        await CheckAsync(60, 15);
    }

    [Fact]
    public async Task Recheck_loads_only_main_and_side_and_counts_unresolved_copies_on_each()
    {
        Add("missing", 60, "old");
        Add("missing", 16, "side");
        _lookup.Cards.Remove("missing");
        Add("ignored", 20, "maybe", "banned");
        await CheckAsync(60, 16, ["SideboardSize"], unread: 76);

        var loaded = new LoadedRows();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(_connection).AddInterceptors(loaded).Options);
        var service = new CollectionService(db, _lookup, new CardHistoryService(db));
        await service.GetDeckLegalityAsync(_deck.Id, "owner", default);
        Assert.Equal(["old", "side"], loaded.Boards.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_new_modern_deck_is_saved_despite_its_size_and_returns_the_same_verdict_on_recheck()
    {
        var created = await _service.CreateDeckAsync("owner", new CreateDeckRequest("New", Format: "modern"));
        var verdict = JsonSerializer.SerializeToElement(created, Json).GetProperty("legality");
        AssertJson(new[] { "DeckSize" }, verdict.GetProperty("issues"));
        AssertJson(Array.Empty<object>(), verdict.GetProperty("cards"));
        AssertJson(ConstructedChecks, verdict.GetProperty("checked"));
        var saved = await _service.GetDeckLegalityAsync(created.Id, "owner", default);
        AssertJson(verdict, JsonSerializer.SerializeToElement(saved, Json));
    }

    [Theory]
    [InlineData(59, 15, "DeckSize")]
    [InlineData(60, 16, "SideboardSize")]
    [InlineData(150, 15, null)]
    public async Task Constructed_has_a_minimum_main_and_only_a_maximum_side(int main, int side, string? issue)
    {
        Lands(main);
        Lands(side, "side");
        await CheckAsync(main, side, issue == null ? null : [issue]);
    }

    [Theory]
    [InlineData("legal", 3, 2, "TooManyCopies", 4)]
    [InlineData("restricted", 1, 0, null, null)]
    [InlineData("restricted", 2, 0, "Restricted", 1)]
    [InlineData("restricted", 1, 1, "Restricted", 1)]
    [InlineData("restricted", 3, 2, "Restricted", 1)]
    [InlineData("restricted", 0, 2, "Restricted", 1)]
    [InlineData("banned", 1, 0, "Banned", null)]
    [InlineData("banned", 0, 1, "Banned", null)]
    [InlineData("not_legal", 0, 1, "NotLegal", null)]
    [InlineData("other", 1, 0, "NotLegal", null)]
    [InlineData(null, 1, 0, "NotLegal", null)]
    public async Task Vintage_reports_the_combined_card_once(string? status, int main, int side, string? issue, int? limit)
    {
        _deck.Format = "vintage";
        Lands(60 - main);
        if (main > 0)
            Add("spell", main, status: status);
        if (side > 0)
            Add("spell", side, "side", status);

        await CheckAsync(60, side, cards: issue == null ? null : [Problem("spell", main + side, issue, limit)]);
    }

    [Fact]
    public async Task A_restriction_overrides_copy_text_even_outside_vintage()
    {
        Add("Rats", 60, status: "restricted", text: "A deck can have any number of cards named Rats.");
        await CheckAsync(60, cards: [Problem("Rats", 60, "Restricted", 1)]);
    }

    [Theory]
    [InlineData("any number of", "Rats", 60, null)]
    [InlineData("up to seven", "Rats", 7, null)]
    [InlineData("up to seven", "Rats", 8, 7)]
    [InlineData("up to 6", "Rats", 7, 6)]
    [InlineData("up to unknown", "Rats", 5, 4)]
    [InlineData("any number of", "Other", 5, 4)]
    public async Task Constructed_honours_only_copy_permissions_naming_this_card(string permission, string named, int copies, int? limit)
    {
        Add("Rats", copies, text: $"A deck can have {permission} cards named {named}.");
        if (copies < 60)
            Lands(60 - copies);
        await CheckAsync(60, cards: limit == null ? null : [Problem("Rats", copies, "TooManyCopies", limit)]);
    }

    [Fact]
    public async Task Constructed_combines_distinct_oracle_ids_by_English_name()
    {
        Lands(57);
        Add("first", 3, name: "Spell");
        Add("second", 2, "side", name: "SPELL");
        await CheckAsync(60, 2, cards: [Problem("first", 5, "TooManyCopies", 4, name: "Spell")]);
    }

    [Fact]
    public async Task A_ban_and_a_copy_violation_share_one_card()
    {
        Lands(60);
        Add("bad", 5, "side", "banned");
        await CheckAsync(60, 5, cards: [Problem("bad", 5, "Banned", 4, additional: ["TooManyCopies"])]);
    }

    [Theory]
    [InlineData("legal", null)]
    [InlineData("banned", "Banned")]
    [InlineData("not_legal", "NotLegal")]
    [InlineData(null, "NotLegal")]
    public async Task Oathbreaker_only_checks_the_pool_on_both_boards(string? status, string? issue)
    {
        _deck.Format = "oathbreaker";
        Add("spell", 6, status: status);
        Add("spell", 18, "side", status);
        Add("ignored", 20, "maybe", "banned");
        await CheckAsync(6, 18, cards: issue == null ? null : [Problem("spell", 24, issue)]);
    }

    [Theory]
    [InlineData("oathbreaker")]
    [InlineData("standard")]
    public async Task Main_and_side_can_have_different_pool_violations(string format)
    {
        _deck.Format = format;
        Lands(59);
        Add("banned", status: "banned");
        Add("outside", board: "side", status: "not_legal");
        await CheckAsync(60, 1, cards: [Problem("banned", 1, "Banned"), Problem("outside", 1, "NotLegal")]);
    }

    [Theory]
    [InlineData("commander", 100, 1)]
    [InlineData("commander", 100, 2)]
    [InlineData("brawl", 60, 1)]
    [InlineData("brawl", 60, 2)]
    public async Task Singleton_counts_legacy_main_and_reports_but_does_not_judge_side(string format, int size, int copies)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "leader";
        Add("leader", board: "commander", supertypes: ["Legendary"]);
        Add("spell", copies);
        Lands(size - 1 - copies);
        Add("bad", 17, "side", "banned");
        Add("ignored", 4, "maybe", "banned");
        await CheckAsync(size, 17, cards: copies == 1 ? null : [Problem("spell", 2, "TooManyCopies", 1)]);
    }

    [Theory]
    [InlineData("commander", 100)]
    [InlineData("brawl", 60)]
    public async Task A_singleton_violation_reports_the_limit_in_the_card_text(string format, int size)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Add("Seven Dwarves", 8, text: "A deck can have up to seven cards named Seven Dwarves.");
        Lands(size - 9);
        await CheckAsync(size, cards: [Problem("Seven Dwarves", 8, "TooManyCopies", 7)]);
    }

    [Theory]
    [InlineData(59, "DeckSize")]
    [InlineData(60, null)]
    [InlineData(61, "DeckSize")]
    public async Task Brawl_counts_the_commander_and_unresolved_cards(int count, string? issue)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Add("missing", count - 1);
        _lookup.Cards.Remove("missing");
        await CheckAsync(count, issues: issue == null ? null : [issue], unread: count - 1);
    }

    [Theory] // Side is judged in constructed and Oathbreaker but not in Commander; Maybe never is.
    [InlineData("modern", 60, 7)]
    [InlineData("commander", 100, 4)]
    [InlineData("oathbreaker", 60, 7)]
    public async Task A_card_the_catalog_cannot_read_makes_the_verdict_partial_but_not_illegal(string format, int size, int unread)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Lands(size - 5);
        Add("missing", 2, foil: 1, etched: 1);
        Add("missing", 3, "side");
        Add("missing", 9, "maybe");
        _lookup.Cards.Remove("missing");

        await CheckAsync(size, 3, unread: unread);
    }

    [Theory]
    [InlineData(null, "NoCommander")]
    [InlineData("sideLeader", "CommanderNotInDeck")]
    public async Task Brawl_needs_a_designation_in_main(string? designated, string issue)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = designated;
        Add("sideLeader", board: "side", supertypes: ["Legendary"]);
        Add("spell", colors: [ManaColor.Blue]);
        Lands(59);
        await CheckAsync(60, 1, [issue]);
    }

    [Theory]
    [InlineData(CardType.Creature, true, "", null, null, "", true)]
    [InlineData(CardType.Planeswalker, true, "", null, null, "", true)]
    [InlineData(CardType.Artifact, true, "Vehicle", null, null, "", true)]
    [InlineData(CardType.Artifact, true, "Spacecraft", 0, 3, "", true)]
    [InlineData(CardType.Artifact, true, "Spacecraft", null, 3, "", false)]
    [InlineData(CardType.Artifact, true, "Spacecraft", 3, null, "", false)]
    [InlineData(CardType.Artifact, true, "Other", 3, 3, "", false)]
    [InlineData(CardType.Creature, false, "", null, null, "", false)]
    [InlineData(CardType.Creature | CardType.Token, true, "", null, null, "", false)]
    [InlineData(CardType.Planeswalker, false, "", null, null, "", false)]
    [InlineData(CardType.Artifact, false, "Vehicle", 2, 2, "", false)]
    [InlineData(CardType.Artifact, false, "Spacecraft", 2, 2, "", false)]
    [InlineData(CardType.Enchantment, false, "", null, null, "Leader can be your commander.", true)]
    public async Task Brawl_eligibility_uses_type_and_text_without_commander_legality(CardType type, bool legendary,
        string subtype, int? power, int? toughness, string text, bool eligible)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", type: type, supertypes: legendary ? ["Legendary"] : [], subtypes: [subtype],
            power: power, toughness: toughness, text: text);
        Lands(59);
        await CheckAsync(60, issues: eligible ? null : ["IneligibleCommander"]);
    }

    [Theory]
    [InlineData("commander", 100, true)]
    [InlineData("commander", 100, false)]
    [InlineData("brawl", 60, true)]
    [InlineData("brawl", 60, false)]
    public async Task Partner_cannot_make_a_legendary_artifact_a_commander(string format, int size, bool first)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = first ? "artifact" : "thrasios";
        _deck.SecondaryCommanderOracleId = first ? "thrasios" : "artifact";
        Add("artifact", type: CardType.Artifact, supertypes: ["Legendary"], text: "Partner");
        Add(
            "thrasios",
            supertypes: ["Legendary"],
            name: "Thrasios, Triton Hero",
            text: "Partner (You can have two commanders if both have partner.)");
        Lands(size - 2);
        await CheckAsync(size, issues: ["IncompatiblePair"]);
    }

    [Theory]
    [InlineData("commander", 100)]
    [InlineData("brawl", 60)]
    public async Task Saved_deck_rows_and_recheck_agree_on_a_vehicle_commander(string format, int size)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "ship";
        Add("ship", type: CardType.Artifact, supertypes: ["Legendary"], subtypes: ["Vehicle"]);
        Lands(size - 1);
        await CheckAsync(size);
        var detail = await _service.GetDeckAsync(_deck.Id, "owner");
        var rows = JsonSerializer.SerializeToElement(detail!.Cards, Json);
        var ship = rows.EnumerateArray().Single(row => row.GetProperty("oracleId").GetString() == "ship");
        // The card is in this deck's pool only, so the mark names that format alone.
        AssertJson(new[] { format }, ship.GetProperty("cardDetails").GetProperty("commanderFormats"));
        Assert.Null(await _service.GetDeckAsync(_deck.Id, "stranger"));
    }

    [Fact] // CR 903.3 has no planeswalkers; CR 903.12c adds them for Brawl only.
    public async Task Commander_refuses_the_planeswalker_commander_that_brawl_accepts()
    {
        _deck.Format = "commander";
        _deck.CommanderOracleId = "leader";
        Add("leader", type: CardType.Planeswalker, supertypes: ["Legendary"]);
        Lands(99);
        await CheckAsync(100, issues: ["IneligibleCommander"]);
    }

    [Theory]
    [InlineData("banned", "Banned")]
    [InlineData("not_legal", "NotLegal")]
    [InlineData(null, "NotLegal")]
    public async Task Brawl_judges_a_commander_against_standardbrawl_only(string? status, string issue)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", status: status, type: CardType.Planeswalker, supertypes: ["Legendary"]);
        Lands(59);
        await CheckAsync(60, cards: [Problem("leader", 1, issue)]);
    }

    [Theory]
    [InlineData(true, "banned", "Banned")]
    [InlineData(false, "banned", "Banned")]
    [InlineData(true, "not_legal", "NotLegal")]
    [InlineData(false, "not_legal", "NotLegal")]
    [InlineData(false, "banned", "Banned", true)]
    public async Task Commander_reports_pool_violations_only_on_the_card_when_partners_match(
        bool first,
        string status,
        string issue,
        bool background = false)
    {
        _deck.Format = "commander";
        _deck.CommanderOracleId = "leader";
        _deck.SecondaryCommanderOracleId = "other";
        Add("leader", status: first ? status : "legal", supertypes: ["Legendary"], text: background ? "Choose a Background" : "Partner");
        Add("other", status: first ? "legal" : status, supertypes: ["Legendary"],
            type: background ? CardType.Enchantment : CardType.Creature,
            subtypes: background ? ["Background"] : [],
            text: background ? "" : "Partner");
        Lands(98);
        await CheckAsync(100, cards: [Problem(first ? "leader" : "other", 1, issue)]);
    }

    [Fact]
    public async Task Commander_reports_both_a_missing_partner_ability_and_a_ban()
    {
        _deck.Format = "commander";
        _deck.CommanderOracleId = "leader";
        _deck.SecondaryCommanderOracleId = "other";
        Add("leader", supertypes: ["Legendary"], text: "Partner");
        Add("other", status: "banned", supertypes: ["Legendary"]);
        Lands(98);
        await CheckAsync(100, issues: ["IncompatiblePair"], cards: [Problem("other", 1, "Banned")]);
    }

    [Theory]
    [InlineData("legal", "Partner", null)]
    [InlineData("legal", "", "IncompatiblePair")]
    [InlineData("banned", "Partner", null)]
    [InlineData("banned", "", "IncompatiblePair")]
    public async Task Brawl_checks_matching_abilities_and_combines_identities(string status, string ability, string? issue)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        _deck.SecondaryCommanderOracleId = "other";
        Add("leader", supertypes: ["Legendary"], colors: [ManaColor.Blue], text: "Partner");
        Add("other", status: status, supertypes: ["Legendary"], colors: [ManaColor.Red], text: ability);
        Add("spell", colors: [ManaColor.Blue, ManaColor.Red]);
        Lands(57);
        await CheckAsync(60, issues: issue == null ? null : [issue],
            cards: status == "banned" ? [Problem("other", 1, "Banned")] : null);
    }

    [Theory]
    [InlineData("commander", 100, true)]
    [InlineData("commander", 100, false)]
    [InlineData("brawl", 60, true)]
    [InlineData("brawl", 60, false)]
    public async Task Partners_must_both_be_legendary(string format, int size, bool first)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "leader";
        _deck.SecondaryCommanderOracleId = "other";
        Add("leader", supertypes: first ? ["Legendary"] : [], text: "Partner");
        Add("other", supertypes: first ? [] : ["Legendary"], text: "Partner");
        Lands(size - 2);
        await CheckAsync(size, issues: ["IncompatiblePair"]);
    }

    [Theory]
    [InlineData(false, CardType.Planeswalker, null)]
    [InlineData(true, CardType.Planeswalker, null)]
    [InlineData(false, CardType.Artifact, "IncompatiblePair")]
    public async Task Brawl_uses_its_own_eligibility_for_the_leader_of_a_background_pair(bool reverse, CardType type, string? issue)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = reverse ? "background" : "walker";
        _deck.SecondaryCommanderOracleId = reverse ? "walker" : "background";
        Add("walker", type: type, supertypes: ["Legendary"], text: "Choose a Background");
        Add("background", type: CardType.Enchantment, supertypes: ["Legendary"], subtypes: ["Background"]);
        Lands(58);
        await CheckAsync(60, issues: issue == null ? null : [issue]);
    }

    [Theory]
    [InlineData("commander", 100, false, true)]
    [InlineData("brawl", 60, true, true)]
    [InlineData("brawl", 60, false, false)]
    public async Task Only_colourless_brawl_allows_an_off_colour_basic_type(string format, int size, bool red, bool outside)
    {
        _deck.Format = format;
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"], colors: red ? [ManaColor.Red] : [ManaColor.Colorless]);
        Add("Island", size - 1, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Island"], colors: [ManaColor.Blue]);
        await CheckAsync(size, cards: outside ? [Problem("Island", size - 1, "ColorIdentity", outsideColors: ["U"])] : null);
    }

    [Theory]
    [InlineData(5, "Plains", 4, "W")]
    [InlineData(4, "Island", 4, "U")]
    public async Task Colourless_brawl_prefers_most_basic_copies_then_WUBRG(int blue, string bad, int copies, string color)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Add("Island", blue, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Island"]);
        Add("Plains", 4, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Plains"]);
        Add("side", 14, "side", type: CardType.Land, supertypes: ["Basic"], subtypes: ["Forest"]);
        Lands(55 - blue);
        await CheckAsync(60, 14, cards: [Problem(bad, copies, "ColorIdentity", outsideColors: [color])]);
    }

    [Fact]
    public async Task Colourless_brawl_counts_a_basic_type_across_different_English_names_and_finishes()
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Add("Forest", 2, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Forest"]);
        Add("Snow-Covered Forest", 1, type: CardType.Land, supertypes: ["Basic", "Snow"], subtypes: ["Forest"], etched: 2);
        Add("Swamp", 4, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Swamp"]);
        Lands(50);
        await CheckAsync(60, cards: [Problem("Swamp", 4, "ColorIdentity", outsideColors: ["B"])]);
    }

    [Theory]
    [InlineData(CardType.Land, "Island", false)]
    [InlineData(CardType.Land, "", true)]
    [InlineData(CardType.Creature, "", false)]
    public async Task Brawls_basic_exception_only_applies_to_basic_lands_of_the_chosen_type(CardType type, string subtype, bool basic)
    {
        _deck.Format = "brawl";
        _deck.CommanderOracleId = "leader";
        Add("leader", supertypes: ["Legendary"]);
        Add("Island", 58, type: CardType.Land, supertypes: ["Basic"], subtypes: ["Island"]);
        Add("other", type: type, colors: [ManaColor.Blue], subtypes: [subtype], supertypes: basic ? ["Basic"] : []);
        await CheckAsync(60, cards: [Problem("other", 1, "ColorIdentity", outsideColors: ["U"])]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Modern")]
    [InlineData("standardbrawl")]
    [InlineData("unknown")]
    public async Task Unsupported_formats_skip_resolution_until_a_supported_format_is_saved(string? format)
    {
        _deck.Format = format;
        Add("spell");
        await SaveAsync();
        var standalone = await _service.GetDeckLegalityAsync(_deck.Id, "owner", default);
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(standalone, Json).ValueKind);
        Assert.Empty(_lookup.Reads);
        var detail = await _service.GetDeckAsync(_deck.Id, "owner", default);
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(detail, Json).GetProperty("legality").ValueKind);

        var saved = await _service.UpdateDeckAsync(_deck.Id, "owner", new UpdateDeckRequest { Format = "modern" }, default);
        var json = JsonSerializer.SerializeToElement(saved, Json);
        Assert.Equal("modern", json.GetProperty("format").GetString());
        var verdict = json.GetProperty("legality");
        AssertJson(new[] { "DeckSize" }, verdict.GetProperty("issues"));
        AssertJson(new[] { Problem("spell", 1, "NotLegal") }, verdict.GetProperty("cards"));
        AssertJson(verdict, JsonSerializer.SerializeToElement(await _service.GetDeckLegalityAsync(_deck.Id, "owner", default), Json));
    }

    [Fact]
    public async Task Deck_reads_use_constant_command_counts_and_resolve_each_row_once()
    {
        Add("spell");
        await SaveAsync();
        async Task<(int Detail, int Recheck)> ReadAsync(int rows)
        {
            _commands = 0;
            _lookup.Reads.Clear();
            var detail = await _service.GetDeckAsync(_deck.Id, "owner", default);
            Assert.Equal(rows, detail!.Cards.Length);
            Assert.Equal(rows, _lookup.Reads.Count);
            var commands = _commands;
            _commands = 0;
            _lookup.Reads.Clear();
            var verdict = await _service.GetDeckLegalityAsync(_deck.Id, "owner", default);
            Assert.Equal(rows, JsonSerializer.SerializeToElement(verdict, Json).GetProperty("cardCount").GetInt32());
            Assert.Equal(rows, _lookup.Reads.Count);
            return (commands, _commands);
        }

        var one = await ReadAsync(1);
        Assert.True(one.Detail > 0);
        Assert.True(one.Recheck > 0);
        for (var i = 1; i < 60; i++)
        {
            var id = $"spell-{i}";
            _lookup.Cards[id] = new CardDefinition { OracleId = id, Name = id, CardTypes = CardType.Creature };
            _db.CollectionCards.Add(new CollectionCard(_deck.Id, id));
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal(one, await ReadAsync(60));
    }
}

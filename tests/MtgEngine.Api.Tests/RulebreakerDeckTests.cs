using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Commanders whose own text changes deck construction (#240; CR 101.1, 113.6n), through the deck
/// endpoints. Card rows are catalogue JSON reduced to what the rule reads. The commanders'
/// sentences are the printed ones. Their colour identities stand in for the card data where the
/// case only needs one colour that the tested cards do not have.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class RulebreakerDeckTests : IDisposable
{
    private const string Maular = "Maular, the Next Evolution";
    private const string Tolabow = "Tolabow, Loch Rascal";
    private const string Whtz = "Whtz, the Bibliophile";

    private const string MaularText = "Rulebreaker — A deck with this commander can have creature cards with mana value 7 or greater of any color identity and any basic land cards.\nWhenever a creature you control with mana value 7 or greater attacks, double its power and toughness until end of turn.";
    private const string TolabowPrinted = "Rulebreaker — A deck with this commander can have instant and sorcery cards of one additional color not in this commander's color identity and any basic land cards.\nWhenever you cast an instant or sorcery spell, create a 1/1 blue and red Otter creature token with prowess.";

    // The sentence after the card's day-zero update, put together from secondary sources: the
    // official page was out of reach. Not a verified quotation.
    private const string TolabowUpdated = "Rulebreaker — The color identity of instant and sorcery cards in your deck can include one color of your choice that isn't in your commander's color identity. Your deck can have any basic land cards.";

    private static readonly (string Name, string Type, double Cmc, string Identity, string Text)[] Catalogue =
    [
        (Whtz, "Legendary Creature — Homunculus", 3, "WU", "Rulebreaker — A deck with this commander has no maximum deck size."),
        (Maular, "Legendary Creature — Beast", 7, "G", MaularText),
        ("Grizzlegom, Hurloon Hero", "Legendary Creature — Minotaur Warrior", 7, "R", "Rulebreaker — A deck with this commander can have any land cards."),
        (Tolabow, "Legendary Creature — Otter", 4, "U", TolabowPrinted),
        ("Tolabow as updated", "Legendary Creature — Otter", 4, "U", TolabowUpdated),
        ("Tolabow as reworded", "Legendary Creature — Otter", 4, "U", "Rulebreaker — If this card is your commander, the color identity of instant and sorcery cards in your deck can include one additional color, and your deck can have any basic land cards."),
        ("Valko Indorian", "Legendary Creature — Human Wizard", 4, "W", "Rulebreaker — A deck with this commander can have Phyrexian cards of any color identity and any basic land cards.\nPhyrexian creatures you control have menace and lifelink."),
        ("The Everforger", "Legendary Artifact Creature — Construct", 6, "", "Rulebreaker — A deck with this commander can have artifact creature and Equipment cards of any color identity and any basic land cards.\nWhenever you cast an artifact creature or Equipment spell, you may copy that spell. Do this only once each turn. (The copy becomes a token.)"),
        ("The Unluckiest Planeswalker", "Legendary Planeswalker", 3, "R", "Rulebreaker — A deck with this commander can have Aura cards of any color identity and any basic land cards.\nThe Unluckiest Planeswalker can be your commander."),
        ("Seluma, Light of Aysen", "Legendary Creature — Angel Warrior", 5, "W", "Rulebreaker — A deck with this commander can have Angel cards of any color identity and any basic land cards.\nFlying"),
        ("Unreadable Rulebreaker", "Legendary Creature — Otter", 4, "U", "Rulebreaker — A deck with this commander can have up to three cards your opponents choose."),
        ("Half-read Rulebreaker", "Legendary Creature — Otter", 4, "U", "Rulebreaker — A deck with this commander can have legendary Dragon cards of any color identity and any basic land cards."),
        ("Ordinary Leader", "Legendary Creature — Otter", 4, "U", "Flying"),

        ("Avacyn, Angel of Hope", "Legendary Creature — Angel", 8, "W", "Flying, vigilance, indestructible"),
        ("Elesh Norn, Grand Cenobite", "Legendary Creature — Phyrexian Praetor", 7, "W", "Vigilance"),
        ("Sun Titan", "Creature — Giant", 6, "W", "Vigilance"),
        ("Storm Herd", "Sorcery", 10, "W", "Create X 1/1 white Pegasus creature tokens with flying, where X is your life total."),
        ("Maelstrom Archangel", "Creature — Angel", 5, "WUBRG", "Flying"),
        ("Serra Ascendant", "Creature — Human Monk", 1, "W", "Lifelink"),
        ("Phyrexian Obliterator", "Creature — Phyrexian Horror", 4, "B", "Trample"),
        ("Baleful Strix", "Artifact Creature — Bird", 2, "UB", "Flying, deathtouch"),
        ("Embercleave", "Legendary Artifact — Equipment", 6, "R", "Flash"),
        ("Bolas's Citadel", "Legendary Artifact", 6, "B", "You may look at the top card of your library any time."),
        ("Rancor", "Enchantment — Aura", 1, "G", "Enchant creature"),
        ("Sylvan Library", "Enchantment", 2, "G", ""),
        ("Lightning Bolt", "Instant", 1, "R", "Lightning Bolt deals 3 damage to any target."),
        ("Giant Growth", "Instant", 1, "G", "Target creature gets +3/+3 until end of turn."),
        ("Memory's Journey", "Instant", 2, "UG", "Flashback {G}"),
        ("Wild Hunger", "Instant", 3, "RG", "Flashback {3}{R}"),
        ("Harmonize", "Sorcery", 4, "G", "Draw three cards."),
        ("Llanowar Elves", "Creature — Elf Druid", 1, "G", "{T}: Add {G}."),
        ("Taurean Mauler", "Creature — Shapeshifter", 3, "R", "Changeling (This card is every creature type.)\nWhenever an opponent casts a spell, you may put a +1/+1 counter on Taurean Mauler."),
        ("Maskwood Nexus", "Artifact", 4, "", "Creatures you control are every creature type. The same is true for creature spells you control and creature cards you own that aren't on the battlefield.\n{3}, {T}: Create a 2/2 blue Shapeshifter creature token with changeling. (It is every creature type.)"),
        ("Crib Swap", "Kindred Instant — Shapeshifter", 3, "W", "Changeling (This card is every creature type.)\nExile target creature."),
        ("Steam Vents", "Land — Island Mountain", 0, "UR", "({T}: Add {U} or {R}.)"),
        ("Taiga", "Land — Mountain Forest", 0, "RG", "({T}: Add {R} or {G}.)"),
        ("Plains", "Basic Land — Plains", 0, "W", ""),
        ("Forest", "Basic Land — Forest", 0, "G", ""),
        ("Wastes", "Basic Land", 0, "", "{T}: Add {C}."),
    ];

    private readonly ApiFactory _api = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly LocalCards _cards = new();

    /// <summary>The catalogue by id, also for the deck list, which reads local data only.</summary>
    private sealed class LocalCards : ICardLookup
    {
        public Dictionary<string, CardDefinition> ById { get; } = [];
        public Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default) => Task.FromResult(ById.GetValueOrDefault(oracleId));
        public Task<CardDefinition?> GetLocalByOracleIdAsync(string oracleId, CancellationToken ct = default) => GetByOracleIdAsync(oracleId, ct);
        public Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default) => Task.FromResult(ById.Values.FirstOrDefault(c => c.Name == name));
        public Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct = default) => GetByNameAsync(name, ct);
        public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
        public Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<PrintingDto[]>([]);
        public Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<RulingDto[]>([]);
    }

    public RulebreakerDeckTests()
    {
        foreach (var card in Catalogue)
            Add(card.Name, card.Type, card.Cmc, card.Identity, card.Text);
        _host = _api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_cards);
        }));
        _http = Client();
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private HttpClient Client() => _host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    private static string Id(string name) => new Guid(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))[..16]).ToString();

    private void Add(string name, string type, double cmc, string identity, string text)
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            oracle_id = Id(name),
            name,
            type_line = type,
            cmc,
            oracle_text = text,
            color_identity = identity.Select(c => c.ToString()),
            legalities = new { commander = "legal", standardbrawl = "legal" },
        });
        _cards.ById[Id(name)] = CardParser.Parse(json)!;
    }

    private async Task SignInAsync(HttpClient http, string name = "builder")
    {
        await _api.AddUserAsync(name);
        var login = await Body(await http.PostAsJsonAsync("/api/auth/login", new { username = name, password = ApiFactory.Password }));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task Refused(HttpResponseMessage response, HttpStatusCode status, string text)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Contains(text, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>A saved deck of the commander, these cards and Wastes up to <paramref name="size"/>.</summary>
    private async Task<Guid> DeckAsync(string commander, IEnumerable<string> cards, int size = 100, string format = "commander", string? color = null)
    {
        if (_http.DefaultRequestHeaders.Authorization is null)
            await SignInAsync(_http);
        var deck = await Body(await _http.PostAsJsonAsync("/api/decks",
            new { name = "Deck", format, commanderOracleId = Id(commander), commanderColor = color }));
        var id = deck.GetProperty("id").GetGuid();
        var rows = cards.GroupBy(c => c).Select(g => (Name: g.Key, Copies: g.Count())).Append((Name: commander, Copies: 1)).ToList();
        rows.Add(("Wastes", size - rows.Sum(r => r.Copies)));
        await _api.WithDbAsync(async db =>
        {
            db.CollectionCards.AddRange(rows.Select(r => new CollectionCard(id, Id(r.Name), null, r.Copies)));
            return await db.SaveChangesAsync();
        });
        return id;
    }

    private async Task<JsonElement> LegalityAsync(Guid deck) => await Body(await _http.GetAsync($"/api/decks/{deck}/legality"));

    private async Task<JsonElement> JudgeAsync(string commander, string cards, int size = 100, string format = "commander", string? color = null) =>
        await LegalityAsync(await DeckAsync(commander, cards.Split('|', StringSplitOptions.RemoveEmptyEntries), size, format, color));

    private static string[] Issues(JsonElement legality) => [.. legality.GetProperty("issues").EnumerateArray().Select(i => i.GetString()!)];

    /// <summary>"Card: Issue[colours]" for every reported card, in name order.</summary>
    private static string[] Cards(JsonElement legality) => [.. legality.GetProperty("cards").EnumerateArray()
        .Select(c => $"{c.GetProperty("name").GetString()}: {string.Join(",", c.GetProperty("issues").EnumerateArray().Select(i => i.GetString()))}[{string.Concat(c.GetProperty("outsideColors").EnumerateArray().Select(i => i.GetString()))}]")
        .Order(StringComparer.Ordinal)];

    private static string[] Checked(JsonElement legality) => [.. legality.GetProperty("checked").EnumerateArray().Select(i => i.GetString()!)];

    private static JsonElement Rule(JsonElement legality) => Assert.Single(legality.GetProperty("commanderRules").EnumerateArray());

    private static void AssertLegal(JsonElement legality)
    {
        Assert.Empty(Issues(legality));
        Assert.Empty(Cards(legality));
        Assert.True(legality.GetProperty("isLegal").GetBoolean());
        Assert.True(legality.GetProperty("isComplete").GetBoolean());
    }

    [Theory]
    [InlineData(Maular, "Avacyn, Angel of Hope|Elesh Norn, Grand Cenobite|Plains")]
    [InlineData("Grizzlegom, Hurloon Hero", "Steam Vents|Plains|Forest")]
    [InlineData("Valko Indorian", "Phyrexian Obliterator|Taurean Mauler|Forest")]
    [InlineData("The Everforger", "Baleful Strix|Embercleave|Forest")]
    [InlineData("The Unluckiest Planeswalker", "Rancor|Forest")]
    [InlineData("Seluma, Light of Aysen", "Maelstrom Archangel|Taurean Mauler|Forest")]
    public async Task A_card_the_commander_lets_in_is_not_off_colour(string commander, string cards)
    {
        AssertLegal(await JudgeAsync(commander, cards));
    }

    [Theory]
    [InlineData(Maular, "Sun Titan|Storm Herd", "Storm Herd: ColorIdentity[W]", "Sun Titan: ColorIdentity[W]")]
    [InlineData("Grizzlegom, Hurloon Hero", "Giant Growth", "Giant Growth: ColorIdentity[G]")]
    [InlineData("Valko Indorian", "Lightning Bolt|Taiga", "Lightning Bolt: ColorIdentity[R]", "Taiga: ColorIdentity[RG]")]
    [InlineData("The Everforger", "Bolas's Citadel|Serra Ascendant", "Bolas's Citadel: ColorIdentity[B]", "Serra Ascendant: ColorIdentity[W]")]
    [InlineData("The Unluckiest Planeswalker", "Sylvan Library|Crib Swap", "Crib Swap: ColorIdentity[W]", "Sylvan Library: ColorIdentity[G]")]
    [InlineData("Seluma, Light of Aysen", "Phyrexian Obliterator", "Phyrexian Obliterator: ColorIdentity[B]")]
    public async Task A_card_the_commander_does_not_name_stays_off_colour(string commander, string cards, params string[] reported)
    {
        var legality = await JudgeAsync(commander, cards + "|Forest|Plains");

        Assert.Equal(reported, Cards(legality));
        Assert.Empty(Issues(legality));
    }

    [Theory]
    [InlineData("commander", 99, 100, false)]
    [InlineData("commander", 100, 100, true)]
    [InlineData("commander", 250, 100, true)]
    [InlineData("brawl", 59, 60, false)]
    [InlineData("brawl", 61, 60, true)]
    public async Task A_deck_with_no_maximum_size_still_has_a_minimum(string format, int size, int minimum, bool legal)
    {
        var legality = await JudgeAsync(Whtz, "", size, format);

        Assert.Equal(legal ? [] : ["DeckSize"], Issues(legality));
        Assert.Equal(legal, legality.GetProperty("isLegal").GetBoolean());
        Assert.Equal(minimum, legality.GetProperty("minCards").GetInt32());
        Assert.Equal(JsonValueKind.Null, legality.GetProperty("maxCards").ValueKind);
        Assert.Contains("DeckSize", Checked(legality));
    }

    [Theory]
    [InlineData(Whtz, "Giant Growth")]
    [InlineData("Ordinary Leader", "Giant Growth|Forest")]
    public async Task A_commander_that_says_nothing_about_colours_keeps_the_colour_rule(string commander, string cards)
    {
        var legality = await JudgeAsync(commander, cards);

        Assert.Equal(cards.Split('|').Order(StringComparer.Ordinal).Select(c => $"{c}: ColorIdentity[G]"), Cards(legality));
    }

    [Fact]
    public async Task Another_size_than_one_hundred_stays_wrong_for_the_other_commanders()
    {
        var legality = await JudgeAsync(Maular, "", 101);

        Assert.Equal(["DeckSize"], Issues(legality));
        Assert.Equal(100, legality.GetProperty("maxCards").GetInt32());
    }

    [Fact]
    public async Task Basics_have_no_copy_limit_and_every_other_card_the_commander_lets_in_has_one()
    {
        var legality = await JudgeAsync(Maular,
            string.Join('|', Enumerable.Repeat("Plains", 30)) + "|Avacyn, Angel of Hope|Avacyn, Angel of Hope");

        Assert.Equal(["Avacyn, Angel of Hope: TooManyCopies[]"], Cards(legality));
    }

    [Theory]
    [InlineData(Maular, false)]
    [InlineData(Tolabow, true)]
    public async Task The_verdict_carries_the_printed_sentence(string commander, bool choosesColor)
    {
        var rule = Rule(await JudgeAsync(commander, ""));

        var printed = commander == Maular ? MaularText : TolabowPrinted;
        Assert.Equal(printed.Split('\n')[0]["Rulebreaker — ".Length..], rule.GetProperty("text").GetString());
        Assert.True(rule.GetProperty("isRead").GetBoolean());
        Assert.Equal(choosesColor, rule.GetProperty("choosesColor").GetBoolean());
        Assert.Equal(choosesColor, rule.GetProperty("colorMissing").GetBoolean());
    }

    [Fact]
    public async Task An_ordinary_commander_has_no_rule_of_its_own()
    {
        Assert.Empty((await JudgeAsync("Ordinary Leader", "")).GetProperty("commanderRules").EnumerateArray());
    }

    [Theory]
    [InlineData("Unreadable Rulebreaker")]
    [InlineData("Half-read Rulebreaker")]
    public async Task A_sentence_the_server_cannot_read_is_not_checked_and_never_a_broken_rule(string commander)
    {
        var legality = await JudgeAsync(commander, "Giant Growth|Forest|Rancor|Rancor", 130);

        Assert.Empty(Issues(legality));
        Assert.Equal(["Rancor: TooManyCopies[]"], Cards(legality));
        Assert.False(legality.GetProperty("isComplete").GetBoolean());
        Assert.Equal(["NoCommander", "CommanderNotInDeck", "IneligibleCommander", "IncompatiblePair", "NotLegal", "Banned", "TooManyCopies"],
            Checked(legality));
        Assert.Equal(JsonValueKind.Null, legality.GetProperty("minCards").ValueKind);
        Assert.Equal(JsonValueKind.Null, legality.GetProperty("maxCards").ValueKind);
        Assert.False(Rule(legality).GetProperty("isRead").GetBoolean());
    }

    [Theory]
    [InlineData(Tolabow)]
    [InlineData("Tolabow as updated")]
    [InlineData("Tolabow as reworded")]
    public async Task The_chosen_colour_lets_in_spells_of_that_colour_only(string commander)
    {
        AssertLegal(await JudgeAsync(commander, "Giant Growth|Harmonize|Memory's Journey|Plains", color: "G"));

        var wrong = await JudgeAsync(commander, "Wild Hunger|Lightning Bolt|Llanowar Elves|Taiga|Giant Growth", color: "G");
        Assert.Equal(
            ["Lightning Bolt: ColorIdentity[R]", "Llanowar Elves: ColorIdentity[G]", "Taiga: ColorIdentity[RG]", "Wild Hunger: ColorIdentity[R]"],
            Cards(wrong));
        Assert.False(Rule(wrong).GetProperty("colorMissing").GetBoolean());
        Assert.True(wrong.GetProperty("isComplete").GetBoolean());
    }

    [Theory] // A colour the commander already has is no choice.
    [InlineData(null)]
    [InlineData("U")]
    public async Task Without_a_chosen_colour_a_spell_that_needs_one_is_not_checked(string? color)
    {
        var legality = await JudgeAsync(Tolabow, "Giant Growth|Wild Hunger|Llanowar Elves", color: color);

        Assert.Equal(["Llanowar Elves: ColorIdentity[G]", "Wild Hunger: ColorIdentity[RG]"], Cards(legality));
        Assert.False(legality.GetProperty("isComplete").GetBoolean());
        Assert.True(Rule(legality).GetProperty("colorMissing").GetBoolean());

        // Nothing waits for the choice, so the verdict is whole.
        AssertLegal(await JudgeAsync(Tolabow, "Plains", color: color));
    }

    [Fact]
    public async Task A_stored_colour_changes_nothing_for_a_commander_that_does_not_ask()
    {
        Assert.Equal(["Giant Growth: ColorIdentity[G]"], Cards(await JudgeAsync("Ordinary Leader", "Giant Growth", color: "G")));
    }

    [Theory]
    [InlineData("X")]
    [InlineData("g")]
    [InlineData("WU")]
    [InlineData("")]
    [InlineData("C")]
    public async Task Another_value_than_one_colour_is_refused_on_create_and_update(string color)
    {
        var deck = await DeckAsync(Tolabow, [], color: "G");

        const string text = "Choose one color: W, U, B, R or G.";
        await Refused(await _http.PostAsJsonAsync("/api/decks", new { name = "Deck", commanderColor = color }), HttpStatusCode.BadRequest, text);
        await Refused(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { commanderColor = color }), HttpStatusCode.BadRequest, text);
        Assert.Equal("G", await ColorAsync(deck));
    }

    private async Task<string?> ColorAsync(Guid deck) =>
        (await Body(await _http.GetAsync($"/api/decks/{deck}"))).GetProperty("commanderColor").GetString();

    [Fact]
    public async Task The_owner_changes_keeps_and_clears_the_colour()
    {
        var deck = await DeckAsync(Tolabow, ["Giant Growth"]);

        var chosen = await Body(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { commanderColor = "G" }));
        Assert.Equal("G", chosen.GetProperty("commanderColor").GetString());
        AssertLegal(chosen.GetProperty("legality"));
        Assert.True(chosen.GetProperty("updatedAt").GetDateTime() > chosen.GetProperty("createdAt").GetDateTime());

        await Body(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { name = "Renamed" }));
        Assert.Equal("G", await ColorAsync(deck));
        await Body(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { commanderColor = (string?)null }));
        Assert.Null(await ColorAsync(deck));
    }

    [Fact]
    public async Task A_format_without_commanders_clears_the_colour()
    {
        var deck = await DeckAsync(Tolabow, [], color: "G");

        await Body(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { format = "modern" }));

        Assert.Null(await ColorAsync(deck));
    }

    [Fact]
    public async Task Another_users_deck_is_not_found_and_keeps_its_colour()
    {
        var deck = await DeckAsync(Tolabow, [], color: "G");
        using var stranger = Client();
        await SignInAsync(stranger, "stranger");

        await Refused(await stranger.PutAsJsonAsync($"/api/decks/{deck}", new { commanderColor = "R" }), HttpStatusCode.NotFound, "Deck not found");

        Assert.Equal("G", await ColorAsync(deck));
    }

    [Fact]
    public async Task A_copy_and_a_restored_deck_keep_the_colour()
    {
        var deck = await DeckAsync(Tolabow, ["Giant Growth"], color: "G");

        var copy = await Body(await _http.PostAsync($"/api/decks/{deck}/duplicate", null));
        Assert.Equal("G", await ColorAsync(copy.GetProperty("id").GetGuid()));

        await Body(await _http.PutAsJsonAsync($"/api/decks/{deck}", new { commanderColor = "R" }));
        var entry = await _api.WithDbAsync(db => Task.FromResult(db.DeckHistory.Where(h => h.DeckId == deck).Max(h => h.Id)));
        (await _http.PostAsJsonAsync($"/api/decks/{deck}/history/{entry}/restore", new { seen = entry })).EnsureSuccessStatusCode();

        Assert.Equal("G", await ColorAsync(deck));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("csv")]
    public async Task An_exported_list_has_no_place_for_the_colour_and_the_imported_deck_says_it_is_missing(string format)
    {
        var deck = await DeckAsync(Tolabow, ["Giant Growth"], color: "G");
        var list = await _http.GetByteArrayAsync($"/api/decks/{deck}/export?format={format}");

        using var form = new MultipartFormDataContent { { new ByteArrayContent(list), "file", format == "csv" ? "deck.csv" : "deck.txt" } };
        var imported = await Body(await _http.PostAsync("/api/decks/import/file", form));

        var read = imported.GetProperty("deck");
        Assert.Equal(Id(Tolabow), read.GetProperty("commanderOracleId").GetString());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("commanderColor").ValueKind);
        Assert.True(Rule(read.GetProperty("legality")).GetProperty("colorMissing").GetBoolean());
        Assert.False(read.GetProperty("legality").GetProperty("isComplete").GetBoolean());
    }

    [Fact]
    public async Task The_deck_list_judges_with_the_same_exceptions_and_colour()
    {
        var right = await DeckAsync(Tolabow, ["Giant Growth"], color: "G");
        var wrong = await DeckAsync(Tolabow, ["Giant Growth"], color: "R");

        var decks = (await Body(await _http.GetAsync("/api/decks"))).EnumerateArray()
            .ToDictionary(d => d.GetProperty("id").GetGuid(), d => d.GetProperty("brokenRuleCount").GetInt32());

        Assert.Equal(0, decks[right]);
        Assert.Equal(1, decks[wrong]);
    }

    [Fact]
    public async Task The_contract_names_the_colour_and_the_commanders_rule()
    {
        using var host = _api.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var http = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var schemas = (await http.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json")).GetProperty("components").GetProperty("schemas");

        foreach (var schema in new[] { "DeckDetailDto", "CreateDeckRequest", "UpdateDeckRequest" })
            Assert.True(schemas.GetProperty(schema).GetProperty("properties").TryGetProperty("commanderColor", out _), schema);
        var rule = schemas.GetProperty("CommanderRuleDto").GetProperty("properties");
        Assert.Equal(["choosesColor", "colorMissing", "isRead", "text"], rule.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }
}

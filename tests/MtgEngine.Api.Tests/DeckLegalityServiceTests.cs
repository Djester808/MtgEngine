using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The saved deck's Commander legality as the deck builder reads it: on <c>GET /api/decks/{id}</c>
/// and on its own <c>GET /api/decks/{id}/legality</c>, over stored rows and the card catalog.
/// </summary>
[Trait("Scope", "Deck")]
public sealed class DeckLegalityServiceTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _service;

    private static readonly CardDefinition Leader = Card("leader", CardType.Creature, ["Legendary"], [ManaColor.Black], "Partner");
    private static readonly CardDefinition Partner = Card("partner", CardType.Creature, ["Legendary"], [ManaColor.Black], "Partner");
    private static readonly CardDefinition Loner = Card("loner", CardType.Creature, ["Legendary"], [ManaColor.Black]);
    private static readonly CardDefinition Swamp = Card("Swamp", CardType.Land, ["Basic"], [ManaColor.Black], subtypes: ["Swamp"]);
    private static readonly CardDefinition RelentlessRats = Card("Relentless Rats", CardType.Creature, colors: [ManaColor.Black],
        text: "This creature gets +1/+1 for each other creature on the battlefield named Relentless Rats.\nA deck can have any number of cards named Relentless Rats.");
    private static readonly CardDefinition Unprinted = Card("unprinted", CardType.Creature, colors: [ManaColor.Black], legality: "not_legal");

    private sealed class Lookup : StubScryfallService
    {
        private static readonly Dictionary<string, CardDefinition> Cards =
            new[] { Leader, Partner, Loner, Swamp, RelentlessRats, Unprinted }.ToDictionary(c => c.OracleId);

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(Cards.GetValueOrDefault(oracleId));
    }

    public DeckLegalityServiceTests()
    {
        _connection.Open();
        _db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _service = new CollectionService(_db, new Lookup(), new CardHistoryService(_db));
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task<Guid> SeedAsync(string? format, string? commander, string? partner, params CollectionCard[] rows)
    {
        var deck = new Collection("owner", "Deck", isDeck: true) { Format = format, CommanderOracleId = commander, SecondaryCommanderOracleId = partner };
        _db.Collections.Add(deck);
        foreach (var row in rows)
        {
            row.CollectionId = deck.Id;
            _db.CollectionCards.Add(row);
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return deck.Id;
    }

    private static CollectionCard Row(string oracleId, int quantity, int foil = 0, int etched = 0, string board = "main") =>
        new() { OracleId = oracleId, Quantity = quantity, QuantityFoil = foil, QuantityEtched = etched, Board = board };

    [Fact]
    public async Task Relentless_rats_times_thirty_is_a_legal_deck_counting_every_finish()
    {
        var id = await SeedAsync("commander", "leader", null,
            Row("leader", 1), Row("Relentless Rats", 20, foil: 6, etched: 4), Row("Swamp", 69));

        var legality = (await _service.GetDeckAsync(id, "owner", CancellationToken.None))!.Legality!;

        Assert.True(legality.IsLegal);
        Assert.Equal(100, legality.CardCount);
    }

    [Fact]
    public async Task A_not_legal_card_is_flagged_on_the_deck()
    {
        var id = await SeedAsync("commander", "leader", null, Row("leader", 1), Row("unprinted", 1), Row("Swamp", 98));

        var legality = (await _service.GetDeckAsync(id, "owner", CancellationToken.None))!.Legality!;

        var card = Assert.Single(legality.Cards);
        Assert.Equal("unprinted", card.OracleId);
        Assert.Equal([CardLegalityIssue.NotLegal], card.Issues);
    }

    [Fact] // CR 903.5e: Commander has no sideboard, so only the main board is the deck.
    public async Task Side_and_maybe_boards_are_not_part_of_the_deck()
    {
        var id = await SeedAsync("commander", "leader", null,
            Row("leader", 1), Row("Swamp", 99), Row("unprinted", 1, board: "side"), Row("Swamp", 5, board: "maybe"));

        var deck = (await _service.GetDeckAsync(id, "owner", CancellationToken.None))!;
        var fromDeck = deck.Legality!;
        var fromEndpoint = (await _service.GetDeckLegalityAsync(id, "owner", CancellationToken.None))!;

        Assert.Equal(4, deck.Cards.Length); // the side and maybe rows are still listed, only not judged
        Assert.True(fromDeck.IsLegal);
        Assert.Equal(100, fromDeck.CardCount);
        Assert.True(fromEndpoint.IsLegal);
        Assert.Equal(100, fromEndpoint.CardCount);
    }

    [Fact] // CR 702.124: the saved pair is checked, not only the primary commander.
    public async Task An_invalid_partner_pair_is_reported_by_the_server()
    {
        var id = await SeedAsync("commander", "leader", "partner", Row("leader", 1), Row("partner", 1), Row("loner", 1), Row("Swamp", 97));
        Assert.True((await _service.GetDeckLegalityAsync(id, "owner", CancellationToken.None))!.IsLegal);

        var updated = await _service.UpdateDeckAsync(id, "owner", new UpdateDeckRequest { SecondaryCommanderOracleId = "loner" });

        Assert.Equal([DeckLegalityIssue.IncompatiblePair], updated.Legality!.Issues);
        Assert.Equal([DeckLegalityIssue.IncompatiblePair], (await _service.GetDeckLegalityAsync(id, "owner", CancellationToken.None))!.Issues);
    }

    [Fact]
    public async Task A_deck_in_another_format_carries_no_commander_verdict()
    {
        var id = await SeedAsync("modern", null, null, Row("unprinted", 4));

        Assert.Null((await _service.GetDeckAsync(id, "owner", CancellationToken.None))!.Legality);
        Assert.Null(await _service.GetDeckLegalityAsync(id, "owner", CancellationToken.None));
    }

    [Fact]
    public async Task A_new_commander_deck_reports_what_it_is_missing()
    {
        var created = await _service.CreateDeckAsync("owner", new CreateDeckRequest("New", Format: "commander"));

        Assert.Equal([DeckLegalityIssue.DeckSize, DeckLegalityIssue.NoCommander], created.Legality!.Issues);
    }

    [Theory]
    [InlineData("someone-else", false)]
    [InlineData("owner", true)]
    public async Task Only_the_owners_deck_legality_can_be_read(string caller, bool isCollection)
    {
        var deckId = await SeedAsync("commander", "leader", null, Row("leader", 1));
        var binder = new Collection("owner", "Binder", isDeck: false) { Format = "commander" };
        _db.Collections.Add(binder);
        await _db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            _service.GetDeckLegalityAsync(isCollection ? binder.Id : deckId, caller, CancellationToken.None));
        Assert.Equal("Deck not found", error.Message);
    }

    private static CardDefinition Card(
        string name, CardType type, string[]? supertypes = null, ManaColor[]? colors = null, string text = "",
        string[]? subtypes = null, string legality = "legal") => new()
        {
            OracleId = name,
            Name = name,
            CardTypes = type,
            Supertypes = supertypes ?? [],
            Subtypes = subtypes ?? [],
            ColorIdentity = colors ?? [],
            OracleText = text,
            Legalities = new Dictionary<string, string> { ["commander"] = legality },
        };
}

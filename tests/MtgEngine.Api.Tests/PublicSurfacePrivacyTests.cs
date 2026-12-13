using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Issue #24: every anonymous read that carries deck or card data is serialised the way the
/// API serialises it and searched for the private fields of the rows behind it. Counts are
/// public, money is not — and neither are notes, tags, condition, acquisition dates or
/// account ids.
/// </summary>
public sealed class PublicSurfacePrivacyTests : IDisposable
{
    private const string SecretNote = "SECRET-NOTE-24";
    private const string SecretFinishNote = "SECRET-FINISH-NOTE-24";
    private const string SecretTag = "secret-tag-24";
    private const string CommanderId = "commander-24";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Card-row and account keys that must never appear in an anonymous payload.</summary>
    private static readonly string[] PrivateKeys =
    [
        "notes", "addedAt", "priceUsdAtAdd", "priceUsdFoilAtAdd", "priceUsdEtchedAtAdd",
        "priceAtAdd", "finishData", "condition", "purchasePrice", "purchaseCurrency",
        "language", "authorId", "ownerId", "userId", "email",
    ];

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly Lookup _cards = new();
    private readonly ForumService _forum;
    private readonly ProfileService _profiles;
    private readonly CommanderStatsService _commanders;
    private readonly User _author = new() { Username = "Leaky", Email = "leaky@example.test", PasswordHash = "x" };
    private readonly User _reader = new() { Username = "Reader", Email = "reader@example.test", PasswordHash = "x" };
    private readonly Guid _postId;

    public PublicSurfacePrivacyTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Users.AddRange(_author, _reader);
        var deck = new Collection(_author.Id.ToString(), "Public deck", isDeck: true) { CommanderOracleId = CommanderId, Format = "commander" };
        _db.Collections.Add(deck);
        _db.CollectionCards.AddRange(
            new CollectionCard(deck.Id, CommanderId, "printing-commander", 1, 0, SecretNote),
            new CollectionCard(deck.Id, "sol-ring", "printing-sol", 1, 1, SecretNote)
            {
                Language = "ja",
                Condition = "LP",
                TagsJson = $"[\"{SecretTag}\"]",
                PurchasePrice = 777.77m,
                PurchaseCurrency = "USD",
                AddedAt = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc),
                PriceUsdAtAdd = 123.45m,
                PriceUsdFoilAtAdd = 234.56m,
                PriceUsdEtchedAtAdd = 456.78m,
                FinishMetadataJson = JsonSerializer.Serialize(new Dictionary<string, CollectionFinishMetadata>
                {
                    ["foil"] = new("NM", 888.88m, "USD", [SecretTag], SecretFinishNote,
                        new DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc), 345.67m),
                }),
            },
            new CollectionCard(deck.Id, "counterspell", null, 2, 0, SecretNote, "side"));
        _db.SaveChanges();

        _forum = new ForumService(_db, _cards);
        _profiles = new ProfileService(_db, _cards, _forum);
        _commanders = new CommanderStatsService(_db, _cards);
        _postId = _forum.PublishDeckAsync(_author.Id.ToString(), _author.Username, new(deck.Id, "A deck")).GetAwaiter().GetResult().Id;
        _forum.AddCommentAsync(_postId, _reader.Id.ToString(), _reader.Username, new("Nice deck")).GetAwaiter().GetResult();
        _forum.AddCommentAsync(_postId, _author.Id.ToString(), _author.Username, new("Thanks")).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Forum_post_detail_carries_no_private_card_or_account_data()
    {
        var detail = await _forum.GetPostAsync(_postId);
        Assert.NotNull(detail);
        var json = JsonSerializer.Serialize(detail, Web);

        AssertNothingPrivate(json, "GET /api/forum/{postId}");

        // The page still has what it renders: the deck, its cards per board and finish, comments.
        using var doc = JsonDocument.Parse(json);
        var cards = doc.RootElement.GetProperty("cards").EnumerateArray().ToArray();
        Assert.Equal(3, cards.Length);
        var sol = cards.Single(c => c.GetProperty("oracleId").GetString() == "sol-ring");
        Assert.Equal("printing-sol", sol.GetProperty("scryfallId").GetString());
        Assert.Equal(1, sol.GetProperty("quantity").GetInt32());
        Assert.Equal(1, sol.GetProperty("quantityFoil").GetInt32());
        Assert.Equal("main", sol.GetProperty("board").GetString());
        Assert.Equal("sol-ring", sol.GetProperty("cardDetails").GetProperty("name").GetString());
        Assert.Equal("side", cards.Single(c => c.GetProperty("oracleId").GetString() == "counterspell").GetProperty("board").GetString());
        Assert.Equal("Leaky", doc.RootElement.GetProperty("authorUsername").GetString());
        Assert.Equal(["Reader", "Leaky"], doc.RootElement.GetProperty("comments").EnumerateArray()
            .Select(c => c.GetProperty("authorUsername").GetString()));
    }

    [Fact]
    public async Task Every_other_anonymous_read_of_deck_or_card_data_carries_nothing_private()
    {
        AssertNothingPrivate(JsonSerializer.Serialize(await _forum.GetAllPostsAsync(), Web), "GET /api/forum");
        AssertNothingPrivate(JsonSerializer.Serialize(await _profiles.GetPlayersAsync(100), Web), "GET /api/users");
        AssertNothingPrivate(JsonSerializer.Serialize(await _profiles.GetPublicProfileAsync("Leaky"), Web), "GET /api/users/{username}");
        AssertNothingPrivate(JsonSerializer.Serialize(await _profiles.GetCommentHistoryAsync("Reader", 1, 20), Web), "GET /api/users/{username}/comments");
        AssertNothingPrivate(JsonSerializer.Serialize(await _commanders.GetTopCommandersAsync(), Web), "GET /api/commanders");
        AssertNothingPrivate(JsonSerializer.Serialize(await _commanders.GetCommanderProfileAsync(CommanderId), Web), "GET /api/commanders/{id}");
        AssertNothingPrivate(JsonSerializer.Serialize(await _commanders.GetCommanderCardsAsync(CommanderId), Web), "GET /api/commanders/{id}/cards");
        AssertNothingPrivate(JsonSerializer.Serialize(await _commanders.GetSimilarCommandersAsync(CommanderId), Web), "GET /api/commanders/{id}/similar");
        // Deck-level strategy tags are a published property of the deck, so the "tags" key is
        // allowed here; the card rows' private tag text is still searched for below.
        AssertNothingPrivate(JsonSerializer.Serialize(await _commanders.GetCommanderDecksAsync(CommanderId), Web), "GET /api/commanders/{id}/decks");
    }

    [Fact]
    public async Task Owner_reads_keep_the_full_card_row()
    {
        // The fix must not strip the owner's own view: the deck endpoint still returns notes
        // and price at add to the person who owns them.
        var deck = await _db.Collections.AsNoTracking().Include(c => c.Cards).SingleAsync(c => c.IsDeck);
        var row = deck.Cards.Single(c => c.OracleId == "sol-ring");
        var dto = MtgEngine.Api.Mapping.DomainMapper.ToDto(row, null);
        Assert.Equal(SecretNote, dto.Notes);
        Assert.Equal(123.45m, dto.PriceUsdAtAdd);
        Assert.Equal(345.67m, dto.FinishData["foil"].PriceAtAdd);
    }

    private void AssertNothingPrivate(string json, string endpoint)
    {
        using var doc = JsonDocument.Parse(json);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectKeys(doc.RootElement, keys);
        var leakedKeys = PrivateKeys.Where(keys.Contains).ToArray();
        Assert.True(leakedKeys.Length == 0, $"{endpoint} exposes private keys: {string.Join(", ", leakedKeys)}");

        string[] secrets =
        [
            SecretNote, SecretFinishNote, SecretTag, "777.77", "888.88", "123.45", "234.56",
            "345.67", "456.78", "2021-03-04", "2022-01-02", "leaky@example", "reader@example",
            _author.Id.ToString(), _reader.Id.ToString(),
        ];
        var leakedValues = secrets.Where(s => json.Contains(s, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(leakedValues.Length == 0, $"{endpoint} exposes private values: {string.Join(", ", leakedValues)}");
    }

    private static void CollectKeys(JsonElement element, HashSet<string> keys)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    keys.Add(property.Name);
                    CollectKeys(property.Value, keys);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectKeys(item, keys);
                break;
        }
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = oracleId });

        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) =>
            Task.FromResult<CardDefinition?>(null);
    }
}

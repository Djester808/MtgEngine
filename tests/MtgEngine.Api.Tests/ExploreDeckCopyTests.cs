using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.Community;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class ExploreDeckCopyTests
{
    private const string Id = "24fc0e72-7851-4f37-a508-1ae2d4b8da71";
    private sealed class Lookup(MtgEngineDbContext db) : DeckHistoryTests.TransactionLookup(db), IScryfallService
    {
        private readonly Dictionary<string, CardDefinition> _cards = [];
        public bool Missing { get; init; }
        public bool FailDuringLookup { get; init; }
        public string? NoDefinition { get; init; }
        public Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct = default)
        {
            Record(name);
            if (Missing)
                return Task.FromResult<CardDefinition?>(null);
            var card = new CardDefinition { OracleId = Guid.NewGuid().ToString(), Name = name };
            _cards[card.OracleId] = card;
            return Task.FromResult<CardDefinition?>(card);
        }
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId)
        {
            Record(oracleId);
            if (oracleId != Id && FailDuringLookup)
                throw new InvalidOperationException("Simulated catalog failure during copy");
            if (NoDefinition is not null && _cards.GetValueOrDefault(oracleId)?.Name == NoDefinition)
                return Task.FromResult<CardDefinition?>(null);
            return Task.FromResult<CardDefinition?>(_cards.GetValueOrDefault(oracleId)
                ?? new CardDefinition
                {
                    OracleId = Id,
                    Name = "Atraxa, Praetors' Voice",
                    CardTypes = CardType.Creature,
                    Supertypes = ["Legendary"],
                    Legalities = new Dictionary<string, string> { ["commander"] = "legal" }
                });
        }
    }
    private sealed class Cache : IAiCacheService
    {
        public Task<T> GetOrCreateAsync<T>(string kind, string modelVersion, IEnumerable<string?> keyParts, Func<Task<T>> factory, TimeSpan? ttl = null, CancellationToken ct = default) => factory();
    }
    private sealed class Upstream : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://fixture.test/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                EdhrecFixtures.Text(request.RequestUri!.AbsolutePath.Contains("average-decks", StringComparison.Ordinal) ? EdhrecFixtures.AverageDeck : EdhrecFixtures.Commander))
            });
    }
    [Fact]
    public async Task A_card_without_a_definition_is_copied_and_answered_without_details()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var lookup = new Lookup(db) { NoDefinition = "Arcane Signet" };
        using var upstream = new Upstream();
        var service = new ExploreDeckCopyService(new ExploreService(lookup, upstream, new Cache()), new CollectionService(db, lookup, new CardHistoryService(db)), db);

        var result = await service.Copy("owner", Id, "", default);

        var bare = Assert.Single(result.Cards, c => c.CardDetails is null);
        Assert.Equal(1, bare.Quantity);
        Assert.Equal(result.Cards.Length, await db.CollectionCards.CountAsync());
        Assert.Empty(lookup.LockedCalls);
    }
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Whole_deck_copy_preserves_quantities_or_saves_nothing(bool missing, bool failDuringLookup, bool failDuringWrite)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var lookup = new Lookup(db) { Missing = missing, FailDuringLookup = failDuringLookup };
        using var upstream = new Upstream();
        var service = new ExploreDeckCopyService(new ExploreService(lookup, upstream, new Cache()), new CollectionService(db, lookup, new CardHistoryService(db)), db);
        if (missing || failDuringLookup || failDuringWrite)
        {
            Task Copy() => service.Copy("owner", Id, "", default);
            if (failDuringWrite)
            {
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TEMP TRIGGER fail_copy BEFORE INSERT ON CollectionCardEvents
                    WHEN EXISTS (SELECT 1 FROM CollectionCards)
                    BEGIN SELECT RAISE(ABORT, 'copy insert'); END;
                    """);
                var failure = await Assert.ThrowsAsync<DbUpdateException>(Copy);
                Assert.Contains("copy insert", failure.GetBaseException().Message, StringComparison.Ordinal);
            }
            else if (missing)
            {
                var failure = await Assert.ThrowsAsync<InvalidResourceStateException>(Copy);
                Assert.Equal("Some average-deck cards are not available in the card catalog yet. Try again after the catalog updates.", failure.Message);
            }
            else
                Assert.Equal("Simulated catalog failure during copy", (await Assert.ThrowsAsync<InvalidOperationException>(Copy)).Message);
            db.ChangeTracker.Clear();
            Assert.False(await db.Collections.AnyAsync());
            Assert.False(await db.CollectionCards.AnyAsync());
            Assert.False(await db.DeckHistory.AnyAsync());
            Assert.False(await db.CollectionCardEvents.AnyAsync());
        }
        else
        {
            var result = await service.Copy("owner", Id, "", default);
            using var document = JsonDocument.Parse(EdhrecFixtures.Text(EdhrecFixtures.AverageDeck));
            var original = EdhrecAverageDeckParser.Parse(document);
            Assert.Equal(original.Sections.Sum(s => s.Cards.Sum(c => c.Q)) + original.Commanders.Length, result.Cards.Sum(c => c.Quantity));
            Assert.Equal(Id, result.CommanderOracleId);
            Assert.Equal("commander", result.Format);
            Assert.Equal(DeckChange.Copy, await db.DeckHistory.Select(h => h.Kind).SingleAsync());
            Assert.All(result.Cards, c =>
            {
                Assert.Single(lookup.Calls, id => id == c.OracleId);
                Assert.Equal(c.OracleId, c.CardDetails!.OracleId);
            });
            Assert.Single(await db.Collections.ToListAsync());
        }
        Assert.Empty(lookup.LockedCalls);
    }
}

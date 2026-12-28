using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Any Guid spelling of a card id is accepted (#30), so it has to resolve to the one
/// spelling Scryfall uses: the bulk catalog is keyed ordinally and collection rows are
/// matched by string, and an upper-case id must not miss the card or start a second row.
/// </summary>
public sealed class CardIdCanonicalTests : IDisposable
{
    private const string OracleId = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string PrintingId = "a471b306-4941-4e46-a0cb-d92895c16f8a";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-cardid-canonical", Guid.NewGuid().ToString("N"));

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Paths = new();
        public Dictionary<string, string> Replies { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get && Replies.TryGetValue(request.RequestUri.PathAndQuery, out var json))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://catalog.invalid/") };
    }

    private async Task<(BulkDataService Catalog, NoNetwork Network)> CatalogAsync()
    {
        Directory.CreateDirectory(_dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var network = new NoNetwork();
        var factory = new Factory(network);
        var catalog = new BulkDataService(
            new ScryfallService(factory, NullLogger<ScryfallService>.Instance, config), factory,
            NullLogger<BulkDataService>.Instance, config);
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"),
            $$"""{"oracle_id":"{{OracleId}}","name":"Sol Ring","type_line":"Artifact","cmc":1,"mana_cost":"{1}"}""");
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"),
            $$$"""{"id":"{{{PrintingId}}}","oracle_id":"{{{OracleId}}}","name":"Sol Ring","type_line":"Artifact","set":"lea","lang":"en","image_uris":{"normal":"https://img.invalid/n.jpg"}}""");
        await catalog.RebuildIndexesAsync();
        return (catalog, network);
    }

    [Fact]
    public async Task CatalogFindsACardByAnyGuidSpellingWithoutGoingOnline()
    {
        var (catalog, network) = await CatalogAsync();
        var upper = OracleId.ToUpperInvariant();

        Assert.Equal("Sol Ring", (await catalog.GetByOracleIdAsync(upper, CancellationToken.None))!.Name);
        Assert.Equal("Sol Ring", (await catalog.GetLocalByOracleIdAsync("{" + OracleId + "}"))!.Name);
        Assert.Equal("Sol Ring", (await catalog.GetByScryfallIdAsync(PrintingId.ToUpperInvariant(), CancellationToken.None))!.Name);
        Assert.Equal(PrintingId, Assert.Single(await catalog.GetPrintingsAsync(upper, CancellationToken.None)).ScryfallId);
        Assert.Equal(0, network.Calls);
    }

    [Fact]
    public async Task A_missing_printing_is_fetched_by_its_canonical_scryfall_id_even_for_a_known_card()
    {
        const string missing = "120e2b4b-afc7-4bf0-a09f-568e08f6bd8f";
        var (catalog, network) = await CatalogAsync();
        network.Replies["/cards/" + missing] = $$"""
            {"id":"{{missing}}","oracle_id":"{{OracleId}}","name":"Sol Ring","type_line":"Artifact",
             "set":"pfdn","collector_number":"1","finishes":["foil"]}
            """;
        Assert.Equal("Sol Ring", (await catalog.GetLocalByOracleIdAsync(OracleId))?.Name);
        Assert.Null(await catalog.GetLocalByScryfallIdAsync(missing));

        var card = await catalog.GetByScryfallIdAsync(missing.ToUpperInvariant());

        Assert.Equal(["/cards/" + missing], network.Paths);
        Assert.NotNull(card);
        Assert.Equal((OracleId, "Sol Ring", "pfdn", "1"), (card.OracleId, card.Name, card.SetCode, card.CollectorNumber));
    }

    [Fact]
    public async Task RulingsForAnyGuidSpellingAskForTheCatalogPrinting()
    {
        var (catalog, network) = await CatalogAsync();

        await catalog.GetRulingsAsync(OracleId.ToUpperInvariant(), CancellationToken.None);

        Assert.Equal(["/cards/" + PrintingId + "/rulings"], network.Paths);
    }

    [Fact]
    public async Task CollectionStoresOneRowWhicheverSpellingAddsTheCard()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var (catalog, _) = await CatalogAsync();
        var service = new CollectionService(db, catalog, new CardHistoryService(db));
        var collection = new Collection("user-1", "Binder");
        db.Collections.Add(collection);
        await db.SaveChangesAsync();

        await service.AddCardToCollectionAsync(collection.Id, "user-1",
            new AddCardToCollectionRequest(OracleId.ToUpperInvariant(), "{" + PrintingId + "}"));
        await service.AddCardToCollectionAsync(collection.Id, "user-1", new AddCardToCollectionRequest(OracleId, PrintingId));

        var row = Assert.Single(await db.CollectionCards.AsNoTracking().ToListAsync());
        Assert.Equal((OracleId, PrintingId, 2), (row.OracleId, row.ScryfallId, row.Quantity));

        // Re-pinning to the same printing in another spelling leaves the canonical id stored.
        await service.UpdateCollectionCardAsync(collection.Id, row.Id, "user-1",
            new UpdateCollectionCardRequest(2, 0, ScryfallId: PrintingId.ToUpperInvariant()));
        Assert.Equal(PrintingId, (await db.CollectionCards.AsNoTracking().SingleAsync()).ScryfallId);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

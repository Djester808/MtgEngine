using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Storage locations (#122): a location belongs to one user. Each read that turns a location id into a
/// name loads only the caller's locations, so a row that names someone else's id never shows their name.
/// </summary>
public sealed class StorageLocationOwnerScopeTests : IDisposable
{
    private const string Owner = "owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _collections;
    private readonly Collection _mine = new(Owner, "Mine");
    private readonly Collection _other = new(Owner, "Other");
    private readonly StorageLocation _boxA = new() { UserId = Owner, Name = "Box A" };
    private readonly StorageLocation _boxB = new() { UserId = Owner, Name = "Box B" };
    private readonly StorageLocation _theirs = new() { UserId = "stranger", Name = "Stranger shelf" };

    public StorageLocationOwnerScopeTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Collections.AddRange(_mine, _other);
        _db.StorageLocations.AddRange(_boxA, _boxB, _theirs);
        // o4 names a location that is not the owner's (a crafted row); o5 names none; _other holds a card too.
        _db.CollectionCards.AddRange(
            new CollectionCard(_mine.Id, "o1", "p1") { StorageLocationId = _boxB.Id },
            new CollectionCard(_mine.Id, "o2", "p2") { StorageLocationId = _boxA.Id },
            new CollectionCard(_mine.Id, "o4", "p4") { StorageLocationId = _theirs.Id },
            new CollectionCard(_mine.Id, "o5", "p5"),
            new CollectionCard(_other.Id, "o9", "p9") { StorageLocationId = _boxA.Id });
        _db.SaveChanges();
        _collections = new(_db, new Lookup(), new CardHistoryService(_db));
    }

    [Fact]
    public async Task ExportNamesTheOwnersLocationsAndNeverAnotherUsers()
    {
        var export = await new CollectionExportService(_collections, _db).ExportAsync(_mine.Id, Owner, "csv", default);

        var rows = export.Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).ToDictionary(l => l.Split(',')[3].Trim('"'), l => l[(l.LastIndexOf(',') + 1)..]);
        Assert.Equal("\"Box B\"", rows["o1"]);
        Assert.Equal("\"Box A\"", rows["o2"]);
        Assert.Equal("\"\"", rows["o4"]);
        Assert.DoesNotContain("Stranger", export.Content);
        // Only this collection's rows are exported, though another collection of the owner has one too.
        Assert.DoesNotContain("o9", export.Content);
    }

    [Fact]
    public async Task GroupByLocationOrdersByTheOwnersNamesAndLeavesAnotherUsersLocationUnnamed()
    {
        var service = new CollectionReadService(_db, _collections, new Lookup());

        var page = await service.PageAsync(_mine.Id, Owner, new() { Group = "location" }, default);

        // Box A, Box B, then the rows with no location of the owner's (o4's is not theirs to name).
        Assert.Equal(["o2", "o1", "o4", "o5"], page!.Cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task OtherGroupingsDoNotOrderByLocation()
    {
        var service = new CollectionReadService(_db, _collections, new Lookup());

        var page = await service.PageAsync(_mine.Id, Owner, new() { Group = "none" }, default);

        Assert.Equal(["o1", "o2", "o4", "o5"], page!.Cards.Select(c => c.OracleId));
    }

    [Fact]
    public async Task ALocationNameMayBeAsLongAsTheLimitAndNoLonger()
    {
        var service = new StorageLocationService(_db, TimeProvider.System);

        var created = await service.CreateAsync(Owner, new(new string('a', StorageLocation.NameMaxLength)), default);
        var tooLong = await Assert.ThrowsAsync<InvalidRequestException>(() => service.CreateAsync(Owner, new(new string('b', StorageLocation.NameMaxLength + 1)), default));

        Assert.Equal(StorageLocation.NameMaxLength, created.Location.Name.Length);
        Assert.Contains($"{StorageLocation.NameMaxLength} characters", tooLong.Message);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) => Task.FromResult<CardDefinition?>(null);
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Task.FromResult<CardDefinition?>(null);
    }
}

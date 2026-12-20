using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Storage locations (#122): a per-user list of boxes and binders a card row can name.</summary>
public sealed class StorageLocationServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly StorageLocationService _locations;
    private readonly Collection _collection = new("owner", "Cards");

    public StorageLocationServiceTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Collections.Add(_collection);
        _db.SaveChanges();
        _locations = new(_db, TimeProvider.System);
    }

    [Fact]
    public async Task CreateTrimsTheNameAndListsLocationsByName()
    {
        await _locations.CreateAsync("owner", new("  Red binder "), default);
        await _locations.CreateAsync("owner", new("Box A"), default);

        var list = await _locations.ListAsync("owner", default);

        Assert.Equal(["Box A", "Red binder"], list.Select(l => l.Name));
    }

    [Fact]
    public async Task CreatingTheSameNameTwiceReturnsTheExistingLocation()
    {
        var first = await _locations.CreateAsync("owner", new("Box A"), default);
        var again = await _locations.CreateAsync("owner", new("box a"), default);

        Assert.Equal(first.Location.Id, again.Location.Id);
        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Single(await _locations.ListAsync("owner", default));
    }

    [Fact]
    public async Task AnotherUsersLocationsAreNeitherListedNorRenamableNorDeletable()
    {
        var mine = await _locations.CreateAsync("owner", new("Box A"), default);

        Assert.Empty(await _locations.ListAsync("stranger", default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.RenameAsync("stranger", mine.Location.Id, new("Mine now"), default));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.DeleteAsync("stranger", mine.Location.Id, default));
        Assert.Equal("Box A", Assert.Single(await _locations.ListAsync("owner", default)).Name);
    }

    [Fact]
    public async Task TheSameNameIsAllowedForTwoUsers()
    {
        var mine = await _locations.CreateAsync("owner", new("Box A"), default);
        var theirs = await _locations.CreateAsync("other", new("Box A"), default);

        Assert.True(theirs.Created);
        Assert.NotEqual(mine.Location.Id, theirs.Location.Id);
    }

    [Fact]
    public async Task RenameChangesTheNameAndRenamingToTheSameNameIsANoOp()
    {
        var box = await _locations.CreateAsync("owner", new("Box A"), default);

        var renamed = await _locations.RenameAsync("owner", box.Location.Id, new(" Box B "), default);
        var again = await _locations.RenameAsync("owner", box.Location.Id, new("Box B"), default);

        Assert.Equal("Box B", renamed.Name);
        Assert.Equal(renamed, again);
    }

    [Fact]
    public async Task RenamingOntoAnotherLocationsNameIsAConflict()
    {
        await _locations.CreateAsync("owner", new("Box A"), default);
        var b = await _locations.CreateAsync("owner", new("Box B"), default);

        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _locations.RenameAsync("owner", b.Location.Id, new("BOX A"), default));
        Assert.Equal(["Box A", "Box B"], (await _locations.ListAsync("owner", default)).Select(l => l.Name));
    }

    [Fact]
    public async Task DeleteClearsTheLocationOnItsCardsAndLeavesOtherLocationsAlone()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);
        var b = await _locations.CreateAsync("owner", new("Box B"), default);
        var inA = new CollectionCard(_collection.Id, "o1", "p1") { StorageLocationId = a.Location.Id };
        var inB = new CollectionCard(_collection.Id, "o2", "p2") { StorageLocationId = b.Location.Id };
        _db.CollectionCards.AddRange(inA, inB);
        await _db.SaveChangesAsync();

        await _locations.DeleteAsync("owner", a.Location.Id, default);

        var rows = await _db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id);
        Assert.Null(rows[inA.Id].StorageLocationId);
        Assert.Equal(b.Location.Id, rows[inB.Id].StorageLocationId);
        Assert.Equal(["Box B"], (await _locations.ListAsync("owner", default)).Select(l => l.Name));
    }

    [Fact]
    public async Task DeleteGivesEveryCollectionThatLostTheLocationANewRevision()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);
        var untouched = new Collection("owner", "Other");
        _db.Collections.Add(untouched);
        _db.CollectionCards.Add(new CollectionCard(_collection.Id, "o1", "p1") { StorageLocationId = a.Location.Id });
        await _db.SaveChangesAsync();
        var before = await _db.Collections.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.UpdatedAt);
        await Task.Delay(20);

        await _locations.DeleteAsync("owner", a.Location.Id, default);

        var after = await _db.Collections.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.UpdatedAt);
        Assert.True(after[_collection.Id] > before[_collection.Id]);
        Assert.Equal(before[untouched.Id], after[untouched.Id]);
    }

    [Fact]
    public async Task UsageCountsEveryFinishOfTheRowsInThatLocationOnly()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);
        var b = await _locations.CreateAsync("owner", new("Box B"), default);
        _db.CollectionCards.AddRange(
            new CollectionCard(_collection.Id, "o1", "p1") { StorageLocationId = a.Location.Id, Quantity = 2, QuantityFoil = 3, QuantityEtched = 4 },
            new CollectionCard(_collection.Id, "o2", "p2") { StorageLocationId = a.Location.Id, Quantity = 1 },
            new CollectionCard(_collection.Id, "o3", "p3") { StorageLocationId = b.Location.Id, Quantity = 7 },
            new CollectionCard(_collection.Id, "o4", "p4") { Quantity = 5 });
        await _db.SaveChangesAsync();

        Assert.Equal(10, (await _locations.UsageAsync("owner", a.Location.Id, default)).Cards);
        Assert.Equal(7, (await _locations.UsageAsync("owner", b.Location.Id, default)).Cards);
    }

    [Fact]
    public async Task UsageLeavesOutADeletedCollectionAndAnEmptyLocationIsZero()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);
        var hidden = new Collection("owner", "Deleted") { DeletedAt = DateTime.UtcNow };
        _db.Collections.Add(hidden);
        _db.CollectionCards.Add(new CollectionCard(hidden.Id, "o1", "p1") { StorageLocationId = a.Location.Id, Quantity = 3 });
        await _db.SaveChangesAsync();

        Assert.Equal(0, (await _locations.UsageAsync("owner", a.Location.Id, default)).Cards);
    }

    [Fact]
    public async Task UsageOfAnotherUsersLocationIsNotFound()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.UsageAsync("stranger", a.Location.Id, default));
    }

    [Fact]
    public async Task DeletingAnAlreadyDeletedLocationIsNotFound()
    {
        var a = await _locations.CreateAsync("owner", new("Box A"), default);
        await _locations.DeleteAsync("owner", a.Location.Id, default);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.DeleteAsync("owner", a.Location.Id, default));
    }

    [Fact]
    public async Task ABlankNameIsRefused()
    {
        await Assert.ThrowsAsync<InvalidRequestException>(() => _locations.CreateAsync("owner", new("   "), default));
        Assert.Empty(await _locations.ListAsync("owner", default));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Setting a storage location on many rows through the bulk endpoint's service (#122).</summary>
public sealed class StorageLocationBulkTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionMetadataService _metadata;
    private readonly Collection _collection = new("owner", "Cards");
    private readonly CollectionCard _first;
    private readonly CollectionCard _second;
    private readonly CollectionCard _untouched;
    private readonly StorageLocation _box = new() { UserId = "owner", Name = "Box A" };
    private readonly StorageLocation _binder = new() { UserId = "owner", Name = "Binder" };
    private readonly StorageLocation _theirs = new() { UserId = "stranger", Name = "Their box" };

    public StorageLocationBulkTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _first = new(_collection.Id, "o1", "p1");
        _second = new(_collection.Id, "o2", "p2") { StorageLocationId = _binder.Id };
        _untouched = new(_collection.Id, "o3", "p3") { StorageLocationId = _binder.Id };
        _db.Collections.Add(_collection);
        _db.StorageLocations.AddRange(_box, _binder, _theirs);
        _db.CollectionCards.AddRange(_first, _second, _untouched);
        _db.SaveChanges();
        _metadata = new(_db, new ManualClock(), new CardHistoryService(_db), new ImportCatalog());
    }

    private async Task<Dictionary<Guid, Guid?>> LocationsAsync() =>
        await _db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.StorageLocationId);

    [Fact]
    public async Task BulkLocationSetsTheLocationOnEverySelectedRowOnly()
    {
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_first.Id, _second.Id], "location", LocationId: _box.Id), default);

        var rows = await LocationsAsync();
        Assert.Equal(2, result.Affected);
        Assert.Equal(_box.Id, rows[_first.Id]);
        Assert.Equal(_box.Id, rows[_second.Id]);
        Assert.Equal(_binder.Id, rows[_untouched.Id]);
    }

    [Fact]
    public async Task BulkLocationWithNoLocationClearsIt()
    {
        await _metadata.BulkAsync(_collection.Id, "owner", new([_second.Id], "location"), default);

        Assert.Null((await LocationsAsync())[_second.Id]);
    }

    [Fact]
    public async Task BulkLocationIsIdempotent()
    {
        await _metadata.BulkAsync(_collection.Id, "owner", new([_first.Id], "location", LocationId: _box.Id), default);
        await _metadata.BulkAsync(_collection.Id, "owner", new([_first.Id], "location", LocationId: _box.Id), default);

        Assert.Equal(_box.Id, (await LocationsAsync())[_first.Id]);
    }

    [Fact]
    public async Task AnotherUsersLocationIsNotFoundAndNothingChanges()
    {
        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            _metadata.BulkAsync(_collection.Id, "owner", new([_first.Id, _second.Id], "location", LocationId: _theirs.Id), default));

        var rows = await LocationsAsync();
        Assert.Null(rows[_first.Id]);
        Assert.Equal(_binder.Id, rows[_second.Id]);
    }

    [Fact]
    public async Task UndoPutsTheEarlierLocationsBack()
    {
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_first.Id, _second.Id], "location", LocationId: _box.Id), default);
        _db.ChangeTracker.Clear();

        await _metadata.UndoAsync(result.UndoToken, "owner", default);

        var rows = await LocationsAsync();
        Assert.Null(rows[_first.Id]);
        Assert.Equal(_binder.Id, rows[_second.Id]);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}

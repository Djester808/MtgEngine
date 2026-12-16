using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>A card row's storage location through add (the scanner's path), edit and move (#122).</summary>
public sealed class StorageLocationCardRowTests : IDisposable
{
    private const string Oracle = "0b0b0b0b-0000-0000-0000-000000000001";
    private const string Printing = "0c0c0c0c-0000-0000-0000-000000000001";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionService _service;
    private readonly Collection _collection = new("owner", "Cards");
    private readonly Collection _other = new("owner", "Trade binder");
    private readonly StorageLocation _box = new() { UserId = "owner", Name = "Box A" };
    private readonly StorageLocation _binder = new() { UserId = "owner", Name = "Binder" };
    private readonly StorageLocation _theirs = new() { UserId = "stranger", Name = "Their box" };

    public StorageLocationCardRowTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _db.Collections.AddRange(_collection, _other);
        _db.StorageLocations.AddRange(_box, _binder, _theirs);
        _db.SaveChanges();
        _service = new(_db, new Catalog(), new CardHistoryService(_db));
    }

    private sealed class Catalog : StubScryfallService
    {
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = Oracle, Name = "Card", SetCode = "lea" });

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = oracleId, Name = "Card", SetCode = "lea" });
    }

    private Task<CollectionCard> RowAsync(Guid collectionId) =>
        _db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == collectionId);

    [Fact]
    public async Task AddingWithALocationFilesTheNewRowThere()
    {
        var (card, _) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _box.Id), default);

        Assert.Equal(_box.Id, card.StorageLocationId);
        Assert.Equal(_box.Id, (await RowAsync(_collection.Id)).StorageLocationId);
    }

    [Fact]
    public async Task AScanFoldedIntoAnExistingRowMovesItToTheSessionLocation()
    {
        await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _binder.Id), default);

        var (card, created) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _box.Id), default);

        Assert.False(created);
        Assert.Equal(2, card.Quantity);
        Assert.Equal(_box.Id, (await RowAsync(_collection.Id)).StorageLocationId);
    }

    [Fact]
    public async Task AddingWithoutALocationKeepsTheRowsLocation()
    {
        await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _binder.Id), default);

        var (card, _) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing), default);

        Assert.Equal(_binder.Id, card.StorageLocationId);
    }

    [Fact]
    public async Task AddingWithAnotherUsersLocationIsNotFoundAndAddsNothing()
    {
        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _theirs.Id), default));

        Assert.False(await _db.CollectionCards.AnyAsync());
    }

    [Fact]
    public async Task AnEditSetsKeepsAndClearsTheLocation()
    {
        var (card, _) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing), default);

        var set = await _service.UpdateCollectionCardAsync(_collection.Id, card.Id, "owner", new(1, 0, StorageLocationId: _box.Id), default);
        var kept = await _service.UpdateCollectionCardAsync(_collection.Id, card.Id, "owner", new(2, 0), default);
        var cleared = await _service.UpdateCollectionCardAsync(_collection.Id, card.Id, "owner", new(2, 0, UpdateLocation: true), default);

        Assert.Equal(_box.Id, set.StorageLocationId);
        Assert.Equal(_box.Id, kept.StorageLocationId);
        Assert.Null(cleared.StorageLocationId);
        Assert.Null((await RowAsync(_collection.Id)).StorageLocationId);
    }

    [Fact]
    public async Task AnEditWithAnotherUsersLocationIsNotFoundAndChangesNothing()
    {
        var (card, _) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _box.Id), default);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() =>
            _service.UpdateCollectionCardAsync(_collection.Id, card.Id, "owner", new(3, 0, StorageLocationId: _theirs.Id), default));

        _db.ChangeTracker.Clear();
        var row = await RowAsync(_collection.Id);
        Assert.Equal(_box.Id, row.StorageLocationId);
        Assert.Equal(1, row.Quantity);
    }

    [Fact]
    public async Task MovingARowToAnotherCollectionKeepsItsLocation()
    {
        var (card, _) = await _service.AddCardToCollectionAsync(_collection.Id, "owner", new(Oracle, Printing, StorageLocationId: _box.Id), default);

        await _service.MoveCardAsync(_collection.Id, card.Id, "owner", new MoveCardRequest(_other.Id), default);

        Assert.Equal(_box.Id, (await RowAsync(_other.Id)).StorageLocationId);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}

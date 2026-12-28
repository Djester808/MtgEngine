using System.Data.Common;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Storage locations (#122): what a review found missing. Saved renames, the error texts, the
/// per-user cap on create and import, the create race, the ASCII name rule and Undo after a delete.</summary>
public sealed class StorageLocationReviewTests : IDisposable
{
    private const string Owner = "owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly StorageLocationService _locations;
    private readonly CollectionImportService _importer;
    private readonly Collection _collection = new(Owner, "Binder");

    public StorageLocationReviewTests()
    {
        _connection.Open();
        _db = NewDb();
        _db.Database.EnsureCreated();
        _db.Collections.Add(_collection);
        _db.SaveChanges();
        _locations = new(_db, TimeProvider.System);
        _importer = Importer(_db);
    }

    private MtgEngineDbContext NewDb(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).AddInterceptors(interceptors).Options);

    private static CollectionImportService Importer(MtgEngineDbContext db) =>
        new(db, ImportCatalog.Samples(), new CardHistoryService(db), TimeProvider.System, NullLogger<CollectionImportService>.Instance);

    private void Seed(string user, int count, string prefix)
    {
        _db.StorageLocations.AddRange(Enumerable.Range(0, count).Select(i => new StorageLocation { UserId = user, Name = $"{prefix}{i}" }));
        _db.SaveChanges();
    }

    private static CollectionImportLine Line(string language, string? location) => new(ImportCatalog.Bolt, language, "nonfoil", 1, Location: location);

    private static async Task<CollectionImportResultDto> ApplyAsync(CollectionImportService importer, Guid collectionId, params CollectionImportLine[] lines) =>
        await importer.ApplyAsync(await importer.PlanAsync(collectionId, Owner, new CollectionImportRequest(lines), default), Owner, default);

    private static string Csv(IEnumerable<string> locations, bool twoFinishes = false)
    {
        var cards = new List<CollectionCardDto>();
        var metadata = new Dictionary<Guid, CollectionCard>();
        var names = new Dictionary<Guid, string>();
        foreach (var name in locations)
        {
            var id = Guid.NewGuid();
            names[id] = name;
            var row = new CollectionCard { ScryfallId = ImportCatalog.Bolt, OracleId = "o", Quantity = 1, StorageLocationId = id };
            if (!twoFinishes)
                row.Language = CollectionMetadataService.Languages[cards.Count].Code;
            else if (cards.Count == 1)
                (row.Quantity, row.QuantityFoil) = (0, 1);
            metadata[row.Id] = row;
            cards.Add(new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = "o", Quantity = row.Quantity, QuantityFoil = row.QuantityFoil, CardDetails = new CardDto { Name = $"Bolt {cards.Count:D3}" } });
        }
        return CollectionExportService.Format(new CollectionDetailDto { Cards = [.. cards] }, metadata, "csv", names).Content;
    }

    private Task<CollectionImportPreviewDto> PreviewAsync(params string[] locations)
    {
        var bytes = Encoding.UTF8.GetBytes(Csv(locations));
        return _importer.PreviewAsync(_collection.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);
    }

    /// <summary>Runs once before the first save: another request makes the same location first.</summary>
    private sealed class RaceOnce(MtgEngineDbContext winner, string name) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (!_done)
            {
                _done = true;
                winner.StorageLocations.Add(new StorageLocation { UserId = Owner, Name = name });
                await winner.SaveChangesAsync(ct);
            }
            return result;
        }
    }

    [Fact]
    public async Task ARenameIsSavedNotOnlyTrackedByTheContextThatMadeIt()
    {
        var box = await _locations.CreateAsync(Owner, new("Box A"), default);

        await _locations.RenameAsync(Owner, box.Location.Id, new("Box Z"), default);

        await using var fresh = NewDb();
        Assert.Equal(["Box Z"], await fresh.StorageLocations.Select(l => l.Name).ToArrayAsync());
    }

    [Fact]
    public async Task EachRefusalCarriesItsOwnShortDetail()
    {
        var box = await _locations.CreateAsync(Owner, new("Box A"), default);
        var other = await _locations.CreateAsync(Owner, new("Box B"), default);

        Assert.Equal("Enter a location name up to 64 characters.", (await Assert.ThrowsAsync<InvalidRequestException>(() => _locations.CreateAsync(Owner, new(" "), default))).Message);
        Assert.Equal("Another location already has that name.", (await Assert.ThrowsAsync<InvalidResourceStateException>(() => _locations.RenameAsync(Owner, other.Location.Id, new("box a"), default))).Message);
        Assert.Equal("Location not found", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.RenameAsync(Owner, Guid.NewGuid(), new("X"), default))).Message);
        Assert.Equal("Location not found", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => _locations.DeleteAsync(Owner, Guid.NewGuid(), default))).Message);
        Assert.Equal("Location not found", (await Assert.ThrowsAsync<ResourceNotFoundException>(() => StorageLocationService.EnsureOwnedAsync(_db, Owner, Guid.NewGuid(), default))).Message);
        Assert.NotEqual(box.Location.Id, other.Location.Id);
    }

    [Fact]
    public async Task AFullListRefusesAnotherNameButStillAnswersAnExistingOneAndOtherUsersDoNotCount()
    {
        Seed("stranger", StorageLocation.MaxPerUser, "S");
        Seed(Owner, StorageLocation.MaxPerUser - 1, "L");
        Assert.True((await _locations.CreateAsync(Owner, new("last one"), default)).Created);

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => _locations.CreateAsync(Owner, new("one too many"), default));
        var again = await _locations.CreateAsync(Owner, new("LAST ONE"), default);

        Assert.Equal($"You can keep up to {StorageLocation.MaxPerUser} storage locations.", refused.Message);
        Assert.False(again.Created);
        Assert.Equal(StorageLocation.MaxPerUser, await _db.StorageLocations.CountAsync(l => l.UserId == Owner));
    }

    [Fact]
    public async Task AnImportThatWouldPassTheCapIsRefusedAndWritesNothing()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 1, "L");

        var refused = await Assert.ThrowsAsync<InvalidResourceStateException>(() => ApplyAsync(_importer, _collection.Id, Line("en", "New A"), Line("de", "New B")));

        Assert.Equal(StorageLocationNames.CapDetail, refused.Message);
        _db.ChangeTracker.Clear();
        Assert.Equal(StorageLocation.MaxPerUser - 1, await _db.StorageLocations.CountAsync());
        Assert.Empty(_db.CollectionCards);
    }

    [Fact]
    public async Task AnImportThatFillsTheListToTheCapIsAccepted()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 2, "L");

        await ApplyAsync(_importer, _collection.Id, Line("en", "New A"), Line("de", "New B"));

        Assert.Equal(StorageLocation.MaxPerUser, await _db.StorageLocations.CountAsync());
    }

    [Fact]
    public async Task ThePreviewListsTheNamesTheCommitWouldCreateOnceEachAndNotTheOnesTheOwnerHas()
    {
        _db.StorageLocations.Add(new StorageLocation { UserId = Owner, Name = "Bin" });
        _db.StorageLocations.Add(new StorageLocation { UserId = "stranger", Name = "Crate" });
        await _db.SaveChangesAsync();

        var preview = await PreviewAsync("Shelf", "bin", "SHELF", "Crate");

        Assert.Equal(["Shelf", "Crate"], preview.NewLocations!);
        Assert.Equal(4, preview.Matched);
    }

    [Fact]
    public async Task PreviewCountsOnlyTheFirstLocationForOneOwnedRowEvenAtTheLimit()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 1, "L");
        var bytes = Encoding.UTF8.GetBytes(Csv(["Shelf", "Box"], twoFinishes: true));
        var preview = await _importer.PreviewAsync(_collection.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal(["Shelf"], preview.NewLocations!);
        Assert.Equal(2, preview.Matched);
        Assert.Equal(["nonfoil", "foil"], preview.Rows.Select(r => r.Finish));
        await ApplyAsync(_importer, _collection.Id, [.. preview.Rows.Select(r => new CollectionImportLine(r.Match!.ScryfallId, r.Language, r.Finish, r.Quantity, Location: r.Location))]);
        var location = await _db.StorageLocations.SingleAsync(l => l.Name == "Shelf");
        Assert.Equal(location.Id, (await _db.CollectionCards.SingleAsync()).StorageLocationId);
    }

    [Fact]
    public async Task UnmatchedPrintingsDoNotConsumeLocationSlots()
    {
        var csv = Csv(["Unknown box"]).Replace(ImportCatalog.Bolt, string.Empty, StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(csv);
        var preview = await _importer.PreviewAsync(_collection.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);
        Assert.Equal("unmatched", Assert.Single(preview.Rows).Status);
        Assert.Empty(preview.NewLocations!);
    }

    [Fact]
    public async Task MixedPreviewReservesOnlyMatchedNonblankLocations()
    {
        var csv = Csv(["Unknown", "", "Shelf"]);
        var id = csv.IndexOf(ImportCatalog.Bolt, StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(csv.Remove(id, ImportCatalog.Bolt.Length));

        var preview = await _importer.PreviewAsync(_collection.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal(["unmatched", "matched", "matched"], preview.Rows.Select(r => r.Status));
        Assert.Equal(["Shelf"], preview.NewLocations!);
    }

    [Fact]
    public void UnassignedLocationsSortTogetherAfterNamedLocations()
    {
        var names = StorageLocationNames.Comparer;
        Assert.Equal(0, names.Compare(null, null));
        Assert.True(names.Compare(null, "Box") > 0);
        Assert.True(names.Compare("Box", null) < 0);
        Assert.Equal(names.GetHashCode("Az"), names.GetHashCode("aZ"));
    }

    [Fact]
    public async Task ThePreviewMarksRowsWhoseNewNameWouldPassTheCap()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 1, "L");

        var preview = await PreviewAsync("N1", "N2", "N1");

        Assert.Equal(["N1"], preview.NewLocations!);
        Assert.Equal(["matched", "invalid", "matched"], preview.Rows.Select(r => r.Status));
        Assert.Equal(StorageLocationNames.CapDetail, preview.Rows[1].Reason);
        Assert.Equal((2, 1), (preview.Matched, preview.Invalid));
    }

    [Fact]
    public async Task ThePreviewOfAFileWithoutLocationsListsNoNewNames()
    {
        Assert.Empty((await PreviewAsync("")).NewLocations!);
    }

    [Fact]
    public async Task ThePlainTextExportReadsBackWithItsNoteTagsAndLocation()
    {
        var shelf = Guid.NewGuid();
        var row = new CollectionCard { ScryfallId = ImportCatalog.Bolt, OracleId = "o", Quantity = 1, Notes = "kept | tags=x", StorageLocationId = shelf };
        CollectionFinishData.Write(row, "nonfoil", new CollectionFinishMetadata("NM", null, null, ["trade"], null));
        var collection = new CollectionDetailDto { Cards = [new CollectionCardDto { Id = row.Id, ScryfallId = row.ScryfallId, OracleId = "o", Quantity = 1, CardDetails = new CardDto { Name = "Bolt" } }] };
        var file = CollectionExportService.Format(collection, new Dictionary<Guid, CollectionCard> { [row.Id] = row }, "text", new Dictionary<Guid, string> { [shelf] = "Shelf, top" });
        var bytes = Encoding.UTF8.GetBytes(file.Content);

        var preview = await _importer.PreviewAsync(_collection.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        var read = Assert.Single(preview.Rows);
        Assert.Equal("matched", read.Status);
        Assert.Equal("Shelf, top", read.Location);
        Assert.Equal(["trade"], read.Tags!);
        Assert.Contains("kept", read.Notes);
        Assert.Equal(["Shelf, top"], preview.NewLocations!);
    }

    [Fact]
    public async Task TwoDifferentLocationsCannotBothTakeTheLastSlot()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 1, "L");
        await using var winner = NewDb();
        var other = new StorageLocationService(_db, new ConcurrentCreate(winner, "Last box"));
        var refusal = await Assert.ThrowsAsync<InvalidResourceStateException>(() => other.CreateAsync(Owner, new("Extra box"), default));

        Assert.Equal(StorageLocationNames.CapDetail, refusal.Message);
        Assert.Equal(StorageLocation.MaxPerUser, await _db.StorageLocations.CountAsync());
        Assert.True(await _db.StorageLocations.AnyAsync(l => l.Name == "Last box"));
    }

    // Another writer finishes while the caller prepares the new row, before the insert.
    private sealed class ConcurrentCreate(MtgEngineDbContext winner, string name) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            winner.StorageLocations.Add(new StorageLocation { UserId = Owner, Name = name });
            winner.SaveChanges();
            return DateTimeOffset.UnixEpoch;
        }
    }

    [Fact]
    public async Task TwoCreatesOfOneNameAtOnceAnswerTheWinnersRow()
    {
        await using var winner = NewDb();
        var created = await new StorageLocationService(_db, new ConcurrentCreate(winner, "Shelf")).CreateAsync(Owner, new("shelf"), default);

        Assert.False(created.Created);
        Assert.Equal("Shelf", created.Location.Name);
        Assert.Equal(1, await _db.StorageLocations.CountAsync());
    }

    [Fact]
    public async Task TwoImportsCreatingOneNameAtOnceBothEndUpOnTheWinnersLocation()
    {
        await using var winner = NewDb();
        await using var loserDb = NewDb(new RaceOnce(winner, "Shelf"));
        // An unchanged location may be tracked alongside the competing insert.
        Seed(Owner, 1, "Other");
        await loserDb.StorageLocations.LoadAsync();

        var result = await ApplyAsync(Importer(loserDb), _collection.Id, Line("en", "shelf"));

        Assert.Equal(1, result.Created);
        var location = await _db.StorageLocations.SingleAsync(l => l.Name == "Shelf");
        Assert.Equal("Shelf", location.Name);
        Assert.Equal(location.Id, (await _db.CollectionCards.SingleAsync()).StorageLocationId);
    }

    [Fact]
    public async Task AnImportRaceWithNoOtherTrackedLocationStillEndsOnTheWinnersLocation()
    {
        await using var winner = NewDb();
        await using var loserDb = NewDb(new RaceOnce(winner, "Shelf"));

        var result = await ApplyAsync(Importer(loserDb), _collection.Id, Line("en", "shelf"));

        Assert.Equal(1, result.Created);
        var location = await _db.StorageLocations.SingleAsync();
        Assert.Equal("Shelf", location.Name);
        Assert.Equal(location.Id, (await _db.CollectionCards.SingleAsync()).StorageLocationId);
    }

    [Fact]
    public async Task NamesThatDifferOnlyByANonAsciiCaseAreTwoLocationsInTheImportAsTheyAreInTheList()
    {
        var first = await _locations.CreateAsync(Owner, new("Ä box"), default);
        var second = await _locations.CreateAsync(Owner, new("ä box"), default);
        Assert.True(second.Created);
        Assert.NotEqual(first.Location.Id, second.Location.Id);

        await ApplyAsync(_importer, _collection.Id, Line("en", "Ö shelf"), Line("de", "ö shelf"), Line("ja", "Ä BOX"), Line("fr", "ä box"));

        var rows = await _db.CollectionCards.AsNoTracking().ToDictionaryAsync(c => c.Language, c => c.StorageLocationId);
        Assert.NotEqual(rows["en"], rows["de"]);
        Assert.Equal(first.Location.Id, rows["ja"]);
        Assert.Equal(second.Location.Id, rows["fr"]);
        Assert.Equal(4, await _db.StorageLocations.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoRestoresTheEarlierLocationOnlyIfItStillExists(bool deleteOriginal)
    {
        var binder = await _locations.CreateAsync(Owner, new("Binder"), default);
        var box = await _locations.CreateAsync(Owner, new("Box"), default);
        var row = new CollectionCard(_collection.Id, "o1", "p1") { StorageLocationId = binder.Location.Id };
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();
        var metadata = new CollectionMetadataService(_db, new ManualClock(), new CardHistoryService(_db), new ImportCatalog());
        var moved = await metadata.BulkAsync(_collection.Id, Owner, new([row.Id], "location", LocationId: box.Location.Id), default);
        if (deleteOriginal)
            await _locations.DeleteAsync(Owner, binder.Location.Id, default);
        _db.ChangeTracker.Clear();

        await metadata.UndoAsync(moved.UndoToken, Owner, default);

        Assert.Equal(deleteOriginal ? (Guid?)null : binder.Location.Id, (await _db.CollectionCards.AsNoTracking().SingleAsync()).StorageLocationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MutationUndoRestoresARemovedRowWithoutRevivingADeletedLocation(bool deleteOriginal)
    {
        var binder = await _locations.CreateAsync(Owner, new("Binder"), default);
        var row = new CollectionCard(_collection.Id, "o1", "p1", 1) { StorageLocationId = binder.Location.Id };
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();
        var mutations = new CollectionMutationUndoService(_db, new ManualClock(), new CardHistoryService(_db));
        var removed = await mutations.RunAsync(Owner, [_collection.Id], [row.OracleId], async () =>
        {
            _db.CollectionCards.Remove(row);
            return await _db.SaveChangesAsync();
        }, false, default);
        if (deleteOriginal)
            await _locations.DeleteAsync(Owner, binder.Location.Id, default);
        _db.ChangeTracker.Clear();

        Assert.True(await mutations.TryUndoAsync(removed.Token, Owner, default));

        var restored = await _db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal(row.Id, restored.Id);
        Assert.Equal(deleteOriginal ? (Guid?)null : binder.Location.Id, restored.StorageLocationId);
    }

    private sealed class LastSlotCommands : DbCommandInterceptor
    {
        public DbTransaction? CountTransaction { get; private set; }
        public DbTransaction? InsertTransaction { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase))
                CountTransaction = command.Transaction;
            if (command.CommandText.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
                InsertTransaction = command.Transaction;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task CreateHoldsTheSameWriteTransactionFromCountingThroughTakingTheLastSlot()
    {
        Seed(Owner, StorageLocation.MaxPerUser - 1, "Slot");
        var commands = new LastSlotCommands();
        await using var db = NewDb(commands);

        await new StorageLocationService(db, TimeProvider.System).CreateAsync(Owner, new("Last"), default);

        Assert.NotNull(commands.CountTransaction);
        Assert.Same(commands.CountTransaction, commands.InsertTransaction);
        Assert.Equal(StorageLocation.MaxPerUser, await _db.StorageLocations.CountAsync());
    }

    [Fact]
    public async Task SplittingARowIntoANewLanguageKeepsItsLocation()
    {
        var box = await _locations.CreateAsync(Owner, new("Box"), default);
        var row = new CollectionCard(_collection.Id, "o1", "p1", quantity: 2) { StorageLocationId = box.Location.Id };
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();
        var metadata = new CollectionMetadataService(_db, TimeProvider.System, new CardHistoryService(_db), new ImportCatalog());

        await metadata.UpdateAsync(_collection.Id, row.Id, Owner, new("ja", null, null, null, [], "nonfoil"), default);

        var japanese = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "ja");
        Assert.Equal(box.Location.Id, japanese.StorageLocationId);
    }

    private async Task<(Collection Wishlist, CollectionCard Wanted)> WishlistAsync()
    {
        var wishlist = new Collection(Owner, "Wanted") { Kind = CollectionKinds.Wishlist };
        _db.Collections.Add(wishlist);
        var wanted = new CollectionCard(wishlist.Id, "o1", ImportCatalog.Bolt);
        _db.CollectionCards.Add(wanted);
        await _db.SaveChangesAsync();
        return (wishlist, wanted);
    }

    [Fact]
    public async Task AWishlistRowCannotBeGivenALocationInBulkAndStaysWithoutOne()
    {
        var (wishlist, wanted) = await WishlistAsync();
        var box = await _locations.CreateAsync(Owner, new("Box"), default);
        var metadata = new CollectionMetadataService(_db, TimeProvider.System, new CardHistoryService(_db), new ImportCatalog());

        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => metadata.BulkAsync(wishlist.Id, Owner, new([wanted.Id], "location", LocationId: box.Location.Id), default));

        Assert.Equal(StorageLocationService.WishlistDetail, refused.Message);
        Assert.Null((await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == wanted.Id)).StorageLocationId);
        // Clearing a location on a wishlist row is allowed: there is nothing to refuse.
        await metadata.BulkAsync(wishlist.Id, Owner, new([wanted.Id], "location"), default);
    }

    [Fact]
    public async Task ImportingLocationsIntoAWishlistIsInvalidInThePreviewAndRefusedOnCommit()
    {
        var (wishlist, _) = await WishlistAsync();
        var bytes = Encoding.UTF8.GetBytes(Csv(["Shelf", ""]));

        var preview = await _importer.PreviewAsync(wishlist.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => ApplyAsync(_importer, wishlist.Id, Line("en", "Shelf"), Line("ja", null)));

        Assert.Equal(["invalid", "matched"], preview.Rows.Select(r => r.Status));
        Assert.Equal(StorageLocationService.WishlistDetail, preview.Rows[0].Reason);
        Assert.Empty(preview.NewLocations!);
        Assert.Equal(StorageLocationService.WishlistDetail, refused.Message);
        Assert.Empty(_db.StorageLocations);
    }

    [Fact]
    public async Task AWishlistFileWhoseEveryRowNamesALocationIsInvalidInThePreviewLikeTheCommit()
    {
        var (wishlist, _) = await WishlistAsync();
        var bytes = Encoding.UTF8.GetBytes(Csv(["Shelf", "Box"], twoFinishes: true));

        var preview = await _importer.PreviewAsync(wishlist.Id, Owner, new MemoryStream(bytes), bytes.Length, null, default);

        Assert.Equal(2, preview.Rows.Length);
        Assert.All(preview.Rows, r =>
        {
            Assert.Equal("invalid", r.Status);
            Assert.Equal(StorageLocationService.WishlistDetail, r.Reason);
        });
        Assert.Empty(preview.NewLocations!);
    }

    [Fact]
    public async Task AWishlistAcceptsAnImportWithoutLocations()
    {
        var (wishlist, _) = await WishlistAsync();
        var imported = await ApplyAsync(_importer, wishlist.Id, Line("ja", null));
        Assert.Equal(1, imported.Created);
        Assert.Empty(_db.StorageLocations);
    }

    [Fact]
    public async Task MovingALocatedRowIntoAWishlistLeavesItWithoutALocation()
    {
        var (wishlist, _) = await WishlistAsync();
        var box = await _locations.CreateAsync(Owner, new("Box"), default);
        var owned = new CollectionCard(_collection.Id, "o2", "p2") { StorageLocationId = box.Location.Id };
        _db.CollectionCards.Add(owned);
        await _db.SaveChangesAsync();
        var collections = new CollectionService(_db, new Lookup(), new CardHistoryService(_db));

        await collections.MoveCardAsync(_collection.Id, owned.Id, Owner, new(wishlist.Id), default);

        var arrived = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == wishlist.Id && c.OracleId == "o2");
        Assert.Null(arrived.StorageLocationId);
    }

    private sealed class Lookup : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) => Task.FromResult<CardDefinition?>(null);
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Task.FromResult<CardDefinition?>(null);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}

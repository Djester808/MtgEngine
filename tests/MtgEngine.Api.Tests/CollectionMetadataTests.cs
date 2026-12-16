using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class CollectionMetadataTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly MtgEngineDbContext _db;
    private readonly CollectionMetadataService _metadata;
    private readonly Clock _clock = new();
    private readonly Collection _collection = new("owner", "Cards");
    private readonly CollectionCard _row;
    public CollectionMetadataTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _row = new(_collection.Id, "oracle", "printing", 2, 1, "Notes") { PriceUsdAtAdd = 3.50m, PriceUsdFoilAtAdd = 7m };
        _db.Collections.Add(_collection);
        _db.CollectionCards.Add(_row);
        _db.SaveChanges();
        _metadata = new(_db, _clock, new CardHistoryService(_db));
    }
    [Fact]
    public async Task FinishMetadataIsIndependentAndMovingOneFinishToAnotherLanguageKeepsOtherCopies()
    {
        _row.QuantityEtched = 1;
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", "NM", 1m, "USD", ["regular"], "nonfoil"), default);
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", "LP", 2m, "EUR", ["foil"], "foil"), default);
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", "DMG", 3m, "JPY", ["etched"], "etched"), default);
        Assert.Equal("NM", (await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default, "nonfoil")).Condition);
        var foil = await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default, "foil");
        Assert.Equal(2m, foil.PurchasePrice);
        Assert.Equal("DMG", (await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default, "etched")).Condition);
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", foil with { Language = "ja" }, default);
        var rows = await _db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == _collection.Id).ToArrayAsync();
        var english = Assert.Single(rows, c => c.Language == "en");
        var japanese = Assert.Single(rows, c => c.Language == "ja");
        Assert.Equal(2, english.Quantity);
        Assert.Equal(0, english.QuantityFoil);
        Assert.Equal(1, english.QuantityEtched);
        Assert.Equal(1, japanese.QuantityFoil);
        var shared = JsonSerializer.Serialize(DomainMapper.ToDto(japanese, null));
        Assert.DoesNotContain("PurchasePrice", shared);
    }
    [Fact]
    public async Task A_finish_moved_to_another_language_takes_the_card_note_with_it()
    {
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("ja", null, null, null, [], "foil"), default);
        var japanese = await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "ja");
        Assert.Equal("Notes", japanese.Notes);
        Assert.Equal("Notes", (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "en")).Notes);
    }
    [Fact]
    public async Task A_finish_moved_onto_a_row_with_its_own_note_appends_the_card_note()
    {
        _db.CollectionCards.Add(new CollectionCard(_collection.Id, "oracle", "printing", 1, 0, "French copy") { Language = "fr" });
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("fr", null, null, null, [], "foil"), default);
        Assert.Equal("French copy\nNotes", (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "fr")).Notes);
    }
    [Theory]
    [InlineData(null, "Notes")]
    [InlineData("", "Notes")]
    [InlineData("Old Notes kept", "Old Notes kept\nNotes")]
    [InlineData(" Notes ", " Notes ")]
    [InlineData("French\nNotes", "French\nNotes")]
    public async Task A_finish_moved_onto_a_row_takes_the_note_unless_that_row_has_it_as_its_whole_note_or_a_whole_line(string? existing, string expected)
    {
        _db.CollectionCards.Add(new CollectionCard(_collection.Id, "oracle", "printing", 1, 0, existing) { Language = "fr" });
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("fr", null, null, null, [], "foil"), default);
        Assert.Equal(expected, (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "fr")).Notes);
    }
    [Theory]
    [InlineData("foil", "Bought NM", "Notes\nFoil: Bought NM")]
    [InlineData("etched", " NM ", "Notes\nEtched: NM")]
    [InlineData("nonfoil", "Notes", "Notes")]
    [InlineData("nonfoil", "Played", "Notes\nNonfoil: Played")]
    [InlineData(null, "Binder 3", "Notes\nBinder 3")]
    [InlineData("foil", "   ", "Notes")]
    public async Task A_finish_note_sent_by_the_old_client_joins_the_card_note_under_its_finish(string? finish, string sent, string expected)
    {
        _row.QuantityEtched = 1;
        await _db.SaveChangesAsync();
        var request = new CollectionMetadataRequest("en", null, null, null, [], finish, sent);
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", request, default);
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", request, default);
        Assert.Equal(expected, (await _db.CollectionCards.AsNoTracking().SingleAsync()).Notes);
    }
    [Fact]
    public async Task A_finish_note_may_fill_the_card_note_to_its_limit_but_not_past_it()
    {
        // "\nFoil: x" is eight characters.
        _row.Notes = new string('a', CardRowLimits.Notes - 7);
        await _db.SaveChangesAsync();
        var refused = await Assert.ThrowsAsync<InvalidRequestException>(() => _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", null, null, null, [], "foil", "x"), default));
        Assert.Equal("The card's note would pass 4,000 characters. Shorten it first.", refused.Message);
        Assert.Equal(CardRowLimits.Notes - 7, (await _db.CollectionCards.AsNoTracking().SingleAsync()).Notes!.Length);
        _row.Notes = new string('a', CardRowLimits.Notes - 8);
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", null, null, null, [], "foil", "x"), default);
        Assert.Equal(CardRowLimits.Notes, (await _db.CollectionCards.AsNoTracking().SingleAsync()).Notes!.Length);
    }
    [Fact]
    public async Task A_card_note_already_past_the_limit_does_not_block_a_save_that_adds_nothing()
    {
        _row.Notes = new string('a', CardRowLimits.Notes + 10);
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("en", "LP", null, null, [], "foil"), default);
        Assert.Equal("LP", (await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default, "foil")).Condition);
    }
    [Fact]
    public async Task A_finish_moved_onto_a_row_with_the_same_multi_line_note_does_not_repeat_it()
    {
        _row.Notes = "Binder 3\nPage 2";
        _db.CollectionCards.Add(new CollectionCard(_collection.Id, "oracle", "printing", 1, 0, "Binder 3\nPage 2") { Language = "fr" });
        await _db.SaveChangesAsync();
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("fr", null, null, null, [], "foil"), default);
        Assert.Equal("Binder 3\nPage 2", (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Language == "fr")).Notes);
    }
    [Fact]
    public async Task Metadata_is_owner_only_validated_and_purchase_money_never_enters_shared_card_dtos()
    {
        var request = new CollectionMetadataRequest("FR", "lp", 12.34m, "eur", ["Trade", "Trade"]);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _metadata.UpdateAsync(_collection.Id, _row.Id, "stranger", request, default));
        await _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", request, default);
        var actual = await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default);
        Assert.Equal("fr", actual.Language);
        Assert.Equal("LP", actual.Condition);
        Assert.Equal(12.34m, actual.PurchasePrice);
        Assert.Equal("EUR", actual.Currency);
        Assert.Single(actual.Tags);
        var shared = JsonSerializer.Serialize(DomainMapper.ToDto(_row, null));
        Assert.DoesNotContain("PurchasePrice", shared);
        Assert.DoesNotContain("PurchaseCurrency", shared);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _metadata.GetAsync(_collection.Id, _row.Id, "stranger", default));
        await Assert.ThrowsAsync<InvalidRequestException>(() => _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", request with { Condition = "invalid" }, default));
    }
    [Fact]
    public async Task Bulk_tag_cannot_grow_the_legacy_tag_list_even_when_each_finish_has_room()
    {
        CollectionFinishData.PreserveOwned(_row);
        _row.TagsJson = JsonSerializer.Serialize(Enumerable.Range(1, 20).Select(i => $"Tag {i}"));
        await _db.SaveChangesAsync();

        var rejected = await Assert.ThrowsAsync<InvalidRequestException>(() =>
            _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id], "tag", "New tag"), default));

        Assert.Equal("Use at most 20 tags, each up to 64 characters.", rejected.Message);
        Assert.Empty((await _metadata.GetAsync(_collection.Id, _row.Id, "owner", default, "foil")).Tags);
    }
    [Fact]
    public async Task Language_is_part_of_the_printing_key_and_cannot_overwrite_another_language()
    {
        var french = new CollectionCard(_collection.Id, "oracle", "printing") { Language = "fr" };
        _db.CollectionCards.Add(french);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _metadata.UpdateAsync(_collection.Id, _row.Id, "owner", new("fr", null, null, null, []), default));
        Assert.Equal(2, await _db.CollectionCards.CountAsync());
    }
    [Theory]
    [InlineData("tag")]
    [InlineData("untag")]
    [InlineData("condition")]
    [InlineData("remove")]
    public async Task Every_bulk_action_can_be_undone_without_losing_quantities_or_metadata(string action)
    {
        _row.TagsJson = "[\"Trade\"]";
        _row.Condition = "LP";
        _row.PurchasePrice = 12m;
        _row.PurchaseCurrency = "USD";
        await _db.SaveChangesAsync();
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id], action, "Trade", "NM"), default);
        Assert.Equal(1, result.Affected);
        await _metadata.UndoAsync(result.UndoToken, "owner", default);
        var restored = await _db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal(2, restored.Quantity);
        Assert.Equal(1, restored.QuantityFoil);
        Assert.Equal("LP", restored.Condition);
        Assert.Equal(12m, restored.PurchasePrice);
        Assert.Equal(3.50m, restored.PriceUsdAtAdd);
        Assert.Equal("[\"Trade\"]", restored.TagsJson);
        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _metadata.UndoAsync(result.UndoToken, "owner", default));
    }
    [Fact]
    public async Task Undo_refuses_newer_changes_instead_of_overwriting_them()
    {
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id], "condition", Condition: "NM"), default);
        await _db.CollectionCards.Where(c => c.Id == _row.Id).ExecuteUpdateAsync(c => c.SetProperty(x => x.Notes, "Newer notes"));
        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _metadata.UndoAsync(result.UndoToken, "owner", default));
        Assert.Equal("Newer notes", (await _db.CollectionCards.AsNoTracking().SingleAsync()).Notes);
    }
    [Fact]
    public async Task Undo_is_owner_scoped_and_expires_after_five_seconds()
    {
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id], "remove"), default);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _metadata.UndoAsync(result.UndoToken, "stranger", default));
        _clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<InvalidResourceStateException>(() => _metadata.UndoAsync(result.UndoToken, "owner", default));
        Assert.Empty(await _db.CollectionCards.ToArrayAsync());
    }
    [Fact]
    public async Task Bulk_mutation_rejects_a_missing_row_before_changing_anything()
    {
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id, Guid.NewGuid()], "remove"), default));
        Assert.Single(await _db.CollectionCards.ToArrayAsync());
    }
    [Fact]
    public async Task Undo_does_not_touch_an_unselected_row()
    {
        var other = new CollectionCard(_collection.Id, "other", "other-printing");
        _db.CollectionCards.Add(other);
        await _db.SaveChangesAsync();
        var result = await _metadata.BulkAsync(_collection.Id, "owner", new([_row.Id], "tag", "Trade"), default);
        await _db.CollectionCards.Where(c => c.Id == other.Id).ExecuteUpdateAsync(c => c.SetProperty(x => x.Quantity, 9));
        await _metadata.UndoAsync(result.UndoToken, "owner", default);
        Assert.Equal(9, (await _db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == other.Id)).Quantity);
    }
    public void Dispose() { _db.Dispose(); _connection.Dispose(); }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now += value;
    }
}

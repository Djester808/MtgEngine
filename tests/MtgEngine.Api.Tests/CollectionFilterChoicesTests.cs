using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class CollectionFilterChoicesTests : IDisposable
{
    private const string Owner = "owner";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Commands _commands = new();
    private readonly MtgEngineDbContext _db;
    private readonly CollectionReadCache _cache = new();
    private readonly Collection _binder = new(Owner, "Binder");
    private readonly StorageLocation _box = new() { UserId = Owner, Name = "Box" };
    private readonly CollectionService _cards;
    private readonly CollectionReadService _reads;

    private sealed class Commands : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override InterceptionResult<DbCommand> CommandCreating(CommandCorrelatedEventData eventData, InterceptionResult<DbCommand> result)
        {
            Count++;
            return result;
        }
    }

    private sealed class Catalog : StubScryfallService, ICardLookup
    {
        public (string? Name, DateOnly? ReleasedAt) GetLocalSet(string code) => code switch
        {
            "zzz" => ("Alpha", new(2020, 1, 1)),
            "aaa" => ("Beta", new(2020, 1, 1)),
            "ccc" or "ddd" => ("Same", new(2019, 1, 1)),
            _ => default
        };

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(oracleId switch
            {
                "pair" => new() { OracleId = oracleId, CardTypes = CardType.Creature, Cmc = 7, ColorIdentity = [ManaColor.Green, ManaColor.Blue], Rarity = "rare", SetCode = "ABC" },
                "six" or "twin" => new() { OracleId = oracleId, CardTypes = CardType.Land, Cmc = 6, SetCode = "abc", Rarity = "common" },
                "other-set" => new() { OracleId = oracleId, CardTypes = CardType.Land, Cmc = 6, SetCode = "xyz", Rarity = "common" },
                "both" => new() { OracleId = oracleId, CardTypes = CardType.Artifact | CardType.Creature, Cmc = 6, SetCode = "abc", Rarity = "common" },
                "unmapped" => new() { OracleId = oracleId, CardTypes = CardType.Land, Cmc = 6, SetCode = "abc", Rarity = "common", ColorIdentity = [ManaColor.Colorless] },
                "partial" => new() { OracleId = oracleId, Cmc = 6, SetCode = " ", Rarity = "" },
                "high" => new() { OracleId = oracleId, CardTypes = CardType.Creature, Cmc = 12, ColorIdentity = [ManaColor.White], SetCode = " ", Rarity = "" },
                _ => null
            });
    }

    public CollectionFilterChoicesTests()
    {
        _connection.Open();
        _db = new(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(_connection).AddInterceptors(_commands).Options);
        _db.Database.EnsureCreated();
        _db.Collections.Add(_binder);
        _db.StorageLocations.Add(_box);
        _db.SaveChanges();
        var catalog = new Catalog();
        _cards = new(_db, catalog, new CardHistoryService(_db));
        _reads = new(_db, _cards, catalog, _cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    // Read the wire fields so these tests also compile against the old two-field response.
    private async Task<JsonElement> ChoicesAsync(string? prefix = null) =>
        JsonSerializer.SerializeToElement(await _reads.FilterChoicesAsync(_binder.Id, Owner, prefix, default), JsonSerializerOptions.Web);

    private static string[] Values(JsonElement choices, string field) => choices.GetProperty(field).Deserialize<string[]>()!;

    private CollectionCard Filed(string oracleId) => new(_binder.Id, oracleId)
    {
        StorageLocationId = _box.Id,
        Condition = "NM",
        TagsJson = "[\"Keep\"]"
    };

    private static void AssertUniform(JsonElement choices, params string[] fields) =>
        Assert.Equal(fields.Order(StringComparer.Ordinal), Values(choices, "uniform").Order(StringComparer.Ordinal));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_uniform_choice_preserves_rows_and_copies_for_one_card_or_two_alike(bool two)
    {
        _db.CollectionCards.Add(Filed("six"));
        // A row with no copies takes no part, though it differs in every field.
        _db.CollectionCards.Add(new CollectionCard(_binder.Id, "missing") { Quantity = 0, Language = "ja" });
        if (two)
        {
            var twin = Filed("twin");
            twin.Quantity = 3;
            twin.TagsJson = "[\"KEEP\"]";
            _db.CollectionCards.Add(twin);
        }
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync("ke");
        AssertUniform(choices, "types", "colors", "cmc", "rarities", "finish", "condition", "language", "set", "location", "tags");
        string Only(string field) => Assert.Single(Values(choices, field));
        async Task<CollectionDetailDto> PageAsync(CollectionPageQuery query) =>
            (await _reads.PageAsync(_binder.Id, Owner, query, default))!;

        var baseline = await PageAsync(new());
        Assert.Equal(two ? (2, 4) : (1, 1), (baseline.PageData!.Total, baseline.PageData.MatchingCopies));
        foreach (var field in Values(choices, "uniform"))
        {
            CollectionPageQuery filter = field switch
            {
                "types" => new() { Types = [Only(field)] },
                "colors" => new() { Colors = [Only(field)], ColorMode = "includes" },
                "cmc" => new() { Cmc = Only(field) },
                "rarities" => new() { Rarities = [Only(field)] },
                "finish" => new() { Finish = Only(field) },
                "condition" => new() { Condition = Only(field) },
                "language" => new() { Language = Only(field) },
                "set" => new() { Set = Assert.Single(choices.GetProperty(field).EnumerateArray()).GetProperty("code").GetString() },
                "location" => new() { Location = Assert.Single(choices.GetProperty(field).EnumerateArray()).GetProperty("id").GetString() },
                "tags" => new() { Tag = Only(field) },
                _ => throw new InvalidOperationException(field)
            };
            var filtered = await PageAsync(filter);
            Assert.Equal(baseline.Cards.Select(row => row.Id), filtered.Cards.Select(row => row.Id));
            Assert.Equal(baseline.PageData.Total, filtered.PageData!.Total);
            Assert.Equal(baseline.PageData.MatchingCopies, filtered.PageData.MatchingCopies);
        }
        AssertUniform(await ChoicesAsync("absent"), "types", "colors", "cmc", "rarities", "finish", "condition", "language", "set", "location");
    }

    [Fact]
    public async Task Missing_metadata_on_another_row_keeps_single_choices_selective()
    {
        _db.CollectionCards.AddRange(Filed("six"), new CollectionCard(_binder.Id, "other-set") { Language = " " });
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync();
        Assert.Equal(["NM"], Values(choices, "condition"));
        Assert.Equal(["Keep"], Values(choices, "tags"));
        Assert.Equal(["en"], Values(choices, "language"));
        Assert.True(choices.GetProperty("hasNoLocation").GetBoolean());
        AssertUniform(choices, "types", "colors", "cmc", "rarities", "finish");
    }

    [Theory]
    [InlineData("NM", true, 3, "condition", "tags")]
    [InlineData("NM", false, 1, "condition")]
    [InlineData(null, true, 1, "tags")]
    public async Task Mixed_finishes_require_condition_and_tag_on_every_copy(
        string? condition, bool tagged, int copies, params string[] shared)
    {
        var row = Filed("six");
        row.QuantityFoil = 2;
        CollectionFinishData.Write(row, "foil", CollectionFinishData.Read(row, "foil") with
        {
            Condition = condition,
            Tags = tagged ? ["Keep"] : []
        });
        _db.CollectionCards.Add(row);
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync();
        Assert.Equal(["nonfoil", "foil"], Values(choices, "finish"));
        Assert.Equal(["NM"], Values(choices, "condition"));
        Assert.Equal(["Keep"], Values(choices, "tags"));
        AssertUniform(choices, [.. shared, "types", "colors", "cmc", "rarities", "language", "set", "location"]);
        var page = await _reads.PageAsync(_binder.Id, Owner, new() { Condition = "NM", Tag = "Keep" }, default);
        Assert.Equal(copies, page!.PageData!.MatchingCopies);
    }

    [Theory]
    [InlineData("both", "colors", "cmc", "rarities", "set")]
    [InlineData("pair", "types", "cmc", "rarities", "set")]
    public async Task A_single_card_can_offer_multiple_types_or_colors(string oracleId, params string[] single)
    {
        _db.CollectionCards.Add(Filed(oracleId));
        await _db.SaveChangesAsync();

        AssertUniform(await ChoicesAsync(), [.. single, "finish", "condition", "language", "location", "tags"]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unmapped", "types", "cmc", "rarities", "set")]
    [InlineData("partial", "colors", "cmc")]
    public async Task Unknown_catalog_values_cannot_be_uniform(string oracleId, params string[] known)
    {
        _db.CollectionCards.AddRange(Filed("six"), Filed(oracleId));
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync();
        Assert.Equal(["C"], Values(choices, "colors"));
        AssertUniform(choices, [.. known, "finish", "condition", "language", "location", "tags"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unavailable_location_rules_out_uniform_location_even_with_one_visible_choice(bool includeVisible)
    {
        var other = new StorageLocation { UserId = "other", Name = "Private" };
        var row = Filed("six");
        row.StorageLocationId = other.Id;
        _db.StorageLocations.Add(other);
        _db.CollectionCards.Add(row);
        if (includeVisible)
            _db.CollectionCards.Add(Filed("twin"));
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync();
        var locations = choices.GetProperty("location").EnumerateArray();
        if (includeVisible)
            Assert.Equal(_box.Id, Assert.Single(locations).GetProperty("id").GetGuid());
        else
            Assert.Empty(locations);
        Assert.False(choices.GetProperty("hasNoLocation").GetBoolean());
        AssertUniform(choices, "types", "colors", "cmc", "rarities", "finish", "condition", "language", "set", "tags");
    }

    [Fact]
    public async Task Active_page_filters_and_one_prefix_match_do_not_hide_other_binder_values()
    {
        var other = Filed("pair");
        other.TagsJson = "[\"Keep\",\"Trade\"]";
        other.Language = "ja";
        other.Condition = "LP";
        _db.CollectionCards.AddRange(Filed("six"), other);
        await _db.SaveChangesAsync();

        var page = await _reads.PageAsync(_binder.Id, Owner, new() { Tag = "Trade", Types = ["Creature"] }, default);
        Assert.Equal("pair", Assert.Single(page!.Cards).OracleId);
        var choices = await ChoicesAsync("Ke");
        Assert.Equal(["Keep"], Values(choices, "tags"));
        AssertUniform(choices, "finish", "set", "location");
    }

    [Fact]
    public async Task Choices_match_the_nonempty_page_filters()
    {
        var pair = new CollectionCard(_binder.Id, "pair") { QuantityEtched = 1, StorageLocationId = _box.Id, Condition = "HP" };
        CollectionFinishData.Write(pair, "nonfoil", CollectionFinishData.Read(pair, "nonfoil") with { Condition = null, Tags = ["Keep"] });
        CollectionFinishData.Write(pair, "etched", CollectionFinishData.Read(pair, "etched") with { Condition = "LP", Tags = ["Trade"] });
        _db.CollectionCards.AddRange(pair, new CollectionCard(_binder.Id, "six") { Condition = "NM" },
            new CollectionCard(_binder.Id, "high") { Language = "ja" });
        await _db.SaveChangesAsync();

        var choices = await ChoicesAsync();
        var snapshot = (await _cards.GetCollectionAsync(_binder.Id, Owner, default))!;
        int Hits(CollectionPageQuery query) => CollectionReadService.Project(snapshot, query).PageData!.Total;
        void Check(string field, string[] expected, string[] absent, Func<string, CollectionPageQuery> filter)
        {
            var offered = Values(choices, field);
            Assert.Equal(expected, offered);
            Assert.All(offered, value => Assert.True(Hits(filter(value)) > 0, $"{field}={value}"));
            Assert.All(absent, value => Assert.Equal(0, Hits(filter(value))));
        }

        AssertUniform(choices);
        Check("colors", ["W", "U", "G", "C", "M"], ["B", "R"], v => new() { Colors = [v], ColorMode = "includes" });
        Check("cmc", ["6", "7+"], ["0", "1", "2", "3", "4", "5"], v => new() { Cmc = v });
        Check("types", ["Creature", "Land"], [.. Enum.GetNames<CardTypeDto>().Except(["Creature", "Land"])], v => new() { Types = [v] });
        Check("rarities", ["common", "rare"], ["uncommon", "mythic", "special", "bonus"], v => new() { Rarities = [v] });
        Check("finish", ["nonfoil", "etched"], ["foil"], v => new() { Finish = v });
        Check("condition", ["LP", "NM"], ["MP", "HP", "DMG"], v => new() { Condition = v });
        Check("language", ["en", "ja"], [.. CollectionMetadataService.Languages.Select(l => l.Code).Except(["en", "ja"])], v => new() { Language = v });
        Check("tags", ["Keep", "Trade"], ["Other"], v => new() { Tag = v });
        var set = Assert.Single(choices.GetProperty("set").EnumerateArray());
        Assert.Equal("abc", set.GetProperty("code").GetString());
        Assert.Equal("ABC", set.GetProperty("name").GetString());
        Assert.Equal(2, Hits(new() { Set = set.GetProperty("code").GetString() }));
        Assert.Equal(0, Hits(new() { Set = "xyz" }));
        var location = Assert.Single(choices.GetProperty("location").EnumerateArray());
        Assert.Equal(_box.Id, location.GetProperty("id").GetGuid());
        Assert.Equal(1, Hits(new() { Location = location.GetProperty("id").GetString() }));
        Assert.Equal(0, Hits(new() { Location = Guid.NewGuid().ToString() }));
        Assert.True(choices.GetProperty("hasNoLocation").GetBoolean());
        Assert.Equal(2, Hits(new() { Location = "none" }));
        Assert.True(choices.GetProperty("duplicatesOnly").GetBoolean());
        Assert.Equal(1, Hits(new() { DuplicatesOnly = true }));
        Assert.Equal(2, Hits(new() { Cmc = "7+" }));
        Assert.Equal(3, Hits(new() { Cmc = "6+" }));
        Assert.Equal(1, Hits(new() { Cmc = "12" }));
        Assert.Equal(0, Hits(new() { Condition = "LP", Tag = "Keep" }));

        var single = snapshot with { Cards = [snapshot.Cards.Single(row => row.OracleId == "high") with { StorageLocationId = _box.Id }] };
        var limited = JsonSerializer.SerializeToElement(CollectionFilterIndex.For(single, null, default).Match(null), JsonSerializerOptions.Web);
        Assert.Equal(["W"], Values(limited, "colors"));
        Assert.Equal(["7+"], Values(limited, "cmc"));
        Assert.False(limited.GetProperty("duplicatesOnly").GetBoolean());
        Assert.Empty(CollectionReadService.Project(single, new() { DuplicatesOnly = true }).Cards);
        Assert.False(limited.GetProperty("hasNoLocation").GetBoolean());
        Assert.Empty(CollectionReadService.Project(single, new() { Location = "none" }).Cards);
    }

    [Fact]
    public void Two_rows_with_two_copies_each_still_offer_duplicates()
    {
        var snapshot = new CollectionDetailDto { Cards = [new() { Quantity = 2 }, new() { Quantity = 2 }] };

        Assert.True(CollectionFilterIndex.For(snapshot, null, default).Match(null).DuplicatesOnly);
    }

    [Fact]
    public void Sets_released_the_same_day_go_by_name_then_code_and_undated_sets_come_last()
    {
        var snapshot = new CollectionDetailDto
        {
            Cards = [.. new[] { "eee", "ddd", "aaa", "ccc", "zzz" }
                .Select(code => new CollectionCardDto { Quantity = 1, CardDetails = new() { SetCode = code } })]
        };

        var sets = CollectionFilterIndex.For(snapshot, new Catalog(), default).Match(null).Set;

        Assert.Equal(["zzz", "aaa", "ccc", "ddd", "eee"], sets.Select(set => set.Code));
    }

    [Fact]
    public void Missing_details_keep_real_copy_metadata_and_empty_finishes_and_rows_contribute_nothing()
    {
        var snapshot = new CollectionDetailDto
        {
            Cards =
            [
                new() { QuantityFoil = 1, Condition = "MP", Tags = ["Saved"], FinishData = new() { ["etched"] = new("HP", ["Gone"], null, null) } },
                new() { Language = "de", CardDetails = new() { CardTypes = [CardTypeDto.Land], SetCode = "xyz", Rarity = "rare", ColorIdentity = [ManaColorDto.R] } }
            ]
        };
        var choices = JsonSerializer.SerializeToElement(CollectionFilterIndex.For(snapshot, null, default).Match(null), JsonSerializerOptions.Web);
        Assert.Equal(["C"], Values(choices, "colors"));
        Assert.Equal(["foil"], Values(choices, "finish"));
        Assert.Equal(["MP"], Values(choices, "condition"));
        Assert.Equal(["Saved"], Values(choices, "tags"));
        Assert.Equal(["en"], Values(choices, "language"));
        foreach (var field in new[] { "types", "cmc", "rarities", "set", "location" })
            Assert.Empty(choices.GetProperty(field).EnumerateArray());
        Assert.Single(CollectionReadService.Project(snapshot, new() { Colors = ["C"], Condition = "MP", Tag = "Saved" }).Cards);
        Assert.Empty(CollectionReadService.Project(snapshot, new() { Cmc = "0" }).Cards);
    }

    [Fact]
    public async Task Only_used_owner_locations_appear_and_renames_are_visible_on_the_cached_snapshot()
    {
        var foreign = new StorageLocation { UserId = "other", Name = "Private" };
        var album = new StorageLocation { UserId = Owner, Name = "album" };
        _db.StorageLocations.AddRange(foreign, album, new StorageLocation { UserId = Owner, Name = "Unused" });
        _db.CollectionCards.AddRange(new CollectionCard(_binder.Id, "a") { StorageLocationId = _box.Id },
            new CollectionCard(_binder.Id, "b") { StorageLocationId = album.Id },
            new CollectionCard(_binder.Id, "c") { StorageLocationId = foreign.Id });
        await _db.SaveChangesAsync();
        async Task<StorageLocationDto[]> LocationsAsync() =>
            (await ChoicesAsync()).GetProperty("location").Deserialize<StorageLocationDto[]>(JsonSerializerOptions.Web)!;

        Assert.Equal([new StorageLocationDto(album.Id, "album"), new StorageLocationDto(_box.Id, "Box")], await LocationsAsync());
        Assert.Null(await _reads.FilterChoicesAsync(_binder.Id, "other", null, default));
        await new StorageLocationService(_db, TimeProvider.System).RenameAsync(Owner, album.Id, new("Shelf"), default);
        Assert.Equal([new StorageLocationDto(_box.Id, "Box"), new StorageLocationDto(album.Id, "Shelf")], await LocationsAsync());
    }

    [Fact]
    public async Task Next_choices_follow_add_finish_edit_language_split_location_and_remove()
    {
        var empty = await ChoicesAsync();
        Assert.Empty(Values(empty, "finish"));
        Assert.False(empty.GetProperty("hasNoLocation").GetBoolean());
        var (card, _) = await _cards.AddCardToCollectionAsync(_binder.Id, Owner, new(Guid.NewGuid().ToString()), default);
        var added = await ChoicesAsync();
        Assert.Equal(["nonfoil"], Values(added, "finish"));
        Assert.True(added.GetProperty("hasNoLocation").GetBoolean());
        AssertUniform(added, "finish", "language");
        Assert.False(added.GetProperty("duplicatesOnly").GetBoolean());
        _db.ChangeTracker.Clear();
        await _cards.UpdateCollectionCardAsync(_binder.Id, card.Id, Owner, new(1, 1, StorageLocationId: _box.Id), default);
        var edited = await ChoicesAsync();
        Assert.Equal(["nonfoil", "foil"], Values(edited, "finish"));
        Assert.True(edited.GetProperty("duplicatesOnly").GetBoolean());
        Assert.False(edited.GetProperty("hasNoLocation").GetBoolean());
        Assert.Equal(_box.Id, Assert.Single(edited.GetProperty("location").EnumerateArray()).GetProperty("id").GetGuid());
        var metadata = new CollectionMetadataService(_db, TimeProvider.System, new CardHistoryService(_db), new ImportCatalog());
        await metadata.UpdateAsync(_binder.Id, card.Id, Owner, new("ja", "LP", null, null, ["Trade"], "foil", UpdateLocation: true), default);
        var split = await ChoicesAsync("tr");
        Assert.Equal(["Trade"], Values(split, "tags"));
        Assert.Equal(["LP"], Values(split, "condition"));
        Assert.Equal(["en", "ja"], Values(split, "language"));
        Assert.False(split.GetProperty("duplicatesOnly").GetBoolean());
        AssertUniform(split);
        Assert.True(split.GetProperty("hasNoLocation").GetBoolean());
        var foil = await _db.CollectionCards.SingleAsync(c => c.Language == "ja");
        Assert.True(await _cards.RemoveCardFromCollectionAsync(_binder.Id, foil.Id, Owner, default));
        var remaining = await ChoicesAsync();
        Assert.Equal(["nonfoil"], Values(remaining, "finish"));
        Assert.Equal(["en"], Values(remaining, "language"));
        Assert.Empty(Values(remaining, "condition"));
        Assert.Empty(Values(remaining, "tags"));
        Assert.False(remaining.GetProperty("hasNoLocation").GetBoolean());
    }

    [Fact]
    public async Task Ten_and_a_thousand_rows_take_the_same_number_of_commands_cold_and_warm()
    {
        async Task<(int Cold, int Warm)> MeasureAsync(int size)
        {
            var collection = new Collection(Owner, "Scale");
            _db.Collections.Add(collection);
            _db.CollectionCards.AddRange(Enumerable.Range(1, size).Select(i =>
                new CollectionCard(collection.Id, i == size ? "pair" : $"row-{i}") { StorageLocationId = _box.Id, Language = i == size ? "ja" : "en" }));
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            _commands.Count = 0;
            var first = await _reads.FilterChoicesAsync(collection.Id, Owner, null, default);
            int cold = _commands.Count;
            _commands.Count = 0;
            var second = await _reads.FilterChoicesAsync(collection.Id, Owner, "absent", default);
            Assert.Equal(["en", "ja"], Values(JsonSerializer.SerializeToElement(first, JsonSerializerOptions.Web), "language"));
            Assert.Equal(["en", "ja"], Values(JsonSerializer.SerializeToElement(second, JsonSerializerOptions.Web), "language"));
            Assert.Equal(["Creature"], first!.Types);
            Assert.Same(first.Types, second!.Types);
            return (cold, _commands.Count);
        }

        var small = await MeasureAsync(10);
        Assert.Equal((3, 2), small);
        // A hundred times the rows. Kept at 1,000 so the mutation gate, which reruns this test, finishes.
        Assert.Equal(small, await MeasureAsync(1_000));
    }
}

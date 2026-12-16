using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>The collection page's location filter and group-by-location (#122).</summary>
public sealed class StorageLocationReadTests
{
    private static readonly Guid Box = Guid.NewGuid();
    private static readonly Guid Binder = Guid.NewGuid();
    private static readonly Dictionary<Guid, string> Names = new() { [Box] = "Box A", [Binder] = "binder" };

    private static CollectionCardDto Row(string name, Guid? location) => new()
    {
        Id = Guid.NewGuid(),
        OracleId = name,
        Quantity = 1,
        StorageLocationId = location,
        CardDetails = new CardDto { OracleId = name, Name = name },
    };

    private static readonly CollectionDetailDto Collection = new()
    {
        Cards = [Row("Zap", null), Row("Bolt", Box), Row("Arc", Binder), Row("Anvil", null), Row("Axe", Box)],
    };

    private static string[] Names_(CollectionDetailDto page) => [.. page.Cards.Select(c => c.CardDetails!.Name)];

    [Fact]
    public void TheLocationFilterKeepsOnlyRowsInThatLocation()
    {
        var page = CollectionReadService.Project(Collection, new() { Location = Box.ToString().ToUpperInvariant() });

        Assert.Equal(["Axe", "Bolt"], Names_(page));
        Assert.Equal(2, page.PageData!.Total);
    }

    [Fact]
    public void TheNoneFilterKeepsOnlyRowsWithNoLocation()
    {
        var page = CollectionReadService.Project(Collection, new() { Location = CollectionPageQuery.NoLocation });

        Assert.Equal(["Anvil", "Zap"], Names_(page));
    }

    [Fact]
    public void NoLocationFilterKeepsEveryRow()
    {
        Assert.Equal(5, CollectionReadService.Project(Collection, new()).PageData!.Total);
    }

    [Fact]
    public void RowsOfTheSameCardInOneLocationKeepTheirIdOrder()
    {
        var low = Row("Bolt", Box) with { Id = new Guid("00000000-0000-0000-0000-000000000001") };
        var high = Row("Bolt", Box) with { Id = new Guid("00000000-0000-0000-0000-000000000002") };
        var collection = new CollectionDetailDto { Cards = [high, low] };

        var page = CollectionReadService.Project(collection, new() { Group = "location" }, Names);

        Assert.Equal([low.Id, high.Id], page.Cards.Select(c => c.Id));
    }

    [Fact]
    public void LocationOrderFoldsBothAsciiEndpointsAndPutsPrefixesFirst()
    {
        var third = Guid.NewGuid();
        var names = new Dictionary<Guid, string> { [Box] = "ZA", [Binder] = "zaa", [third] = "z[" };
        var collection = new CollectionDetailDto { Cards = [Row("A", Box), Row("B", Binder), Row("C", third)] };

        var page = CollectionReadService.Project(collection, new() { Group = "location" }, names);

        Assert.Equal(["C", "A", "B"], Names_(page));
    }

    [Fact]
    public void NonAsciiLocationsStayInDistinctContiguousGroups()
    {
        var names = new Dictionary<Guid, string> { [Box] = "Ä", [Binder] = "ä" };
        var collection = new CollectionDetailDto { Cards = [Row("A", Box), Row("B", Binder), Row("C", Box)] };

        var page = CollectionReadService.Project(collection, new() { Group = "location" }, names);

        Assert.Equal(["A", "C", "B"], Names_(page));
    }

    [Fact]
    public void GroupByLocationOrdersLocationsByNameThenRowsWithNoLocationLast()
    {
        var page = CollectionReadService.Project(Collection, new() { Group = "location" }, Names);

        Assert.Equal(["Arc", "Axe", "Bolt", "Anvil", "Zap"], Names_(page));
    }
}

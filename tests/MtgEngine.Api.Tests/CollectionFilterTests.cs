using System.Text.Json;
using System.Text.Json.Serialization;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

public sealed class CollectionFilterTests
{
    // The keys distinguish printings even when names match.
    private sealed record Example(JsonElement Query, string[] Keep, string[] Hide, int Copies);
    private sealed record Binder(
        StorageLocationDto[] Locations,
        Dictionary<string, CollectionCardDto> Cards,
        Example[] Choices,
        Example[] Searches,
        Example[] Combinations);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly Binder _data = JsonSerializer.Deserialize<Binder>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "collection-filters.json")),
        _json)!;
    private static readonly CollectionDetailDto _binder = new() { Cards = [.. _data.Cards.Values] };
    private static readonly Dictionary<string, Example> _examples = _data.Choices.Concat(_data.Searches)
        .Concat(_data.Combinations).ToDictionary(example => example.Query.GetRawText());

    public static TheoryData<string> Filters => [.. _examples.Keys];

    [Theory]
    [MemberData(nameof(Filters))]
    public void Filter_keeps_and_hides_the_named_printings_and_counts_only_matching_copies(string request)
    {
        var example = _examples[request];
        var query = example.Query.Deserialize<CollectionPageQuery>(_json)!;
        var result = CollectionReadService.Project(_binder, query);
        var keys = _data.Cards.ToDictionary(pair => pair.Value.Id, pair => pair.Key);
        var shown = result.Cards.Select(row => keys[row.Id]).ToArray();

        Assert.NotEmpty(example.Hide);
        if (!_data.Combinations.Contains(example))
            Assert.NotEmpty(example.Keep);
        Assert.Equal(example.Keep, shown);
        Assert.Equal(example.Hide, _data.Cards.Keys.Except(shown));
        AssertCounts(result.PageData!, example.Keep.Length, example.Copies, 1);
    }

    private static void AssertCounts(CollectionPageData page, int rows, int copies, int factor)
    {
        Assert.Null(page.QueryError);
        Assert.Equal(rows * factor, page.Total);
        Assert.Equal(copies * factor, page.MatchingCopies);
        Assert.Equal(13 * factor, page.TotalRows);
        Assert.Equal(14 * factor, page.Valuation.Copies);
    }

    // Even a single hit must fill a page and spill onto the next. Give each printing a distinct
    // row id in fixture order to break name ties. Keep the same oracle id and finish quantities.
    private const int PageSize = 20;
    private const int Repeats = PageSize + 1;

    private static Dictionary<string, CollectionCardDto[]> Reprints()
    {
        int serial = 0;
        return _data.Cards.ToDictionary(
            pair => pair.Key,
            pair => Enumerable.Range(1, Repeats).Select(_ => pair.Value with
            {
                Id = new Guid(++serial, 0, 0, new byte[8]),
                ScryfallId = $"30000000-0000-0000-0000-{serial:D12}"
            }).ToArray());
    }

    private static readonly Dictionary<string, CollectionCardDto[]> _reprints = Reprints();
    private static readonly CollectionDetailDto _paged = new() { Cards = [.. _reprints.Values.SelectMany(rows => rows)] };

    [Theory]
    [MemberData(nameof(Filters))]
    public void Filtering_precedes_every_page_and_totals_cover_all_pages(string request)
    {
        var example = _examples[request];
        var query = example.Query.Deserialize<CollectionPageQuery>(_json)!;
        var expected = example.Keep.SelectMany(key => _reprints[key]).Select(row => row.Id).ToArray();
        var pages = Math.Max(1, (expected.Length + PageSize - 1) / PageSize);
        for (int number = 1; number <= pages + 1; number++)
        {
            var result = CollectionReadService.Project(_paged, query with { Page = number, PageSize = PageSize });
            int actualPage = Math.Min(number, pages);
            Assert.Equal(actualPage, result.PageData!.Page);
            Assert.Equal(PageSize, result.PageData.PageSize);
            AssertCounts(result.PageData, example.Keep.Length, example.Copies, Repeats);
            Assert.Equal(expected.Skip((actualPage - 1) * PageSize).Take(PageSize), result.Cards.Select(row => row.Id));
        }
    }

    [Fact]
    public void Every_offered_value_has_exactly_one_single_filter_example()
    {
        var locations = _data.Locations.ToDictionary(location => location.Id, location => location.Name);
        var choices = CollectionFilterIndex.For(_binder, null, default).Match(null, locations);
        Assert.Empty(choices.Uniform);
        var expected = _data.Choices.Select(example => example.Query.Deserialize<CollectionPageQuery>(_json)!);
        static string Key(CollectionPageQuery query) => JsonSerializer.Serialize(query, _json);
        Assert.Equal(expected.Select(Key).Order(), Offered(choices).Select(Key).Order());
    }

    private static IEnumerable<CollectionPageQuery> Offered(CollectionFilterChoices choices)
    {
        foreach (var color in choices.Colors)
            yield return new() { Colors = [color], ColorMode = "includes" };
        foreach (var type in choices.Types)
            yield return new() { Types = [type] };
        foreach (var rarity in choices.Rarities)
            yield return new() { Rarities = [rarity] };
        foreach (var cmc in choices.Cmc)
            yield return new() { Cmc = cmc };
        foreach (var finish in choices.Finish)
            yield return new() { Finish = finish };
        foreach (var condition in choices.Condition)
            yield return new() { Condition = condition };
        foreach (var language in choices.Language)
            yield return new() { Language = language };
        foreach (var tag in choices.Tags)
            yield return new() { Tag = tag };
        foreach (var set in choices.Set)
            yield return new() { Set = set.Code };
        foreach (var location in choices.Location)
            yield return new() { Location = location.Id.ToString() };
        if (choices.HasNoLocation)
            yield return new() { Location = "none" };
        if (choices.DuplicatesOnly)
            yield return new() { DuplicatesOnly = true };
    }

    private static Guid[] Rows(JsonElement request, string? without = null)
    {
        var kept = request.EnumerateObject().Where(property => property.Name != without)
            .ToDictionary(property => property.Name, property => property.Value);
        var query = JsonSerializer.SerializeToElement(kept).Deserialize<CollectionPageQuery>(_json)!;
        return [.. CollectionReadService.Project(_binder, query).Cards.Select(row => row.Id)];
    }

    // An empty value cannot stand in for an example: taking the field out must change the rows.
    [Fact]
    public void Every_query_filter_has_a_selective_example_outside_the_combinations()
    {
        string[] presentation = ["Page", "PageSize", "Sort", "SortDir", "Group", "GroupSameCard"];
        var fields = typeof(CollectionPageQuery).GetProperties()
            .Where(property => !presentation.Contains(property.Name))
            .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name));
        var covered = _data.Choices.Concat(_data.Searches)
            .SelectMany(example => example.Query.EnumerateObject()
                .Select(property => property.Name)
                .Where(name => !Rows(example.Query, without: name).SequenceEqual(Rows(example.Query))));
        Assert.Equal(fields.Order(), covered.Distinct().Order());
    }
}

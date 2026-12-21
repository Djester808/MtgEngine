using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>An empty prefix requests the first tag choices when Filters opens.</summary>
public sealed record CollectionFilterRequest
{
    [StringLength(64)] public string? TagPrefix { get; init; }
}

public sealed record CollectionFilterChoices(string[] Types, string[] Tags);

/// <summary>Body of <c>POST api/collections/{id}/query</c>. Every field is bounded so one request
/// cannot buy unbounded work: the allow-lists are the values <c>CollectionReadService.Order</c> and
/// <c>CollectionReadOrdering.Group</c> handle, which are also exactly what the client offers.</summary>
public sealed record CollectionPageQuery
{
    public const int MaxFacetEntries = 20;
    public const int MaxFacetEntryLength = 32;

    [Range(1, int.MaxValue)] public int Page { get; init; } = 1;
    [Range(20, 200)] public int PageSize { get; init; } = 100;
    [StringLength(200)] public string? Query { get; init; }
    public bool MatchCase { get; init; }
    public bool MatchWord { get; init; }
    public bool Regex { get; init; }
    [StringLength(8)] public string? Finish { get; init; }
    [StringLength(8)] public string? Condition { get; init; }
    [StringLength(32)] public string? Language { get; init; }
    [StringLength(64)] public string? Tag { get; init; }
    public bool DuplicatesOnly { get; init; }
    [StringLength(32)] public string? Set { get; init; }
    /// <summary>Rows filed in one storage location (its id), or <see cref="NoLocation"/> for rows with none (#122).</summary>
    [StringLength(36), RegularExpression("^(none|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$")]
    public string? Location { get; init; }
    public const string NoLocation = "none";
    [AllowedValues(null, "includes", "only", "exactly")] public string? ColorMode { get; init; }
    [MaxLength(MaxFacetEntries), EachStringLength(MaxFacetEntryLength, MinimumLength = 1)] public string[] Colors { get; init; } = [];
    [MaxLength(MaxFacetEntries), EachStringLength(MaxFacetEntryLength, MinimumLength = 1)] public string[] Types { get; init; } = [];
    [MaxLength(MaxFacetEntries), EachStringLength(MaxFacetEntryLength, MinimumLength = 1)] public string[] Rarities { get; init; } = [];
    [StringLength(4)] public string? Cmc { get; init; }
    [AllowedValues("name", "cmc", "quantity", "set", "rarity", "price", "added")]
    public string Sort { get; init; } = "name";
    [AllowedValues("asc", "desc")] public string SortDir { get; init; } = "asc";
    [AllowedValues("none", "name", "cmc", "type", "creature-split", "color", "color-identity", "rarity", "artist", "set", "subtype", "month", "price", "location")]
    public string Group { get; init; } = "none";
    public bool GroupSameCard { get; init; }
}
public sealed record CollectionPageData(int Page, int PageSize, int Total, int TotalRows,
    CollectionValuation Valuation, CollectionInsightDto[] Insights, CollectionSetOption[] SetOptions,
    string? QueryError);
public sealed record CollectionValuation(decimal Value, int Priced, int Copies);
/// <summary>The whole-collection half of <see cref="CollectionPageData"/>: what a card change
/// returns so the client updates the header, value line, Insights and set filter in place (#115).</summary>
public sealed record CollectionSummaryDto(int TotalRows, CollectionValuation Valuation,
    CollectionInsightDto[] Insights, CollectionSetOption[] SetOptions);
/// <summary>A card change on a collection page: the rows as they now stand, the rows that left,
/// and the new whole-collection summary (#115). Summary is null when the id named a deck.</summary>
public sealed record CollectionCardsChangedDto(CollectionCardDto[] Rows, Guid[] RemovedIds, CollectionSummaryDto? Summary);
/// <summary>An added or edited row, plus the new whole-collection summary (#115). It keeps every
/// <see cref="CollectionCardDto"/> field, so a client that reads the row alone is unaffected.</summary>
public sealed record CollectionCardChangedDto : CollectionCardDto
{
    public CollectionCardChangedDto(CollectionCardDto card, CollectionSummaryDto? summary) : base(card) => Summary = summary;
    public CollectionSummaryDto? Summary { get; init; }
}
public sealed record CollectionSetOption(string Value, string Label);
public sealed record CollectionInsightPoint(string Label, decimal Value);
public sealed record CollectionInsightDto(string Title, bool Money, CollectionInsightPoint[] Points, decimal Max);

/// <summary>
/// What a collection was worth on one day (UTC date), for the owner's value chart (#118).
/// Owner-only: money is never public, and <c>PublicDtoPrivacyTests</c> keeps this type off
/// every anonymous response.
/// </summary>
public sealed record CollectionValuePointDto(DateTime Date, decimal ValueUsd, int PricedCopies);

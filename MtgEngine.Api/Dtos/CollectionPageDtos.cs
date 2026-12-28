using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace MtgEngine.Api.Dtos;

/// <summary>An empty prefix requests the first tag choices when Filters opens.</summary>
public sealed record CollectionFilterRequest
{
    [StringLength(64)] public string? TagPrefix { get; init; }
}

/// <summary>Whole-binder choices. Send a set's code, a location's id or "none" when HasNoLocation
/// is true. Send one of the suggested Tags as the page query's Tag.</summary>
public sealed record CollectionFilterChoices(string[] Types, string[] Tags, string[] Colors, string[] Cmc,
    string[] Rarities, string[] Finish, string[] Condition, string[] Language, CollectionSetChoice[] Set,
    StorageLocationDto[] Location, bool HasNoLocation, bool DuplicatesOnly)
{
    /// <summary>Response field names whose sole offered value is known for every owned copy.
    /// Selecting it preserves all matching rows and copies. A prefix cannot make a second tag
    /// disappear for this check. Empty for an empty binder.</summary>
    public string[] Uniform { get; init; } = [];
}

public sealed record CollectionSetChoice(string Code, string Name);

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
    string? QueryError)
{
    /// <summary>Copies the filters match, beside the row total in <see cref="Total"/>: only copies of
    /// a finish that passes the finish, condition and tag filters together (#753).</summary>
    public int MatchingCopies { get; init; }
}
public sealed record CollectionValuation(decimal Value, int Priced, int Copies);
/// <summary>The whole-collection half of <see cref="CollectionPageData"/>: what a card change
/// returns so the client updates the header, value line, Insights and set filter in place (#115).</summary>
public sealed record CollectionSummaryDto(int TotalRows, CollectionValuation Valuation,
    CollectionInsightDto[] Insights, CollectionSetOption[] SetOptions);
/// <summary>A card change on a collection page: the rows as they now stand, the rows that left,
/// and the new whole-collection summary (#115). Summary is null when the id named a deck.</summary>
public sealed record CollectionCardsChangedDto(CollectionCardDto[] Rows, Guid[] RemovedIds, CollectionSummaryDto? Summary);
/// <summary>An added row or an edit without removals, plus the new whole-collection summary (#115). It keeps every
/// <see cref="CollectionCardDto"/> field, so a client that reads the row alone is unaffected.</summary>
public sealed record CollectionCardChangedDto : CollectionCardDto
{
    public CollectionCardChangedDto(CollectionCardDto card, CollectionSummaryDto? summary) : base(card) => Summary = summary;
    public CollectionSummaryDto? Summary { get; init; }
}
/// <summary>The survivor of a collection edit that removed a row (#882). Omitting summary asks the page to reload.</summary>
public sealed record CollectionCardFoldedDto : CollectionCardDto
{
    public CollectionCardFoldedDto(CardUpdateDto edit) : base(edit) => RemovedIds = edit.RemovedIds;
    public Guid[] RemovedIds { get; }
}
public sealed record CollectionSetOption(string Value, string Label);
/// <summary>One mark of a chart. The card fields are set only on Most valuable and Movers points
/// (#753): the ids and art of the card's printing worth the most, and the copies the amount covers.</summary>
public sealed record CollectionInsightPoint(string Label, decimal Value)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OracleId { get; init; }
    /// <summary>Null when the rows worth the most do not name a printing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ScryfallId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ArtUri { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Copies { get; init; }
}
/// <summary>One chart in dollars (#753): the same labels as the section's counts, but with its own
/// order, cut and tail. <see cref="Priced"/> and <see cref="Unpriced"/> count each copy once.</summary>
public sealed record CollectionValueSeries(CollectionInsightPoint[] Points,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TailLabels, int Priced, int Unpriced);
/// <summary>One Insights section. Owner-only: it carries what the cards are worth. The optional
/// fields (#753) are left out of the JSON where a section has none; titles, order and
/// <see cref="Points"/> serve older clients and saved offline copies.</summary>
public sealed record CollectionInsightDto(string Title, bool Money, CollectionInsightPoint[] Points, decimal Max)
{
    /// <summary>When set, the last point is a tail that sums this many labels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? TailLabels { get; init; }
    /// <summary>Mana curve: the land copies counted at mana value 0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Lands { get; init; }
    /// <summary>Color identity: always W, U, B, R, G, Colorless and Multicolor, in that order.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CollectionInsightPoint[]? Buckets { get; init; }
    /// <summary>Mana curve, Types, Rarity, Sets, Finish and Color identity (by bucket) in dollars.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CollectionValueSeries? ValueSeries { get; init; }
    /// <summary>Movers: the largest gains, best first.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CollectionInsightPoint[]? Gains { get; init; }
    /// <summary>Movers: the largest losses, worst first, as negative amounts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CollectionInsightPoint[]? Losses { get; init; }
}

/// <summary>
/// What a collection was worth on one day (UTC date), for the owner's value chart (#118).
/// Owner-only: money is never public, and <c>PublicDtoPrivacyTests</c> keeps this type off
/// every anonymous response.
/// </summary>
public sealed record CollectionValuePointDto(DateTime Date, decimal ValueUsd, int PricedCopies);

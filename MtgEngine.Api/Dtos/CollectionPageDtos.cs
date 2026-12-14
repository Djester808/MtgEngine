using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>Body of <c>POST api/collections/{id}/query</c>. Every field is bounded so one request
/// cannot buy unbounded work: the allow-lists are the values <c>CollectionReadService.Order</c> and
/// <c>CollectionReadOrdering.Group</c> handle, which are also exactly what the client offers.</summary>
public sealed record CollectionPageQuery : IValidatableObject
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
    [MaxLength(MaxFacetEntries)] public string[] Colors { get; init; } = [];
    [MaxLength(MaxFacetEntries)] public string[] Types { get; init; } = [];
    [MaxLength(MaxFacetEntries)] public string[] Rarities { get; init; } = [];
    [StringLength(4)] public string? Cmc { get; init; }
    [AllowedValues("name", "cmc", "quantity", "set", "rarity", "price", "added")]
    public string Sort { get; init; } = "name";
    [AllowedValues("asc", "desc")] public string SortDir { get; init; } = "asc";
    [AllowedValues("none", "name", "cmc", "type", "creature-split", "color", "color-identity", "rarity", "artist", "set", "subtype", "month", "price")]
    public string Group { get; init; } = "none";
    public bool GroupSameCard { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var (name, entries) in new[] { (nameof(Colors), Colors), (nameof(Types), Types), (nameof(Rarities), Rarities) })
        {
            if (entries?.Any(e => string.IsNullOrEmpty(e) || e.Length > MaxFacetEntryLength) is true)
                yield return new ValidationResult($"Each {name.ToLowerInvariant()} entry must be 1 to {MaxFacetEntryLength} characters.", [name]);
        }
    }
}
public sealed record CollectionPageData(int Page, int PageSize, int Total, int TotalRows,
    CollectionValuation Valuation, CollectionInsightDto[] Insights, CollectionSetOption[] SetOptions,
    string? QueryError);
public sealed record CollectionValuation(decimal Value, int Priced, int Copies);
public sealed record CollectionSetOption(string Value, string Label);
public sealed record CollectionInsightPoint(string Label, decimal Value);
public sealed record CollectionInsightDto(string Title, bool Money, CollectionInsightPoint[] Points, decimal Max);

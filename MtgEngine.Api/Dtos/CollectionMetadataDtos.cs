using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace MtgEngine.Api.Dtos;

public sealed record CollectionMetadataRequest(
    [Required, StringLength(CardRowLimits.Language, MinimumLength = 2)] string Language,
    [StringLength(8)] string? Condition,
    [Range(typeof(decimal), "0", "21474836.47")] decimal? PurchasePrice,
    [StringLength(3, MinimumLength = 3)] string? Currency,
    // Each nonempty JSON tag needs at least four bytes including its separator. Bound the
    // array to the default 2 MiB body budget. The service enforces 20 or the stored subset.
    [Required, MaxLength(2 * 1024 * 1024 / 4), EachStringLength(64)] string[] Tags,
    [StringLength(8)] string? Finish = null,
    // A location applies to the destination row across finishes. Omit both fields to keep it.
    Guid? StorageLocationId = null,
    bool UpdateLocation = false);
/// <summary>One language a card can be in: its Scryfall code and the name to show.</summary>
public sealed record CardLanguageDto(string Code, string Name);
public sealed record CollectionBulkRequest(
    [Required, MinLength(1), MaxLength(500)] Guid[] CardIds,
    [Required, RegularExpression("^(tag|untag|condition|location|remove)$")] string Action,
    [StringLength(64)] string? Tag = null,
    [StringLength(8)] string? Condition = null,
    // For "location": one of the caller's storage locations, or null to clear it (#122).
    Guid? LocationId = null,
    // For remove, one displayed row per id in CardIds order.
    [MaxLength(500)] SeenCollectionCard[]? Seen = null,
    // For remove, take only this finish's copies from each row; null takes the whole rows (#1077).
    [StringLength(8, ErrorMessage = "Choose nonfoil, foil or etched.")] string? Finish = null);
public sealed record CollectionBulkResponse(Guid UndoToken, DateTime ExpiresAt, int Affected)
{
    /// <summary>The copies a remove of one finish took (#1077); omitted otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CopiesRemoved { get; init; }

    /// <summary>The rows such a remove emptied; it travels to the reply inside <see cref="Changes"/>.</summary>
    [JsonIgnore]
    public Guid[] EmptiedIds { get; init; } = [];

    /// <summary>The edited rows as they now stand, the removed row ids and the collection's new
    /// totals, so the page updates without refetching (#115).</summary>
    public CollectionCardsChangedDto? Changes { get; init; }
}

public sealed record CollectionFinishSummary(string? Condition, string[] Tags, DateTime? AddedAt, decimal? PriceAtAdd);

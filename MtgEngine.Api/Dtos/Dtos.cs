using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using MtgEngine.Domain.Models;
using CardPrices = MtgEngine.Domain.ValueObjects.CardPrices;

namespace MtgEngine.Api.Dtos;

// ---- Enums ------------------------------------------------

public enum ManaColorDto { C, W, U, B, R, G }
// Keep in sync with Domain.Enums.CardType — a missing member here silently strips the
// type from the DTO (Battles used to reach the client, and the AI judge, typeless).
public enum CardTypeDto { Creature, Instant, Sorcery, Enchantment, Artifact, Land, Planeswalker, Battle, Tribal, Token, Other }
// ---- Card --------------------------------------------------

public sealed record CardDto
{
    /// <summary>Scryfall's layout, for the deck export (#262). Internal, so no response carries it.</summary>
    internal string? Layout { get; init; }
    public string CardId { get; init; } = string.Empty;
    public string OracleId { get; init; } = string.Empty;
    /// <summary>The displayed printing's public id. CardId and OracleId identify the card across printings.</summary>
    public string? ScryfallId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string ManaCost { get; init; } = string.Empty;
    public int ManaValue { get; init; }
    public CardTypeDto[] CardTypes { get; init; } = [];
    public string[] Subtypes { get; init; } = [];
    public string[] Supertypes { get; init; } = [];
    public string OracleText { get; init; } = string.Empty;
    public int? Power { get; init; }
    public int? Toughness { get; init; }
    public int? StartingLoyalty { get; init; }
    public string[] Keywords { get; init; } = [];
    public string? ImageUriNormal { get; init; }
    public string? ImageUriLarge { get; init; }
    public string? ImageUriNormalBack { get; init; }
    public string? ImageUriSmall { get; init; }
    public string? ImageUriArtCrop { get; init; }
    public ManaColorDto[] ColorIdentity { get; init; } = [];
    public string? FlavorText { get; init; }
    public string? Artist { get; init; }
    public int? EdhrecRank { get; init; }
    public string? CollectorNumber { get; init; }
    public string[]? ProducedMana { get; init; }
    public ManaColorDto[]? Colors { get; init; }
    public string? SetCode { get; init; }
    public string? Rarity { get; init; }
    public Dictionary<string, string> Legalities { get; init; } = [];
    /// <summary>Solo designation in card search and the owner's deck rows. Pool violations in Brawl are separate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? CommanderFormats { get; init; }
    public bool GameChanger { get; init; }
    // Null when Scryfall has no price data for this printing, so the client can
    // distinguish "unknown" from "listed at zero".
    public CardPricesDto? Prices { get; init; }
    /// <summary>
    /// The finishes the printing this card describes comes in: "nonfoil", "foil", "etched", in
    /// that order. Never empty: <see cref="Mapping.DomainMapper"/> says nonfoil for a printing without data.
    /// </summary>
    public string[] Finishes { get; init; } = [];
}

/// <summary>
/// Scryfall's daily market prices for one printing (TCGplayer USD, Cardmarket EUR,
/// Cardhoarder tix). Null fields mean no listing for that finish. The marketplace
/// ids let the client link straight to the listing (tcgplayer.com/product/{id},
/// cardhoarder.com/cards/{mtgoId}).
/// </summary>
public sealed record CardPricesDto
{
    public decimal? Usd { get; init; }
    public decimal? UsdFoil { get; init; }
    public decimal? UsdEtched { get; init; }
    public decimal? Eur { get; init; }
    public decimal? EurFoil { get; init; }
    public decimal? Tix { get; init; }
    public int? TcgplayerId { get; init; }
    public int? CardmarketId { get; init; }
    public int? MtgoId { get; init; }
}

// ---- Collection Management --------------------------------

/// <remarks>Unsealed for <see cref="CollectionCardChangedDto"/> (#115) and <see cref="CardUpdateDto"/> (#849).</remarks>
public record CollectionCardDto
{
    public Guid[] CategoryIds { get; init; } = [];
    public string? SuggestedCategory { get; init; }
    public string Language { get; init; } = "en";
    public string? Condition { get; init; }
    public string[] Tags { get; init; } = [];
    public Guid Id { get; init; }
    public string OracleId { get; init; } = string.Empty;
    public string? ScryfallId { get; init; }
    public int Quantity { get; init; }
    public int QuantityFoil { get; init; }
    public int QuantityEtched { get; init; }
    public Dictionary<string, CollectionFinishSummary> FinishData { get; init; } = [];
    public string? Notes { get; init; }
    public string Board { get; init; } = "main";
    /// <summary>The owner's storage location for this row (#122); names come from GET /api/storage-locations.</summary>
    public Guid? StorageLocationId { get; init; }
    public DateTime AddedAt { get; init; }
    // Market price when the row was created; null for rows predating price tracking.
    public decimal? PriceUsdAtAdd { get; init; }
    public decimal? PriceUsdFoilAtAdd { get; init; }
    public decimal? PriceUsdEtchedAtAdd { get; init; }
    public CardDto? CardDetails { get; init; }
}

/// <summary>
/// One day's prices for one printing, for the price-history chart. Every finish and currency
/// the snapshot holds is here: etched (<c>usd_etched</c>) and Cardmarket foil (<c>eur_foil</c>)
/// copies have their own prices and would otherwise chart nothing (#118).
/// </summary>
public sealed record PricePointDto(
    DateTime Date,
    decimal? Usd,
    decimal? UsdFoil,
    decimal? UsdEtched,
    decimal? Eur,
    decimal? EurFoil,
    decimal? Tix);

/// <summary>
/// One thing that happened to one card, for the card modal's History tab. Every name here
/// is the value recorded at the time, not resolved now — see <see cref="CollectionCardEvent"/>.
/// <c>EventType</c> serializes as its name ("Added", "MovedIn") via the global
/// <c>JsonStringEnumConverter</c>, so the client never binds to an ordinal.
/// </summary>
public sealed record CardHistoryEntryDto(
    Guid Id,
    CollectionCardEventType EventType,
    Guid CollectionId,
    string CollectionName,
    bool IsDeck,
    string Board,
    string? ScryfallId,
    string? SetCode,
    int QuantityDelta,
    int QuantityFoilDelta,
    int QuantityAfter,
    int QuantityFoilAfter,
    Guid? CounterpartCollectionId,
    string? CounterpartCollectionName,
    decimal? PriceUsd,
    DateTime CreatedAt,
    int QuantityEtchedDelta = 0,
    int QuantityEtchedAfter = 0);

public sealed record CollectionDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? CoverUri { get; init; }
    public int CardCount { get; init; }
    public string Kind { get; init; } = CollectionKinds.Collection;
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

public sealed record CollectionDetailDto
{
    public CollectionPageData? PageData { get; init; }
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? CoverUri { get; init; }
    public string Kind { get; init; } = CollectionKinds.Collection;
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public CollectionCardDto[] Cards { get; init; } = [];
}

// Length caps live on the request DTOs: SQLite ignores the EF model's HasMaxLength, but
// MVC validates these annotations before the service runs — a 400 ProblemDetails, not an
// unbounded blob written to disk.
public sealed record CreateCollectionRequest(
    [Required, StringLength(200, MinimumLength = 1)] string Name,
    [StringLength(4000)] string? Description = null,
    [StringLength(16), RegularExpression(CollectionKinds.Pattern)] string? Kind = null,
    [StringLength(2048), HttpUrl] string? CoverUri = null);
public sealed record UpdateCollectionRequest(
    [Required, StringLength(200, MinimumLength = 1)] string Name,
    [StringLength(4000)] string? Description = null,
    [StringLength(2048), HttpUrl(ShapeOnly = true)] string? CoverUri = null);

/// <summary>Caps shared by the card-row requests (#67).</summary>
public static class CardRowLimits
{
    /// <summary>Maximum length of a card note on add, update and import.</summary>
    public const int Notes = 4000;

    /// <summary>A row's language as sent on add and metadata edit: the longest alias the language
    /// table accepts (<c>portuguese (brazil)</c>, <c>traditional chinese</c>), so every alias reaches
    /// <c>NormalizeLanguage</c> instead of failing model validation.</summary>
    public const int Language = 19;

    internal static IEnumerable<ValidationResult> AtLeastOneCopy(int quantity, int foil, int? etched)
    {
        if (quantity + foil + (etched ?? 0) < 1)
            yield return new ValidationResult("Total quantity must be at least 1.", [nameof(AddCardToCollectionRequest.Quantity)]);
    }
}

// Validation attributes on positional records must target the constructor
// parameter (no `property:` prefix) — MVC throws at bind time otherwise.
public sealed record AddCardToCollectionRequest(
    [CardId] string OracleId,
    [CardId] string? ScryfallId = null,
    // Same bound as UpdateCollectionCardRequest — a card must be addable at any quantity
    // it can later be updated to (collections legitimately hold thousands of a common).
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int Quantity = 1,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int QuantityFoil = 0,
    [StringLength(CardRowLimits.Notes)] string? Notes = null,
    // The boards the client offers; anything else used to be filed under main without a word.
    [AllowedValues("main", "side", "maybe")] string Board = "main",
    [Required, StringLength(CardRowLimits.Language, MinimumLength = 2)] string Language = "en",
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int? QuantityEtched = null,
    // One of the caller's storage locations (#122): the row is filed there, also when the copies
    // fold into an existing row (a scanner session filing every scan into one box). Null keeps the row's.
    Guid? StorageLocationId = null
) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        CardRowLimits.AtLeastOneCopy(Quantity, QuantityFoil, QuantityEtched);
}

/// <summary>The board and finish counts shown before editing, moving or removing the row.
/// BindRequired keeps a missing DELETE query count distinct from an explicit zero.
/// The counts have no 9,999 cap: a row can hold more after a second add or a move (#997).</summary>
public sealed record SeenCollectionCard(
    [Required, AllowedValues("main", "side", "maybe")] string Board,
    [BindRequired, System.ComponentModel.DataAnnotations.Range(0, int.MaxValue)] int Quantity,
    [BindRequired, System.ComponentModel.DataAnnotations.Range(0, int.MaxValue)] int QuantityFoil,
    [BindRequired, System.ComponentModel.DataAnnotations.Range(0, int.MaxValue)] int QuantityEtched
);

/// <summary>Only bind a snapshot when the DELETE query includes fields under seen.</summary>
public sealed record RemoveCardQuery(SeenCollectionCard? Seen);

public sealed record UpdateCollectionCardRequest(
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int Quantity,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int QuantityFoil,
    [CardId] string? ScryfallId = null,
    [StringLength(CardRowLimits.Notes)] string? Notes = null,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int? QuantityEtched = null,
    bool UpdateNotes = false,
    // A storage location sets it; null with UpdateLocation=true clears it; otherwise it is kept (#122).
    Guid? StorageLocationId = null,
    bool UpdateLocation = false,
    // Changing boards moves the specified copies. Otherwise the counts replace the row's counts.
    [AllowedValues(null, "main", "side", "maybe")] string? Board = null,
    // Required with Board so a stale move cannot become a count replacement.
    SeenCollectionCard? Seen = null
) : IValidatableObject
{
    // Only the service knows whether an omitted QuantityEtched keeps the stored count (edit)
    // or moves zero (board change). Counting it as zero here refused notes on etched-only rows (#234).
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext) =>
        QuantityEtched is null ? [] : CardRowLimits.AtLeastOneCopy(Quantity, QuantityFoil, QuantityEtched);
}

/// <summary>
/// Moves copies of one card row to another collection. Null quantities move the whole
/// row; the caps match <see cref="UpdateCollectionCardRequest"/> so anything holdable is
/// movable.
/// </summary>
public sealed record MoveCardRequest(
    [Required] Guid TargetCollectionId,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int? Quantity = null,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int? QuantityFoil = null,
    [System.ComponentModel.DataAnnotations.Range(0, 9999)] int? QuantityEtched = null,
    SeenCollectionCard? Seen = null,
    // Bound only to be refused: the quantities choose which finishes move (#1235).
    [StringLength(8, ErrorMessage = "Choose nonfoil, foil or etched.")] string? Finish = null
);

/// <summary>Result of a move: the row as it now stands in each collection.</summary>
public sealed record MoveCardResultDto
{
    /// <summary>The destination row after folding in the moved copies.</summary>
    public CollectionCardDto Target { get; init; } = null!;
    /// <summary>What is left in the source, or null when the row moved whole and was removed.</summary>
    public CollectionCardDto? SourceRemainder { get; init; }
    /// <summary>The source collection's new totals (#115); null when the source is a deck.</summary>
    public CollectionSummaryDto? Summary { get; init; }
}

/// <summary>Moves several whole card rows to another collection in one request.</summary>
public sealed record MoveCardsRequest(
    [Required] Guid TargetCollectionId,
    [Required][MaxLength(500)] Guid[] CardIds,
    // One displayed row per id in CardIds order.
    [MaxLength(500)] SeenCollectionCard[]? Seen = null,
    // Bound only to be refused: rows move whole (#1077).
    [StringLength(8, ErrorMessage = "Choose nonfoil, foil or etched.")] string? Finish = null
);

public sealed record MoveCardsResultDto
{
    public int CardsMoved { get; init; }
    public int CardsFolded { get; init; }
    public int CopiesTransferred { get; init; }
    /// <summary>Ids of the source rows that no longer exist, so the client can drop them.</summary>
    public Guid[] RemovedCardIds { get; init; } = [];
    /// <summary>The source collection's new totals (#115); null when the source is a deck.</summary>
    public CollectionSummaryDto? Summary { get; init; }
}

/// <summary>Folds every card of one collection into another.</summary>
public sealed record MergeCollectionsRequest(
    [Required] Guid SourceCollectionId,
    /// <summary>Delete the emptied source collection afterwards. Off by default — merging is destructive enough.</summary>
    bool DeleteSource = false,
    // Bound only to be refused: rows move whole (#1077).
    [StringLength(8, ErrorMessage = "Choose nonfoil, foil or etched.")] string? Finish = null
);

public sealed record MergeCollectionsResultDto
{
    /// <summary>Rows that had no counterpart and moved across whole.</summary>
    public int CardsMoved { get; init; }
    /// <summary>Rows that matched an existing printing and had their quantities added to it.</summary>
    public int CardsFolded { get; init; }
    /// <summary>Total copies (normal + foil) transferred.</summary>
    public int CopiesTransferred { get; init; }
    public bool SourceDeleted { get; init; }
    public CollectionDetailDto Target { get; init; } = null!;
}

// ---- Deck Management (reuses CollectionCardDto for cards) --

/// <summary>The row holding the edited copies, plus any remainder and removals (#849).</summary>
public sealed record CardUpdateDto : CollectionCardDto
{
    public CardUpdateDto(CollectionCardDto card) : base(card) { }
    public CollectionCardDto? Remainder { get; init; }
    public Guid[] RemovedIds { get; init; } = [];
    public string[] ClearedCommanders { get; init; } = [];
}

public sealed record DeckBulkRequest(
    [Required, MinLength(1), MaxLength(500)] Guid[] CardIds,
    [Required, AllowedValues("move", "remove")] string Action,
    [AllowedValues(null, "main", "side", "maybe")] string? Board = null,
    // For remove, one displayed row per id in CardIds order.
    [MaxLength(500)] SeenCollectionCard[]? Seen = null,
    // Bound only to be refused: deck rows move and go whole (#1077).
    [StringLength(8, ErrorMessage = "Choose nonfoil, foil or etched.")] string? Finish = null);

public sealed record DeckBulkResultDto(CollectionCardDto[] Rows, Guid[] RemovedIds, string[] ClearedCommanders);

public sealed record DeckCategoryDto(Guid Id, string Name);

public sealed record DeckCategoryRequest(
    [Required(ErrorMessage = "Enter a category name of 1 to 40 characters.")]
    [StringLength(DeckCategory.NameLimit, MinimumLength = 1, ErrorMessage = "Enter a category name of 1 to 40 characters.")] string Name)
{
    public string Name { get; init; } = Name?.Trim() ?? "";
}

public sealed record CategoryOrderRequest(
    [Required(ErrorMessage = "Send the category ids.")]
    [MaxLength(DeckCategory.MaxPerDeck, ErrorMessage = "Send at most 40 category ids.")] Guid[] CategoryIds);

public sealed record CardCategoriesRequest(
    [Required(ErrorMessage = "Choose 1 to 500 cards.")]
    [MinLength(1, ErrorMessage = "Choose 1 to 500 cards.")]
    [MaxLength(500, ErrorMessage = "Choose 1 to 500 cards.")] Guid[] CardIds,
    [Required(ErrorMessage = "Send the category ids.")]
    [MaxLength(DeckCategory.MaxPerCard, ErrorMessage = "Send at most 10 category ids.")] Guid[] CategoryIds,
    [Required(ErrorMessage = "Choose set, add or remove.")]
    [AllowedValues("set", "add", "remove", ErrorMessage = "Choose set, add or remove.")] string Action = "set");

public sealed record DeckFolderDto(Guid Id, string Name);
public sealed record DuplicateDeckDto(Guid Id, string Name, Guid? FolderId);

public sealed record DeckFolderRequest(
    [Required(ErrorMessage = "Enter a folder name of 1 to 60 characters.")]
    [StringLength(DeckFolder.NameLimit, MinimumLength = 1, ErrorMessage = "Enter a folder name of 1 to 60 characters.")] string Name)
{
    public string Name { get; init; } = Name?.Trim() ?? "";
}

public sealed record FolderOrderRequest(
    [Required(ErrorMessage = "Send the folder ids.")]
    [MaxLength(DeckFolder.MaxPerUser, ErrorMessage = "Send at most 100 folder ids.")] Guid[] FolderIds);

public sealed record DeckOrderRequest(
    [Required(ErrorMessage = "Send the deck ids.")]
    [MaxLength(10_000, ErrorMessage = "Send at most 10000 deck ids.")] Guid[] DeckIds,
    [Required(ErrorMessage = "Send the previous deck order.")]
    [MaxLength(10_000, ErrorMessage = "Send at most 10000 deck ids.")] Guid[] Seen,
    Guid? FolderId = null);

public sealed record DeckDto
{
    public Guid? FolderId { get; init; }
    public string? CommanderName { get; init; }
    public string? SecondaryCommanderName { get; init; }
    /// <summary>Subtotal of priced main-board copies, null when none are priced.</summary>
    public decimal? PriceUsd { get; init; }
    public int UnpricedCount { get; init; }
    /// <summary>Deck and card violations combined. Null when the format has no verdict.</summary>
    public int? BrokenRuleCount { get; init; }
    /// <summary>True only for a complete verdict, even if it reports violations.</summary>
    public bool LegalityComplete { get; init; }
    /// <summary>Unread copies on the boards judged by the format. Zero when there is no verdict.</summary>
    public int UnreadCopies { get; init; }
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? CoverUri { get; init; }
    /// <summary>Display-only fallback when no cover was chosen. Never send this as CoverUri.</summary>
    public string? AutoCoverUri { get; init; }
    public string? Format { get; init; }
    public string? CommanderOracleId { get; init; }
    public string? SecondaryCommanderOracleId { get; init; }
    public int CardCount { get; init; }
    public int SideboardCount { get; init; }
    public int MaybeboardCount { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    /// <summary>The deck has a forum post; deleting it removes the post and its comments.</summary>
    public bool IsPublished { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

public sealed record DeckDetailDto
{
    public string[] SuggestedCategories { get; init; } = [];
    public DeckCategoryDto[] Categories { get; init; } = [];
    public Guid? FolderId { get; init; }
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? CoverUri { get; init; }
    public string? Format { get; init; }
    public string? CommanderOracleId { get; init; }
    public string? SecondaryCommanderOracleId { get; init; }
    public string[] Tags { get; init; } = [];
    public string? Notes { get; init; }
    public bool IsPublished { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public CollectionCardDto[] Cards { get; init; } = [];

    /// <summary>
    /// Advisory verdict for the deck's format, null when absent or unsupported.
    /// Oathbreaker checks only the card pool. See <see cref="DeckLegalityDto.Checked"/> for all rules applied.
    /// </summary>
    public DeckLegalityDto? Legality { get; init; }
}

public sealed record CreateDeckRequest(
    [Required, StringLength(Collection.DeckNameLimit, MinimumLength = 1)] string Name,
    [StringLength(2048), HttpUrl] string? CoverUri = null,
    [StringLength(40)] string? Format = null,
    [CardId] string? CommanderOracleId = null,
    [CardId] string? SecondaryCommanderOracleId = null,
    Guid? FolderId = null);
/// <summary>
/// Body of PUT /api/decks/{id}, applied as a merge patch: a property absent from the JSON
/// leaves the deck's value alone, a property present as null clears it. System.Text.Json
/// only runs a setter for a property that is in the body (explicit null included), so each
/// init accessor records presence in its <c>Has*</c> flag. The flags are never bound or
/// serialised.
/// </summary>
public sealed class UpdateDeckRequest
{
    public Guid? FolderId { get; init { field = value; HasFolderId = true; } }
    [JsonIgnore] public bool HasFolderId { get; private set; }

    [StringLength(Collection.DeckNameLimit, MinimumLength = 1)]
    public string? Name { get; init { field = value; HasName = true; } }

    [StringLength(2048), HttpUrl(ShapeOnly = true)]
    public string? CoverUri { get; init { field = value; HasCoverUri = true; } }

    [StringLength(40)]
    public string? Format { get; init { field = value; HasFormat = true; } }

    [CardId]
    public string? CommanderOracleId { get; init { field = value; HasCommanderOracleId = true; } }

    [CardId]
    public string? SecondaryCommanderOracleId { get; init { field = value; HasSecondaryCommanderOracleId = true; } }

    // Each entry is kept to its first 60 characters by the service; the client does not cap
    // the tag box, so this bound only stops a giant entry and never refuses a typed tag.
    [MaxLength(50), EachStringLength(200)]
    public IReadOnlyList<string>? Tags { get; init { field = value; HasTags = true; } }

    [StringLength(8000)]
    public string? Notes { get; init { field = value; HasNotes = true; } }

    [JsonIgnore] public bool HasName { get; private set; }
    [JsonIgnore] public bool HasCoverUri { get; private set; }
    [JsonIgnore] public bool HasFormat { get; private set; }
    [JsonIgnore] public bool HasCommanderOracleId { get; private set; }
    [JsonIgnore] public bool HasSecondaryCommanderOracleId { get; private set; }
    [JsonIgnore] public bool HasTags { get; private set; }
    [JsonIgnore] public bool HasNotes { get; private set; }
}

/// <param name="Text">
/// A pasted list: at most 400 card lines (blank lines are free) and 50,000 characters, which
/// holds a 400-line list with set codes and collector numbers on every line (#28).
/// </param>
public sealed record ImportDeckRequest(
    [StringLength(Collection.DeckNameLimit)] string? Name = null,
    [StringLength(50_000), MaxLines(400)] string? Text = null,
    [StringLength(2048)] string? Url = null,
    [StringLength(40)] string? Format = null
);

public sealed record ImportDeckResult(
    DeckDetailDto Deck,
    int CardsResolved,
    int CardsTotal,
    IReadOnlyList<string> UnresolvedCards,
    IReadOnlyList<DeckImportIssue> Issues
);

/// <summary>One warning or skipped card, with the 1-based source line and up to 200 characters as sent.</summary>
public sealed record DeckImportIssue(int Line, string Text, string Reason, string? Suggestion = null);

/// <summary>
/// A browsable candidate. Carries a printing id so the card can be added to a deck
/// without a second round trip per row.
/// </summary>
/// <param name="Score">
/// Synergy score, present only when the pool was ranked by it. Returned with the row so the
/// list renders the number it was sorted by, rather than fetching scores separately and
/// risking a different answer than the one that decided the order.
/// </param>
public sealed record CandidateCardDto(
    CardDto Card, string? ScryfallId, string? SetCode, string? SetName, int? Score = null);

/// <summary>Score several cards against one commander in a single call.</summary>
/// <param name="Focus">
/// Themes the player has asked to build around, e.g. "wolf". Scoring without them judges
/// against the commander's printed text alone, so a card satisfying a numeric requirement
/// can outrank the tribe the player actually asked for.
/// </param>
/// <param name="Mode">"ideal" (default) or "deck-aware". See doctrine §10.2.</param>
public sealed record SynergyBatchRequest(
    [CardId] string CommanderOracleId,
    [CardId, MaxLength(AiRequestLimits.BatchCards)] string[] CardOracleIds,
    [MaxLength(AiRequestLimits.Focus), EachStringLength(AiRequestLimits.Tag)] string[]? Focus = null,
    [RegularExpression("^(?i:ideal|deck-aware)$")] string? Mode = null);

/// <summary>A page of the browsable candidate pool, with the unpaged total.</summary>
public sealed record CandidatePoolDto(int Total, CandidateCardDto[] Cards);

/// <param name="ReleasedAt">Null for the handful of sets with no dated printing.</param>
public sealed record SetSummaryDto(string Code, string Name, int CardCount, DateOnly? ReleasedAt = null);

/// <summary>A recently released set, with enough detail to name it in the UI.</summary>
public sealed record RecentSetDto(string Code, string Name, DateOnly ReleasedAt, int LegalCardCount);

// ---- Auth -----------------------------------------------------

public sealed record RegisterRequest(
    [Required, StringLength(64, MinimumLength = 1)] string Username,
    [Required, EmailAddress, StringLength(254)] string Email,
    [Required, StringLength(128, MinimumLength = 8)] string Password, bool AcceptedTerms = false);
public sealed record LoginRequest([Required, StringLength(254)] string Username, [Required, StringLength(200)] string Password, bool RememberMe = true);
/// <param name="ExpectedAccountId">Optional account for this tab. MVC rejects malformed GUIDs before rotation.</param>
public sealed record RefreshSessionRequest(bool RememberMe = true, Guid? ExpectedAccountId = null);
public sealed record AuthTokenResponse(string Token, string Username);

public sealed record RulingDto(string Source, string PublishedAt, string Comment);

public sealed record PrintingDto
{
    // Catalogue metadata only. Bulk load settles the set date before publishing the index.
    internal CardPrices DomainPrices { get; init; } = CardPrices.None;
    internal DateOnly SetRelease { get; set; }
    internal bool Unplayable { get; init; }
    internal bool Promo { get; init; }
    internal bool SpecialFrame { get; init; }
    internal bool Reversible { get; init; }
    // This printing's rarity, so a card shown on it says so (#1173). Not on the picker's wire.
    internal string? Rarity { get; init; }
    // Candidate cards also need the crop. Keep it off the printing picker's wire format.
    internal string? ImageUriArtCrop { get; init; }
    public string ScryfallId { get; init; } = string.Empty;
    public string SetCode { get; init; } = string.Empty;
    public string SetName { get; init; } = string.Empty;
    public string? CollectorNumber { get; init; }
    public string? ImageUriSmall { get; init; }
    public string? ImageUriNormal { get; init; }
    public string? ImageUriLarge { get; init; }
    public string? ImageUriNormalBack { get; init; }
    // Per-printing text (can differ per set due to errata, new art, etc.)
    public string? OracleText { get; init; }
    public string? FlavorText { get; init; }
    public string? Artist { get; init; }
    public string? ManaCost { get; init; }
    // Per-printing prices; null when Scryfall lists none for this printing.
    public CardPricesDto? Prices { get; init; }
    /// <summary>
    /// The finishes this printing comes in, from Scryfall's <c>finishes</c>: "nonfoil", "foil",
    /// "etched", in that order. Never empty: <see cref="Services.PrintingFinishReader"/> says nonfoil
    /// for a printing without data.
    /// </summary>
    public string[] Finishes { get; init; } = [];
};

// ---- Deck suggestions ---------------------------------------

public sealed record DeckSuggestionsRequest
{
    [CardId] public string CommanderOracleId { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardName)] public string CommanderName { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardText)] public string CommanderText { get; init; } = string.Empty;

    [MaxLength(AiRequestLimits.DeckCardNames), EachStringLength(AiRequestLimits.CardName)]
    public string[] DeckCardNames { get; init; } = [];

    [MaxLength(AiRequestLimits.DeckTags), EachStringLength(AiRequestLimits.Tag)]
    public string[] DeckTags { get; init; } = [];

    [MaxLength(AiRequestLimits.FocusTags), EachStringLength(AiRequestLimits.Tag)]
    public string[] SuggestionTags { get; init; } = [];
}

public sealed record SuggestedCardDto
{
    public string Name { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public int Score { get; init; }
    public string? ScryfallId { get; init; }
    public CardDto? Card { get; init; }
}

public sealed record DeckSuggestionsDto
{
    public SuggestedCardDto[] LatestSet { get; init; } = [];
    public SuggestedCardDto[] TopSynergy { get; init; } = [];
    public SuggestedCardDto[] GameChangers { get; init; } = [];

    /// <summary>
    /// The sets <see cref="LatestSet"/> was drawn from, newest first. Shown in the UI so
    /// "latest sets" is a claim the user can check rather than take on trust.
    /// </summary>
    public RecentSetDto[] LatestSetSources { get; init; } = [];

    /// <summary>What the validation layer discarded from the model's proposals.</summary>
    public SuggestionDiagnosticsDto Diagnostics { get; init; } = new();
}

/// <summary>
/// Why suggestions were dropped between the model proposing them and the response.
/// </summary>
/// <remarks>
/// Validation turns hallucinations into missing results rather than wrong ones, which
/// is correct but invisible: a category returning nothing looks the same as a category
/// the model declined to fill. Reporting the rejections makes a 100%-rejection bug
/// observable instead of silent.
/// </remarks>
public sealed record SuggestionDiagnosticsDto
{
    /// <summary>Cards the model proposed, before validation.</summary>
    public int Proposed { get; init; }

    /// <summary>Cards returned to the caller, after validation and de-duplication.</summary>
    public int Accepted { get; init; }

    /// <summary>Rejection reason -> count. Empty when nothing was discarded.</summary>
    public Dictionary<string, int> Rejected { get; init; } = [];
}

// ---- Mana fine-tune -----------------------------------------

public sealed record ManaFineTuneRequest
{
    [Required(AllowEmptyStrings = true), StringLength(30)]
    public string Format { get; init; } = string.Empty;
    [Required, MaxLength(AiRequestLimits.DeckCardNames), EachStringLength(AiRequestLimits.CardName)]
    public string[] DeckCardNames { get; init; } = [];
    [Range(0, 500)]
    public int CurrentLands { get; init; }
    [Range(0, 500)]
    public int RecommendedLands { get; init; }
    [Range(0, 100)]
    public double AvgCmc { get; init; }
    [Required, MaxLength(6), EachStringLength(1)]
    public string[] ActiveColors { get; init; } = [];
}

public sealed record ManaLandSuggestion
{
    public string Name { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;

    /// <summary>Usual printing, so the client can add the card directly.</summary>
    public string? ScryfallId { get; init; }

    /// <summary>Resolved card data; suggestions that fail to resolve are dropped.</summary>
    public CardDto? Card { get; init; }
}

public sealed record ManaFineTuneDto : Services.IConditionalCacheEntry
{
    public string[] Advice { get; init; } = [];
    public ManaLandSuggestion[] LandSuggestions { get; init; } = [];

    // Not serialised, so the answer and the stored cache rows keep their shape.
    internal TimeSpan? Lifetime { get; init; }
    bool Services.IConditionalCacheEntry.Cacheable => true;
    TimeSpan? Services.IConditionalCacheEntry.Lifetime => Lifetime;
}

// ---- Synergy scoring ----------------------------------------

public sealed record SynergyRequest
{
    [CardId] public string CommanderOracleId { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardName)] public string CommanderName { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardText)] public string CommanderText { get; init; } = string.Empty;
    [CardId] public string CardOracleId { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardName)] public string CardName { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardText)] public string CardText { get; init; } = string.Empty;

    [MaxLength(AiRequestLimits.DeckCardNames), EachStringLength(AiRequestLimits.CardName)]
    public string[] DeckCardNames { get; init; } = [];
}

public sealed record SynergyResultDto
{
    public int Score { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>One card's synergy verdict within a scored deck.</summary>
public sealed record ScoredCardDto
{
    public string OracleId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Score { get; init; }
    public string Reason { get; init; } = string.Empty;
}

/// <summary>
/// Synergy scores for every card in a deck, from a single batched call.
/// </summary>
/// <remarks>
/// Scoring cards one at a time costs one request each; a 99-card deck is one request
/// here. Results are written to the same cache the per-card endpoint reads, so scoring
/// a deck warms it for subsequent single-card lookups.
/// </remarks>
public sealed record DeckScoreDto
{
    public ScoredCardDto[] Cards { get; init; } = [];

    /// <summary>Mean score across <see cref="Cards"/>, as a rough deck-cohesion signal.</summary>
    public int AverageScore { get; init; }

    /// <summary>How many cards the average covers, of <see cref="CardCount"/> asked about.</summary>
    public int ScoredCount { get; init; }

    public int CardCount { get; init; }

    /// <summary>Cards scoring below <see cref="WeakThreshold"/> — the obvious swap candidates.</summary>
    public ScoredCardDto[] WeakestCards { get; init; } = [];

    public const int WeakThreshold = 55;
}

// ---- AI deck build ------------------------------------------

public sealed record AiBuildRequest
{
    [CardId] public string CommanderOracleId { get; init; } = string.Empty;

    /// <summary>1–5. Validated: an out-of-range value would disable the game-changer gate.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 5)]
    public int Bracket { get; init; } = 3;

    [Required, RegularExpression("^(budget|mid|any)$")]
    public string PriceRange { get; init; } = "any";       // "budget" | "mid" | "any"
    public bool IncludeSideboard { get; init; } = false;
    public bool IncludeMaybeboard { get; init; } = false;

    /// <summary>
    /// The deck the player asked for, in their own words.
    /// </summary>
    /// <remarks>
    /// The build had no such field. The brief picked the commander and then vanished, so a
    /// player typing "wolf tribal" got a wolf-ish commander and a deck built knowing nothing
    /// about wolves — the tribe hint came from the commander's own analysis and nothing
    /// else. It is the same free text the shortlist takes, capped and fenced the same way:
    /// attacker-controlled, never a cache key, never concatenated into the instructions.
    /// </remarks>
    [System.ComponentModel.DataAnnotations.StringLength(600)]
    public string? Brief { get; init; }
}

public sealed record AiRefineRequest
{
    /// <summary>Bracket the refined deck must still respect. Defaults to Commander's mid bracket.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 5)]
    public int Bracket { get; init; } = 3;

    [Required, RegularExpression("^(budget|mid|any)$")]
    public string PriceRange { get; init; } = "any";

    /// <summary>Upper bound on swaps, so a refine cannot quietly rebuild the whole deck.</summary>
    [System.ComponentModel.DataAnnotations.Range(0, 30)]
    public int MaxSwaps { get; init; } = 10;

    /// <summary>
    /// Propose the swaps and validate them, but write nothing.
    /// </summary>
    /// <remarks>
    /// Refine rewrites a saved deck in place, and there is no undo. The builder tells the
    /// player on screen that nothing is saved until they accept it, and an "improve this
    /// deck" button that quietly swapped ten cards would be the opposite of that promise.
    /// <para>
    /// A preview runs the identical validation ladder — colour identity, legality, bracket,
    /// already-in-deck — so what comes back is what would actually land, not a wish list.
    /// Accepting it goes to the apply endpoint with those swaps and costs no model call.
    /// </para>
    /// </remarks>
    public bool Preview { get; init; }
}

/// <summary>One card exchanged for another during a refine.</summary>
/// <summary>
/// Swaps a player accepted from a preview, to be applied without asking the model again.
/// </summary>
/// <remarks>
/// The names arrive from the caller, so every one goes back through the same validation
/// ladder the model's own proposals face. Nothing here is trusted because it was proposed
/// by us a moment ago.
/// </remarks>
public sealed record AiApplySwapsRequest
{
    [Required, RegularExpression("^(budget|mid|any)$")]
    public string PriceRange { get; init; } = "any";

    [Required]
    [MaxLength(25)]
    public CardSwapDto[] Swaps { get; init; } = [];

    [Range(1, 5)]
    public int Bracket { get; init; } = 3;
}

/// <remarks>Bounded because accepted swaps come back from the client in <see cref="AiApplySwapsRequest"/>.</remarks>
public sealed record CardSwapDto
{
    [StringLength(AiRequestLimits.CardName)] public string Out { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.CardName)] public string In { get; init; } = string.Empty;
    [StringLength(AiRequestLimits.SwapReason)] public string Why { get; init; } = string.Empty;
}

public sealed record AiRefineResultDto
{
    public CardSwapDto[] Swaps { get; init; } = [];

    /// <summary>Swaps the model proposed but that could not be applied, with the reason.</summary>
    public Dictionary<string, int> RejectedByReason { get; init; } = [];

    public int DeckSizeBefore { get; init; }
    public int DeckSizeAfter { get; init; }
}

public sealed record AiBuildResultDto
{
    public int CardsAdded { get; init; }
    public int SideboardAdded { get; init; }
    public int MaybeboardAdded { get; init; }
    public int CardsSkipped { get; init; }

    /// <summary>Main-deck slots this build was asked to fill.</summary>
    public int MainTarget { get; init; }

    /// <summary>
    /// Main-deck slots still empty after substitutes were exhausted. Zero for a
    /// complete deck; non-zero means the result is not legal and needs manual filling.
    /// </summary>
    public int MainShortfall { get; init; }

    /// <summary>Rejection reason -> count, for the cards that were discarded.</summary>
    public Dictionary<string, int> SkippedByReason { get; init; } = [];
}

// ---- Forum --------------------------------------------------

public sealed record ForumPostSummaryDto
{
    public Guid Id { get; init; }
    public Guid DeckId { get; init; }
    public string AuthorUsername { get; init; } = string.Empty;
    public string DeckName { get; init; } = string.Empty;
    public string? DeckCoverUri { get; init; }
    public string? DeckFormat { get; init; }
    public string? Description { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    public int CardCount { get; init; }
    public int SideboardCount { get; init; }
    public int MaybeboardCount { get; init; }
    public int CommentCount { get; init; }
    public DateTime PublishedAt { get; init; }
}

/// <summary>
/// A published deck as anonymous readers see it. Served by the <c>[AllowAnonymous]</c>
/// <c>GET /api/forum/{postId}</c>, so it carries no account id (the username is enough to
/// route to the author's profile) and its cards are <see cref="PublicDeckCardDto"/>, which
/// has nowhere to put the owner's notes, tags, condition, language, acquisition date or
/// price at add. <c>PublicDtoPrivacyTests</c> fails the build if a private field arrives.
/// </summary>
public sealed record ForumPostDetailDto
{
    public DeckCategoryDto[] Categories { get; init; } = [];
    public Guid Id { get; init; }
    public Guid DeckId { get; init; }
    public string AuthorUsername { get; init; } = string.Empty;
    public string DeckName { get; init; } = string.Empty;
    public string? DeckCoverUri { get; init; }
    public string? DeckFormat { get; init; }
    public string? CommanderOracleId { get; init; }
    public string? SecondaryCommanderOracleId { get; init; }
    public string? CommanderImageUri { get; init; }
    public string? CommanderName { get; init; }
    public string? Description { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    public int CardCount { get; init; }
    public int SideboardCount { get; init; }
    public int MaybeboardCount { get; init; }
    public DateTime PublishedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public PublicDeckCardDto[] Cards { get; init; } = [];
    public ForumCommentDto[] Comments { get; init; } = [];
}

/// <summary>
/// One card row of a published deck: which card, which printing, how many of each finish,
/// its board and its ordered category ids. The separate <see cref="CollectionCardDto"/> is the
/// owner's row, with notes, tags, condition, language, acquisition date and price at add
/// (per row and per finish). Counts are public, money is not, and this record has no
/// property that could carry either the money or the owner's private annotations.
/// </summary>
public sealed record PublicDeckCardDto
{
    public Guid[] CategoryIds { get; init; } = [];
    /// <summary>The deck row's id; opaque, and only useful as a stable list key.</summary>
    public Guid Id { get; init; }
    public string OracleId { get; init; } = string.Empty;
    public string? ScryfallId { get; init; }
    public int Quantity { get; init; }
    public int QuantityFoil { get; init; }
    public int QuantityEtched { get; init; }
    public string Board { get; init; } = "main";
    public CardDto? CardDetails { get; init; }
}

/// <summary>A forum comment. Public, so it names its author by username only.</summary>
public sealed record ForumCommentDto
{
    public Guid Id { get; init; }
    public string AuthorUsername { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

// User profiles (public profile, stats, avatar, self-edit) live in ProfileDtos.cs.

/// <summary>
/// Per-user display choices, stored as one JSON blob on the user row.
/// </summary>
/// <remarks>
/// Every field the client sends must exist here. The controller round-trips through this
/// record, so a property the client knows about and this does not is dropped on save and
/// comes back empty — the setting appears to work until the page is reloaded. The client's
/// <c>UserPreferences</c> in <c>preferences-api.service.ts</c> is the matching half.
/// Deck and collection views are independent. PUT replaces <see cref="DeckLayout"/> even
/// when omitted or null. For the other six deck fields, omission or null keeps the saved value.
/// GET returns stored layouts unchanged. Only the client knows how to interpret <c>visual</c>.
/// </remarks>
public sealed record UserPreferencesDto
{
    private const string UnknownValue = "{0} is not a known value.";

    [AllowedValues(null, "list", "grid", "stacks", "free", "visual", ErrorMessage = UnknownValue)]
    public string? DeckLayout { get; init; }
    [AllowedValues(null, "none", "cmc", "type", "creature-split", "name", "subtype", "color", "color-identity",
        "rarity", "artist", "set", "price", "month", ErrorMessage = UnknownValue)]
    public string? DeckGroup { get; init; }
    [AllowedValues(null, "cmc", "name", "price", "rarity", "added", ErrorMessage = UnknownValue)]
    public string? DeckSort { get; init; }
    [AllowedValues(null, "asc", "desc", ErrorMessage = UnknownValue)]
    public string? DeckSortDir { get; init; }
    [AllowedValues(null, "full", "half", "name", "text", "thumbnail", ErrorMessage = UnknownValue)]
    public string? DeckDisplay { get; init; }
    [Range(0.5, 2.0)] public double? DeckZoom { get; init; }
    public bool? DeckSwapMode { get; init; }

    [StringLength(200)] public string? ForumLayout { get; init; }
    [StringLength(200)] public string? ForumSort { get; init; }
    [StringLength(200)] public string? CollectionLayout { get; init; }
    [StringLength(200)] public string? CollectionGroup { get; init; }
    [Range(0.5, 2.0)] public double? CollectionZoom { get; init; }
    public bool? CollectionSwapMode { get; init; }
    /// <summary>The account's chosen view per Insights section. Decks and collections share
    /// manaCurve, types and mostValuable (#753, #1159).
    /// PUT updates only the sections supplied. An omitted, null or empty map keeps all choices.</summary>
    [MaxLength(InsightViewsAttribute.Sections), InsightViews] public Dictionary<string, string>? InsightViews { get; init; }
}

public sealed record PublishDeckRequest(Guid DeckId, [StringLength(2000)] string? Description = null);
public sealed record CopyDeckRequest([Required(ErrorMessage = "Send a copy id.")] Guid? CopyId);
public sealed record CreateCommentRequest([Required, StringLength(4000)] string Content);
public sealed record UpdateCommentRequest([Required, StringLength(4000)] string Content);

// ---- Commanders --------------------------------------------------

/// <summary>CanPair is independent of the name filter and page. Total counts all filtered matches.</summary>
public sealed record CommanderPartnersDto(bool CanPair, int Total, CardDto[] Cards);

public sealed record CommanderSummaryDto
{
    public string OracleId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? ImageUri { get; init; }
    public string? ImageUriArtCrop { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    public string? ManaCost { get; init; }
    public int DeckCount { get; init; }
    public int Rank { get; init; }
}

public sealed record CommanderProfileDto
{
    public string OracleId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? ImageUri { get; init; }
    public string? ImageUriArtCrop { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    public string? ManaCost { get; init; }
    public string? OracleText { get; init; }
    public int DeckCount { get; init; }
    public int Rank { get; init; }
    public TagCountDto[] TopTags { get; init; } = [];
}

public sealed record TagCountDto(string Tag, int Count);

public sealed record CommanderCardEntryDto
{
    public CardDto Card { get; init; } = null!;
    public int DeckCount { get; init; }
    public int TotalDecks { get; init; }
    public double InclusionPercent { get; init; }
    public bool IsGameChanger { get; init; }
}

public sealed record CommanderCardsDto
{
    public int TotalDecks { get; init; }
    public CommanderCardEntryDto[] Cards { get; init; } = [];
}

public sealed record CommanderHistoryPointDto(string Month, int DeckCount);

public sealed record SimilarCommanderDto
{
    public string OracleId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? ImageUri { get; init; }
    public string? ImageUriArtCrop { get; init; }
    public string[] ColorIdentity { get; init; } = [];
    public int DeckCount { get; init; }
    public int SharedCards { get; init; }
    public int Rank { get; init; }
}

public sealed record CommanderDeckDto
{
    public Guid ForumPostId { get; init; }
    public Guid DeckId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string AuthorUsername { get; init; } = string.Empty;
    public DateTime PublishedAt { get; init; }
    public int CardCount { get; init; }
    public int SideboardCount { get; init; }
    public int MaybeboardCount { get; init; }
    public int Bracket { get; init; }
    public string[] Tags { get; init; } = [];
    public string[] ColorIdentity { get; init; } = [];
}

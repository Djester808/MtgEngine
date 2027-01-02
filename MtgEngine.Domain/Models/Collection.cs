namespace MtgEngine.Domain.Models;

/// <summary>One named category in a deck's display order. Cards reference its stable id.</summary>
public sealed class DeckCategory
{
    public const int MaxPerDeck = 40;
    public const int NameLimit = 40;
    public const int MaxPerCard = 10;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeckId { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public int Position { get; set; }
}

/// <summary>A private, ordered group of decks. NameKey is the invariant uppercase of the trimmed name.</summary>
public sealed class DeckFolder
{
    public const int MaxPerUser = 100;
    public const int NameLimit = 60;

    public Guid Id { get; set; } = Guid.NewGuid();
    public required string UserId { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public int Position { get; set; }
}

/// <summary>
/// Represents a user's card collection (e.g., "My Collection", "Modern Staples", etc.)
/// </summary>
public sealed class Collection
{
    public const int DeckNameLimit = 200;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CoverUri { get; set; }
    public string? Format { get; set; }
    public string? CommanderOracleId { get; set; }
    public string? SecondaryCommanderOracleId { get; set; }

    /// <summary>
    /// The one colour the owner chose because a commander's text asks for it: W, U, B, R or G.
    /// A commander that asks for none ignores it.
    /// </summary>
    public string? CommanderColor { get; set; }
    public bool IsDeck { get; set; }
    public Guid? FolderId { get; set; }
    public DeckFolder? Folder { get; set; }
    public ICollection<DeckCategory> Categories { get; set; } = [];

    /// <summary>Within a folder, unranked decks come first, newest first.</summary>
    public int? DeckOrder { get; set; }

    /// <summary>
    /// What a non-deck collection holds (#119): <see cref="CollectionKinds.Collection"/> (owned
    /// cards), <see cref="CollectionKinds.Wishlist"/> (wanted, not owned) or
    /// <see cref="CollectionKinds.Trade"/> (owned and offered for trade).
    /// </summary>
    public string Kind { get; set; } = CollectionKinds.Collection;
    public string? Notes { get; set; }
    public List<string> Tags { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Set when the owner deletes the collection or deck. Until the purge window ends the row,
    /// its cards and its forum discussion stay in the database, hidden from every read, so
    /// Undo can bring them back.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// Cards owned in this collection
    /// </summary>
    public ICollection<CollectionCard> Cards { get; set; } = [];

    public Collection() { }

    public Collection(string userId, string name, string? description = null, bool isDeck = false, string? coverUri = null)
    {
        UserId = userId;
        Name = name;
        Description = description;
        IsDeck = isDeck;
        CoverUri = coverUri;
    }
}

/// <summary>The kinds a non-deck collection can be (#119).</summary>
public static class CollectionKinds
{
    public const string Collection = "collection";
    public const string Wishlist = "wishlist";
    public const string Trade = "trade";

    /// <summary>The request pattern that admits exactly these three kinds.</summary>
    public const string Pattern = "^(collection|wishlist|trade)$";
}

/// <summary>
/// A collection or deck entry for an Oracle card and optional selected printing.
/// Quantities describe multiple copies; this row is not one in-game card instance.
/// </summary>
public sealed class CollectionCard
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CollectionId { get; set; }
    public Collection Collection { get; set; } = null!;

    /// <summary>The oracle ID of the card (from CardDefinition)</summary>
    public string OracleId { get; set; } = string.Empty;

    /// <summary>The Scryfall card ID (for tracking specific printings)</summary>
    public string? ScryfallId { get; set; }

    /// <summary>How many non-foil copies we own</summary>
    public int Quantity { get; set; } = 1;

    /// <summary>How many foil copies we own</summary>
    public int QuantityFoil { get; set; }
    public int QuantityEtched { get; set; }
    public string FinishMetadataJson { get; set; } = "{}";

    /// <summary>Custom notes about this copy</summary>
    public string? Notes { get; set; }

    /// <summary>Which deck zone this card belongs to: "main", "side", or "maybe"</summary>
    public string Language { get; set; } = "en";
    public string? Condition { get; set; }
    public decimal? PurchasePrice { get; set; }
    public string? PurchaseCurrency { get; set; }
    public string TagsJson { get; set; } = "[]";
    /// <summary>Only the first id counts for grouping. Different boards can have different choices.</summary>
    public Guid[] CategoryIds { get; set; } = [];
    public string Board { get; set; } = "main";

    /// <summary>Where the owner keeps these copies (#122); null when no location is set.</summary>
    public Guid? StorageLocationId { get; set; }

    /// <summary>When this card was added to the collection</summary>
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Market price (Scryfall daily, TCGplayer USD) at the moment the row was created.
    /// Null for rows that predate price tracking. Never updated afterwards — it is the
    /// baseline the client compares today's price against.
    /// </summary>
    public decimal? PriceUsdAtAdd { get; set; }

    /// <summary>Foil price at add time; see <see cref="PriceUsdAtAdd"/>.</summary>
    public decimal? PriceUsdFoilAtAdd { get; set; }
    public decimal? PriceUsdEtchedAtAdd { get; set; }

    public CollectionCard() { }

    public CollectionCard(
        Guid collectionId,
        string oracleId,
        string? scryfallId = null,
        int quantity = 1,
        int quantityFoil = 0,
        string? notes = null,
        string board = "main")
    {
        CollectionId = collectionId;
        OracleId = oracleId;
        ScryfallId = scryfallId;
        Quantity = quantity;
        QuantityFoil = quantityFoil;
        Notes = notes;
        Board = board;
    }
}

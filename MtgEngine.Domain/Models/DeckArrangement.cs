namespace MtgEngine.Domain.Models;

/// <summary>Private Free arrange columns, stored separately so moving cards never edits the deck.</summary>
public sealed class DeckArrangement
{
    public const int MaxColumns = 200;
    public const int NameLimit = 100;
    public const int MinWidth = 120;
    public const int MaxWidth = 4000;
    public const int MaxCards = 5000;
    public const int MaxBodyBytes = 384 * 1024;

    public Guid DeckId { get; set; }
    public required string ColumnsJson { get; set; }
    public int Version { get; set; }
    public DateTime UpdatedAt { get; set; }
}

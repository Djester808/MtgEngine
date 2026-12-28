namespace MtgEngine.Domain.Models;

public enum DeckChange
{
    Create, Copy, Seed, Import, Build, Swaps, Add, Edit, Remove, Move, Bulk, Categories,
    Name, Format, Commander, Details, Delete, Undo, Restore
}

/// <summary>Private deck revision. Before is compressed and never part of the list projection.</summary>
public sealed class DeckHistoryEntry
{
    public long Id { get; set; }
    public Guid DeckId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DeckChange Kind { get; set; }
    public Guid? RowId { get; set; }
    public string? OracleId { get; set; }
    public string? CardName { get; set; }
    public int Count { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public byte[] Before { get; set; } = [];
}

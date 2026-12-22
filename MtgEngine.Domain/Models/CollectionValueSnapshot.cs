namespace MtgEngine.Domain.Models;

/// <summary>
/// What one collection was worth on one day, recorded by the daily value snapshot worker or,
/// for a day it missed, worked out later from that day's prices and copies (#765). One row per (CollectionId, CapturedAt); the unique index
/// enforces it. Owner-only data: money is never public.
/// </summary>
public sealed class CollectionValueSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid CollectionId { get; set; }

    /// <summary>UTC date (midnight) of the capture.</summary>
    public DateTime CapturedAt { get; set; }

    /// <summary>Market value in USD, each copy at its own finish's price.</summary>
    public decimal ValueUsd { get; set; }

    /// <summary>Copies that had a price for their finish; the rest are not in <see cref="ValueUsd"/>.</summary>
    public int PricedCopies { get; set; }
}

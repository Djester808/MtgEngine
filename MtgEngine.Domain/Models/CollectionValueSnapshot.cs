namespace MtgEngine.Domain.Models;

/// <summary>
/// What one collection was worth on one day, recorded by the daily value snapshot worker.
/// Scryfall publishes only today's prices, so the series exists from the day the worker
/// first saw the collection. One row per (CollectionId, CapturedAt); the unique index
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

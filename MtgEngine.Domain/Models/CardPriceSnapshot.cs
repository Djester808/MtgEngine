namespace MtgEngine.Domain.Models;

/// <summary>Where a day's prices came from.</summary>
public enum PriceSource
{
    /// <summary>Recorded on the day itself from Scryfall's current prices.</summary>
    Scryfall = 0,
    /// <summary>Filled in later from MTGJSON's 90-day history (#765).</summary>
    Mtgjson = 1,
}

/// <summary>
/// One day's market prices for one printing. Scryfall only publishes current prices, so the
/// daily snapshot worker records them going forward; the price backfill adds the days before
/// a printing was first owned and the days the server was off.
/// One row per (ScryfallId, CapturedAt) — the unique index enforces it.
/// </summary>
public sealed class CardPriceSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The printing this snapshot belongs to.</summary>
    public string ScryfallId { get; set; } = string.Empty;

    /// <summary>UTC date (midnight) of the capture.</summary>
    public DateTime CapturedAt { get; set; }

    public decimal? Usd { get; set; }
    public decimal? UsdFoil { get; set; }
    public decimal? UsdEtched { get; set; }
    public decimal? Eur { get; set; }
    public decimal? EurFoil { get; set; }
    public decimal? Tix { get; set; }

    public PriceSource Source { get; set; }
}

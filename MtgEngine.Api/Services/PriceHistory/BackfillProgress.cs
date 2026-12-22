using System.Text.Json;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>
/// What the backfill has already done (#765), kept beside the downloaded files so a restart neither
/// downloads nor reads them again for nothing. Missing progress costs another pass. If the database
/// loses either saved snapshot, discard the coverage and check the owned printings again.
/// </summary>
internal sealed class BackfillProgress
{
    private const string FileName = "progress.json";

    /// <summary>When the source was last asked for newer files.</summary>
    public DateTime CheckedAt { get; set; }

    /// <summary>The price file last read to the end, by its tag, and the day it was built.</summary>
    public string? ReadTag { get; set; }
    public DateTime ReadBuilt { get; set; }

    /// <summary>One row from the most recent import that added prices, to detect a database restore.</summary>
    public Guid? ImportedSnapshotId { get; set; }

    /// <summary>A row from the newest day at save time, to detect restores that kept the import.</summary>
    public Guid? LatestSnapshotId { get; set; }

    /// <summary>An import finished and its value pass has yet to succeed.</summary>
    public bool ValuesDue { get; set; }

    /// <summary>UTC day of the last successful value pass, including one that found nothing to add.</summary>
    public DateTime LastValueRun { get; set; }

    /// <summary>Per printing (Scryfall id), the last day that needs no more filling.</summary>
    public Dictionary<string, DateTime> CoveredThrough { get; set; } = [];

    public static BackfillProgress Load(string folder)
    {
        var path = Path.Combine(folder, FileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<BackfillProgress>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (JsonException)
        {
            // Cut off by a crash while it was being written.
            return new();
        }
    }

    public void Save(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(this));
    }
}

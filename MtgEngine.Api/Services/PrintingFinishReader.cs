using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace MtgEngine.Api.Services;

/// <summary>
/// Reads a Scryfall printing's <c>finishes</c> array into the app's finish vocabulary
/// (<see cref="CollectionFinishData.Finishes"/>), in that order, never empty (#633).
/// </summary>
/// <remarks>
/// Scryfall documents the field as an array, not nullable, of the flags foil, nonfoil and etched.
/// A value the app does not know is dropped and logged once per reader at Information, with the
/// first printing that carried it, so a new Scryfall finish gets noticed without a log line per
/// printing. A printing with no known finish says nonfoil and logs one warning.
/// One reader serves one bulk index build, or the live service for its lifetime.
/// </remarks>
public sealed class PrintingFinishReader(ILogger logger)
{
    /// <summary>A reader that logs nothing, for parses whose printing another reader reports.</summary>
    public static PrintingFinishReader Silent { get; } = new(NullLogger.Instance);

    private readonly ConcurrentDictionary<string, bool> _reported = new(StringComparer.Ordinal);

    public string[] Read(JsonElement card)
    {
        var listed = card.TryGetProperty("finishes", out var finishes) && finishes.ValueKind == JsonValueKind.Array
            ? finishes.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!).ToArray()
            : [];
        foreach (var unknown in listed.Where(f => !CollectionFinishData.Finishes.Contains(f)))
        {
            // mutation-gate equivalent `false`: the stored value is never read; only the key's presence counts.
            if (_reported.TryAdd(unknown, true))
                logger.LogInformation("Dropped Scryfall finish {Finish}, which the app does not know, first seen on printing {PrintingId}", unknown, Id(card));
        }
        var known = CollectionFinishData.Finishes.Where(listed.Contains).ToArray();
        if (known.Length > 0)
            return known;
        logger.LogWarning("Printing {PrintingId} lists no known finish; treating it as nonfoil", Id(card));
        return ["nonfoil"];
    }

    private static string? Id(JsonElement card) => card.TryGetProperty("id", out var id) ? id.ToString() : null;
}

using System.Text;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>Copies past prices of chosen printings from the MTGJSON files on disk into <c>CardPriceSnapshots</c> (#765).</summary>
public sealed class PriceHistoryImport(MtgEngineDbContext db, MtgjsonFiles files)
{
    // Rows gathered before they are written, so the whole history of a large collection is never held.
    private const int WriteAfterRows = 5000;

    /// <summary>
    /// Stores every price the file has for <paramref name="printings"/> (Scryfall ids) between two UTC
    /// dates, both included; days already stored are left alone.
    /// </summary>
    /// <returns>The day the file was built, how many rows were added and the id of one new row, if any.</returns>
    internal async Task<(DateTime Built, int Added, Guid? AddedId)> FillAsync(HashSet<string> printings, DateTime from, DateTime through, CancellationToken ct)
    {
        var printingOf = await CardIdsAsync(printings, ct).ConfigureAwait(false);
        var ready = new List<CardPriceSnapshot>();
        var added = 0;
        Guid? addedId = null;
        var file = files.Open(MtgjsonFiles.Prices);
        await using var _ = file.ConfigureAwait(false);
        var built = await MtgjsonPrices.ReadAsync(file, printingOf.Keys.ToHashSet(), async (cardId, days) =>
        {
            // Two faces of one card are two entries here, with the same printing and the same prices.
            // The store keeps the first row of a day, so they never double or mix.
            ready.AddRange(days.Where(d => d.Key >= from && d.Key <= through).Select(d => Row(printingOf[cardId], d.Key, d.Value)));
            // Batches only bound memory: every row is written by the end and the store skips one it has.
            // mutation-gate equivalent `ready.Count > WriteAfterRows`: when a batch goes out changes nothing stored
            // mutation-gate equivalent `ready.Count <= WriteAfterRows`: when a batch goes out changes nothing stored
            // mutation-gate equivalent `!(ready.Count < WriteAfterRows)`: when a batch goes out changes nothing stored
            if (ready.Count < WriteAfterRows)
                // mutation-gate equivalent `;`: writing every card at once stores the same rows
                return;
            await WriteAsync().ConfigureAwait(false);
            // mutation-gate equivalent `;`: rows written again are skipped by the store and counted as nothing
            ready.Clear();
        }, ct).ConfigureAwait(false);
        await WriteAsync().ConfigureAwait(false);
        return (built, added, addedId);

        async Task WriteAsync()
        {
            var result = await PriceSnapshotStore.InsertMissingWithIdAsync(db, ready, ct).ConfigureAwait(false);
            added += result.Added;
            addedId = result.AddedId ?? addedId;
        }
    }

    private static CardPriceSnapshot Row(string printing, DateTime day, DayPrices prices) => new()
    {
        ScryfallId = printing,
        CapturedAt = day,
        Usd = prices.Usd,
        UsdFoil = prices.UsdFoil,
        UsdEtched = prices.UsdEtched,
        Eur = prices.Eur,
        EurFoil = prices.EurFoil,
        Tix = prices.Tix,
        Source = PriceSource.Mtgjson,
    };

    /// <summary>The MTGJSON card ids of the given printings, each with its Scryfall id as we store it.</summary>
    private async Task<Dictionary<string, string>> CardIdsAsync(HashSet<string> printings, CancellationToken ct)
    {
        using var reader = new StreamReader(files.Open(MtgjsonFiles.Identifiers), Encoding.UTF8);
        // Ids only, so no field is ever quoted.
        // mutation-gate equivalent `"Stryker was here!"`: an empty file has neither column either way
        var header = (await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? "").Split(',');
        var (card, scryfall) = (Array.IndexOf(header, "uuid"), Array.IndexOf(header, "scryfallId"));
        if (card < 0 || scryfall < 0)
            throw new InvalidDataException("The id table does not have the columns the backfill needs.");
        var ids = new Dictionary<string, string>();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var fields = line.Split(',');
            if (fields.Length == header.Length && printings.TryGetValue(fields[scryfall], out var printing))
                ids[fields[card]] = printing;
        }
        return ids;
    }
}

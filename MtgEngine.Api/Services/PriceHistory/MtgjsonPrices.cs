using System.Globalization;
using System.Text.Json;

namespace MtgEngine.Api.Services.PriceHistory;

/// <summary>One printing's prices on one day, in the shape <c>CardPriceSnapshots</c> stores.</summary>
internal sealed class DayPrices
{
    public decimal? Usd { get; set; }
    public decimal? UsdFoil { get; set; }
    public decimal? UsdEtched { get; set; }
    public decimal? Eur { get; set; }
    public decimal? EurFoil { get; set; }
    public decimal? Tix { get; set; }
}

/// <summary>
/// Reads MTGJSON's price file as a stream (#765). Decompressed it is over a gigabyte, so it is
/// never held whole: one card at a time is in memory, and only the cards asked for are read.
/// </summary>
internal static class MtgjsonPrices
{
    /// <summary>The largest single entry accepted. A card's 90 days take tens of kilobytes.</summary>
    internal const int MaxEntryBytes = 4 << 20;

    private const int InitialBufferBytes = 1 << 18;

    // A price past this is a broken file, not a card; it also keeps every value inside the store's range.
    private const decimal MaxPrice = 10_000_000m;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Meta(string? Date);
    private sealed record Card(Paper? Paper, Online? Mtgo);
    private sealed record Paper(Provider? Tcgplayer, Provider? Cardmarket);
    private sealed record Online(Provider? Cardhoarder);
    private sealed record Provider(string? Currency, Retail? Retail);
    private sealed record Retail(Dictionary<string, decimal>? Normal, Dictionary<string, decimal>? Foil, Dictionary<string, decimal>? Etched);

    /// <summary>
    /// Calls <paramref name="onCard"/> with the daily prices of each card in <paramref name="cardIds"/>
    /// (MTGJSON ids), in file order, and returns the day the file was built.
    /// </summary>
    /// <exception cref="JsonException">The file is not whole, valid JSON.</exception>
    /// <exception cref="InvalidDataException">The file is not in the shape the backfill knows.</exception>
    public static async Task<DateTime> ReadAsync(
        Stream file, IReadOnlySet<string> cardIds, Func<string, Dictionary<DateTime, DayPrices>, Task> onCard, CancellationToken ct)
    {
        var buffer = new byte[InitialBufferBytes];
        var filled = 0;
        var state = new JsonReaderState();
        DateTime? built = null;
        var found = new List<(string Id, Card Card)>();
        int read;
        do
        {
            read = await file.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            filled += read;
            var consumed = Scan(buffer.AsSpan(0, filled), read == 0, ref state, cardIds, found, ref built);
            foreach (var (id, card) in found)
                await onCard(id, Days(card)).ConfigureAwait(false);
            found.Clear();
            filled -= consumed;
            buffer.AsSpan(consumed, filled).CopyTo(buffer);
            if (filled == buffer.Length)
            {
                if (buffer.Length >= MaxEntryBytes)
                    throw new InvalidDataException("An entry in the price file is larger than any card's prices.");
                Array.Resize(ref buffer, buffer.Length * 2);
            }
        } while (read > 0);
        return built ?? throw new InvalidDataException("The price file does not say which day it was built.");
    }

    /// <summary>
    /// Reads every whole entry in <paramref name="json"/> and returns how many bytes that took. An
    /// entry cut off by the end of the buffer is left for the next call.
    /// </summary>
    private static int Scan(ReadOnlySpan<byte> json, bool isLast, ref JsonReaderState state, IReadOnlySet<string> cardIds,
        List<(string, Card)> found, ref DateTime? built)
    {
        var reader = new Utf8JsonReader(json, isLast, state);
        while (true)
        {
            var entry = reader;
            if (!reader.Read())
                break;
            // "data" is stepped into, so its cards come up as names one level down.
            if (reader.TokenType != JsonTokenType.PropertyName || (reader.CurrentDepth == 1 && reader.ValueTextEquals("data")))
                continue;
            var end = reader;
            if (!end.TrySkip())
            {
                reader = entry;
                break;
            }
            var name = reader.GetString()!;
            if (reader.CurrentDepth == 1 && name == "meta")
                // mutation-gate equivalent `"Stryker was here!"`: a missing date is not a day either way, and both throw
                built = Day(JsonSerializer.Deserialize<Meta>(ref reader, Json)?.Date ?? "");
            else if (reader.CurrentDepth == 2 && cardIds.Contains(name) && JsonSerializer.Deserialize<Card>(ref reader, Json) is { } card)
                found.Add((name, card));
            reader = end;
        }
        state = reader.CurrentState;
        return (int)reader.BytesConsumed;
    }

    /// <summary>
    /// The prices Scryfall also publishes, by day: TCGplayer's market price in USD, Cardmarket's in
    /// EUR and Cardhoarder's in tix. The other sellers in the file are left out, because their prices
    /// would put a step in the line where the backfill meets the recorded days.
    /// </summary>
    private static Dictionary<DateTime, DayPrices> Days(Card card)
    {
        var days = new Dictionary<DateTime, DayPrices>();
        void Put(Dictionary<string, decimal>? prices, Action<DayPrices, decimal> set)
        {
            foreach (var (date, price) in prices ?? [])
            {
                if (price is <= 0 or > MaxPrice)
                    continue;
                var day = Day(date);
                if (!days.TryGetValue(day, out var row))
                    days[day] = row = new DayPrices();
                set(row, price);
            }
        }

        if (card.Paper?.Tcgplayer is { Currency: "USD", Retail: { } usd })
        {
            Put(usd.Normal, (row, price) => row.Usd = price);
            Put(usd.Foil, (row, price) => row.UsdFoil = price);
            Put(usd.Etched, (row, price) => row.UsdEtched = price);
        }
        if (card.Paper?.Cardmarket is { Currency: "EUR", Retail: { } eur })
        {
            Put(eur.Normal, (row, price) => row.Eur = price);
            Put(eur.Foil, (row, price) => row.EurFoil = price);
        }
        // The file labels tix "USD", but the numbers are the ones Scryfall gives as tix.
        Put(card.Mtgo?.Cardhoarder?.Retail?.Normal, (row, price) => row.Tix = price);
        return days;
    }

    private static DateTime Day(string text) =>
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)
            ? day
            : throw new InvalidDataException("The price file holds a date that is not a day.");
}

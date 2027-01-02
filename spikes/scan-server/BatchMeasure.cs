using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Domain.Models;

namespace ScanServerSpike;

/// <summary>20, 100 and 500 lines into a collection of 10,000 rows, over the real HTTP pipeline.</summary>
internal static class BatchMeasure
{
    private const int Held = 10_000;
    private static readonly int[] Sizes = [20, 100, 500];

    public static async Task RunAsync(string work)
    {
        var bulk = GeneratedBulk.Make(work, 5_000, 20_000, 200);
        Index(bulk);
        await using var host = await SpikeHost.StartAsync(work, bulk);
        var (user, client) = await host.UserAsync();

        // Warm up code paths on a small collection, so the first figure is not a JIT figure.
        for (var i = 0; i < 3; i++)
        {
            var warm = await host.CollectionAsync(user, "warm", Rows(bulk, 0, 100));
            await client.PostJsonAsync($"api/collections/{warm}/cards", Single(Line(bulk, 50))).OkAsync();
            await client.PostJsonAsync($"api/collections/{warm}/import", new { lines = new[] { Import(Line(bulk, 51)) } }).OkAsync();
            await client.PostJsonAsync($"api/spike/collections/{warm}/scan-batches", new ScanBatchRequest(Guid.NewGuid(), [Line(bulk, 52)])).OkAsync();
        }

        Console.WriteLine($"collection of {Held:N0} rows; half of the lines are printings it already holds; ms, median of the runs");
        Console.WriteLine("lines | request KB | import (sets) | batch (adds) | sent again | undo | undo record KB");
        foreach (var size in Sizes)
        {
            (user, client) = await host.UserAsync();
            var lines = Lines(bulk, size);
            var body = new ScanBatchRequest(Guid.NewGuid(), lines);
            var kb = JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web).Length / 1024.0;

            List<double> import = [], batch = [], again = [], back = [], record = [];
            for (var run = 0; run < 5; run++)
            {
                var a = await host.CollectionAsync(user, "import", Rows(bulk, 0, Held));
                import.Add(await Spike.MsAsync(() => client.PostJsonAsync($"api/collections/{a}/import", new { lines = lines.Select(Import) }).OkAsync()));

                var b = await host.CollectionAsync(user, "batch", Rows(bulk, 0, Held));
                var request = body with { BatchId = Guid.NewGuid() };
                ScanBatchResult? result = null;
                batch.Add(await Spike.MsAsync(async () =>
                    result = await (await client.PostJsonAsync($"api/spike/collections/{b}/scan-batches", request).OkAsync()).Content.ReadFromJsonAsync<ScanBatchResult>()));
                if (result!.Copies != size)
                    throw new InvalidOperationException($"filed {result.Copies} of {size}");
                again.Add(await Spike.MsAsync(() => client.PostJsonAsync($"api/spike/collections/{b}/scan-batches", request).OkAsync()));
                record.Add(await host.WithDbAsync(db => db.CollectionUndos.Where(u => u.Id == result.UndoToken).Select(u => u.BeforeJson.Length).SingleAsync()) / 1024.0);
                back.Add(await Spike.MsAsync(() => client.UndoAsync(result.UndoToken.ToString()!).OkAsync()));
                if ((await host.CardsAsync(b)).Sum(c => c.Quantity + c.QuantityFoil) != Held)
                    throw new InvalidOperationException("Undo did not restore the collection.");
            }
            Console.WriteLine($"{size,5} | {kb,10:0.0} | {Spike.Median(import),13:0} | {Spike.Median(batch),12:0} | {Spike.Median(again),10:0.0} | {Spike.Median(back),4:0} | {Spike.Median(record),8:0}");
        }
        await ContextAsync(host, bulk);
    }

    /// <summary>"You own N" and "your deck X needs it" for a whole session in one go.</summary>
    private static async Task ContextAsync(SpikeHost host, GeneratedBulk bulk)
    {
        var (user, client) = await host.UserAsync();
        await host.CollectionAsync(user, "binder", Rows(bulk, 0, Held));
        for (var d = 0; d < 30; d++)
            await host.CollectionAsync(user, $"Deck {d}", Rows(bulk, d * 130, 100), isDeck: true);
        await host.CollectionAsync(user, "wanted", Rows(bulk, 500, 200), kind: CollectionKinds.Wishlist);
        foreach (var size in Sizes)
        {
            var oracles = Lines(bulk, size).Select(l => bulk.Rows.First(r => r.Id == l.ScryfallId).Oracle).Distinct().ToArray();
            var times = new List<double>();
            var rows = 0;
            for (var run = 0; run < 15; run++)
                times.Add(await Spike.MsAsync(async () => rows = await host.WithDbAsync(async db => (await db.CollectionCards.AsNoTracking()
                    .Where(c => c.Collection.UserId == user && oracles.Contains(c.OracleId) && c.Board != "maybe")
                    .Select(c => new { c.OracleId, c.ScryfallId, c.Language, c.Quantity, c.QuantityFoil, c.QuantityEtched, c.CollectionId, c.Collection.Name, c.Collection.Kind, c.Collection.IsDeck })
                    .ToListAsync()).Count)));
            Console.WriteLine($"context for {size} lines ({oracles.Length} cards), 1 query, 13,200 rows of the user: {Spike.Median(times):0.0} ms, {rows} rows read");
        }
        var owned = new List<double>();
        long bytes = 0;
        for (var run = 0; run < 5; run++)
            owned.Add(await Spike.MsAsync(async () => bytes = (await (await client.GetAsync("api/collections/owned")).Content.ReadAsByteArrayAsync()).Length));
        Console.WriteLine($"today's GET api/collections/owned: {Spike.Median(owned):0} ms, {bytes / 1024} KB");
    }

    /// <summary>Rows of distinct printings from the catalogue, in a finish the printing has.</summary>
    public static IEnumerable<CollectionCard> Rows(GeneratedBulk bulk, int from, int count) =>
        bulk.Rows.Skip(from).Take(count).Select((r, i) => new CollectionCard(Guid.Empty, r.Oracle, r.Id,
            FinishOf(from + i) == "foil" ? 0 : 1, FinishOf(from + i) == "foil" ? 1 : 0));

    // GeneratedBulk: every fifth printing is foil only, the rest come in nonfoil.
    private static string FinishOf(int index) => index % 5 == 0 ? "foil" : "nonfoil";

    public static ScanBatchLine Line(GeneratedBulk bulk, int index) =>
        new(Guid.NewGuid(), bulk.Rows[index].Id, "en", FinishOf(index), 1, "NM");

    // Half from the 10,000 held printings, half from the 10,000 that are not held.
    public static ScanBatchLine[] Lines(GeneratedBulk bulk, int count) =>
        [.. Enumerable.Range(0, count).Select(i => Line(bulk, i % 2 == 0 ? i * 7 : Held + i * 7))];

    public static object Import(ScanBatchLine l) => new { l.ScryfallId, l.Language, l.Finish, l.Quantity, l.Condition, l.Location };

    public static object Single(ScanBatchLine l, string? oracle = null) => new
    {
        oracleId = oracle ?? Oracle[l.ScryfallId],
        l.ScryfallId,
        quantity = l.Finish == "nonfoil" ? l.Quantity : 0,
        quantityFoil = l.Finish == "foil" ? l.Quantity : 0,
        l.Language,
    };

    public static Dictionary<string, string> Oracle { get; private set; } = [];
    public static void Index(GeneratedBulk bulk) => Oracle = bulk.Rows.ToDictionary(r => r.Id, r => r.Oracle);
}

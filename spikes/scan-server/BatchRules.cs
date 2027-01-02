using System.Net;
using System.Net.Http.Json;
using MtgEngine.Domain.Models;

namespace ScanServerSpike;

/// <summary>What today's two write paths do with a scanned copy, and what the prototype does instead.</summary>
internal static class BatchRules
{
    private static int _failed;

    private static void Say(string what, object expected, object actual)
    {
        var ok = Equals(expected, actual);
        _failed += ok ? 0 : 1;
        Console.WriteLine($"{(ok ? "as expected" : "DIFFERENT  ")} | {what}: {actual}{(ok ? "" : $" (expected {expected})")}");
    }

    public static async Task<int> RunAsync(string work)
    {
        var bulk = GeneratedBulk.Make(work, 5_000, 20_000, 200);
        BatchMeasure.Index(bulk);
        await using var host = await SpikeHost.StartAsync(work, bulk);
        var (user, client) = await host.UserAsync();
        var line = BatchMeasure.Line(bulk, 2);
        var card = bulk.Rows[2];
        CollectionCard Held(int copies, string? printing) => new(Guid.Empty, card.Oracle, printing, copies);
        string Batches(Guid c) => $"api/spike/collections/{c}/scan-batches";
        async Task<ScanBatchResult> File(Guid c, ScanBatchRequest r) =>
            (await (await client.PostJsonAsync(Batches(c), r).OkAsync()).Content.ReadFromJsonAsync<ScanBatchResult>())!;

        Console.WriteLine("-- today");
        var id = await host.CollectionAsync(user, "a", [Held(3, card.Id)]);
        await client.PostJsonAsync($"api/collections/{id}/import", new { lines = new[] { BatchMeasure.Import(line) } }).OkAsync();
        Say("import of 1 copy onto 3 held leaves", 1, (await host.CardsAsync(id)).Sum(c => c.Quantity));

        id = await host.CollectionAsync(user, "b", [Held(3, null)]);
        await client.PostJsonAsync($"api/collections/{id}/import", new { lines = new[] { BatchMeasure.Import(line) } }).OkAsync();
        Say("import onto a row without a printing leaves rows", 2, (await host.CardsAsync(id)).Length);

        id = await host.CollectionAsync(user, "c", []);
        for (var i = 0; i < 2; i++)
            await client.PostJsonAsync($"api/collections/{id}/cards", BatchMeasure.Single(line)).OkAsync();
        Say("single add sent twice after a lost answer leaves copies", 2, (await host.CardsAsync(id)).Sum(c => c.Quantity));

        id = await host.CollectionAsync(user, "d", []);
        var unknown = line with { LineId = Guid.NewGuid(), ScryfallId = Guid.NewGuid().ToString() };
        var refusedAll = await client.PostJsonAsync($"api/collections/{id}/import", new { lines = new[] { line, unknown }.Select(BatchMeasure.Import) });
        Say("import with one unknown printing answers", HttpStatusCode.BadRequest, refusedAll.StatusCode);
        Say("... and files rows", 0, (await host.CardsAsync(id)).Length);

        id = await host.CollectionAsync(user, "e", []);
        await client.PostJsonAsync($"api/collections/{id}/import", new { lines = new[] { BatchMeasure.Import(line with { Quantity = 3, Condition = "LP" }) } }).OkAsync();
        await client.PostJsonAsync($"api/collections/{id}/import", new { lines = new[] { BatchMeasure.Import(line with { Quantity = 4, Condition = "NM" }) } }).OkAsync();
        Say("3 LP copies, then an import that makes them 4 and says NM: all copies are", true, (await host.CardsAsync(id))[0].FinishMetadataJson.Contains("NM", StringComparison.Ordinal));

        Console.WriteLine("-- prototype");
        id = await host.CollectionAsync(user, "f", [Held(3, card.Id)]);
        var request = new ScanBatchRequest(Guid.NewGuid(), [line]);
        var first = await File(id, request);
        Say("batch of 1 copy onto 3 held leaves", 4, (await host.CardsAsync(id)).Sum(c => c.Quantity));
        Say("the same request again is a replay", true, (await File(id, request)).Replayed);
        Say("... and leaves copies", 4, (await host.CardsAsync(id)).Sum(c => c.Quantity));
        Say("the same id with other lines answers", HttpStatusCode.Conflict, (await client.PostJsonAsync(Batches(id), request with { Lines = [line with { Quantity = 2 }] })).StatusCode);
        Say("Undo answers", HttpStatusCode.NoContent, (await client.UndoAsync(first.UndoToken.ToString()!)).StatusCode);
        Say("... and leaves copies", 3, (await host.CardsAsync(id)).Sum(c => c.Quantity));
        await File(id, request);
        Say("a late repeat after Undo leaves copies", 3, (await host.CardsAsync(id)).Sum(c => c.Quantity));

        id = await host.CollectionAsync(user, "g", []);
        request = new ScanBatchRequest(Guid.NewGuid(), [line]);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostJsonAsync(Batches(id), request)));
        Say("the same request 8 times at once: answers that are 200", 8, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        Say("... and copies", 1, (await host.CardsAsync(id)).Sum(c => c.Quantity));

        answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.PostJsonAsync(Batches(id), request with { BatchId = Guid.NewGuid() })));
        Say("8 different batches at once: answers that are 200", 8, answers.Count(a => a.StatusCode == HttpStatusCode.OK));
        Say("... and copies", 9, (await host.CardsAsync(id)).Sum(c => c.Quantity));

        id = await host.CollectionAsync(user, "h", [Held(3, null)]);
        await File(id, new(Guid.NewGuid(), [line]));
        Say("batch onto a row without a printing leaves rows", 1, (await host.CardsAsync(id)).Length);

        id = await host.CollectionAsync(user, "i", []);
        var foilOnly = BatchMeasure.Line(bulk, 5) with { Finish = "nonfoil" };
        var mixed = await File(id, new(Guid.NewGuid(), [line, unknown, foilOnly]));
        Say("batch with an unknown printing and a wrong finish files copies", 1, mixed.Copies);
        Say("... and refuses", "unknownPrinting,finish", string.Join(',', mixed.Refused.Select(r => r.Reason)));

        id = await host.CollectionAsync(user, "j", []);
        await File(id, new(Guid.NewGuid(), [line with { Quantity = 3, Condition = "LP", Location = "Box A" }]));
        var other = await File(id, new(Guid.NewGuid(), [line with { Condition = "NM", Location = "Box B" }]));
        Say("3 LP in Box A, then 1 NM for Box B: details not written", "condition,location", string.Join(',', other.Kept.Select(k => k.Field)));
        Say("... and the row still says LP", true, (await host.CardsAsync(id))[0].FinishMetadataJson.Contains("LP", StringComparison.Ordinal));

        // Undo is all or nothing: one later edit of one card closes it for the whole batch.
        id = await host.CollectionAsync(user, "k", []);
        var two = await File(id, new(Guid.NewGuid(), [line, BatchMeasure.Line(bulk, 3)]));
        await File(id, new(Guid.NewGuid(), [line]));
        Say("Undo of a batch after one of its cards was added again answers", HttpStatusCode.Conflict, (await client.UndoAsync(two.UndoToken.ToString()!)).StatusCode);

        Console.WriteLine(_failed == 0 ? "all as expected" : $"{_failed} different");
        return _failed == 0 ? 0 : 1;
    }
}

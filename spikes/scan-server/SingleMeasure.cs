using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace ScanServerSpike;

/// <summary>
/// Today's way, one request a card, and why it is slow: the answer carries the whole collection's
/// summary, and the read behind it (CollectionService.GetCollectionAsync) also walks the rows of
/// every other user. Few adds each; 500 cards are the figure times 500.
/// </summary>
internal static class SingleMeasure
{
    private const int Runs = 11;

    public static async Task RunAsync(string work)
    {
        var bulk = GeneratedBulk.Make(work, 5_000, 20_000, 200);
        BatchMeasure.Index(bulk);
        await using var host = await SpikeHost.StartAsync(work, bulk);
        var (user, client) = await host.UserAsync();
        var small = await host.CollectionAsync(user, "small", BatchMeasure.Rows(bulk, 0, 1_000));
        var large = await host.CollectionAsync(user, "large", BatchMeasure.Rows(bulk, 0, 10_000));
        await client.PostJsonAsync($"api/collections/{small}/cards", BatchMeasure.Single(BatchMeasure.Line(bulk, 19_000))).OkAsync();

        Console.WriteLine("other users' rows | my rows | one add over HTTP | add + Undo alone | read today | read as two queries   (ms, median)");
        for (var others = 0; others <= 200_000; others += 100_000)
        {
            foreach (var (id, held) in new[] { (small, 1_000), (large, 10_000) })
            {
                List<double> whole = [], bare = [], today = [], direct = [];
                for (var i = 0; i < Runs; i++)
                {
                    var at = 10_001 + others / 50 + held / 10 + i * 2;
                    whole.Add(await Spike.MsAsync(() => client.PostJsonAsync($"api/collections/{id}/cards", BatchMeasure.Single(BatchMeasure.Line(bulk, at))).OkAsync()));
                    using var scope = host.Services.CreateScope();
                    var line = BatchMeasure.Line(bulk, at + 1);
                    bare.Add(await Spike.MsAsync(() => scope.ServiceProvider.GetRequiredService<UndoableCollectionChanges>().AddAsync(id, user,
                        new(BatchMeasure.Oracle[line.ScryfallId], line.ScryfallId, line.Finish == "nonfoil" ? 1 : 0, line.Finish == "foil" ? 1 : 0), default)));
                    today.Add(await Spike.MsAsync(() => host.WithDbAsync(db => db.Collections.AsNoTracking().Include(c => c.Cards).FirstAsync(c => c.Id == id && c.UserId == user))));
                    direct.Add(await Spike.MsAsync(() => host.WithDbAsync(async db =>
                    {
                        await db.Collections.AsNoTracking().FirstAsync(c => c.Id == id && c.UserId == user);
                        return await db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == id).ToListAsync();
                    })));
                }
                Console.WriteLine($"{others,17:N0} | {held,7:N0} | {Spike.Median(whole),17:0} | {Spike.Median(bare),16:0.0} | {Spike.Median(today),10:0} | {Spike.Median(direct),10:0}");
            }
            if (others == 200_000)
                break;
            var (other, _) = await host.UserAsync();
            for (var n = 0; n < 10; n++)
                await host.CollectionAsync(other, "theirs", BatchMeasure.Rows(bulk, 0, 10_000));
        }
    }
}

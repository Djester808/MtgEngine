using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>Tags of a finish both rows own join when copies merge (#992).</summary>
public sealed partial class DeckCardEditTests
{
    private const string TooManyFoilTags = "Lightning Bolt would have more than 20 foil tags. Remove some first.";

    private static string[] Numbered(int count) => [.. Enumerable.Range(1, count).Select(i => $"t{i:00}")];

    private Task SeedFinishAsync(Guid row, string finish, string[] tags, string? condition = null,
        decimal? price = null, int year = 2024) => _api.WithDbAsync(async db =>
        {
            var card = await db.CollectionCards.SingleAsync(c => c.Id == row);
            CollectionFinishData.Write(card, finish, new(condition, price, price is null ? null : "USD", tags,
                new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), price));
            return await db.SaveChangesAsync();
        });

    private async Task<string[]> TagsAsync(Guid row, string finish) => (await StoredFinishAsync(row, finish)).Tags ?? [];

    private async Task<CollectionFinishMetadata> StoredFinishAsync(Guid row, string finish) =>
        await _api.WithDbAsync(async db =>
            CollectionFinishData.All(await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == row))[finish]);

    private sealed record Merge(string Destination, Guid Source, Guid Target, Func<Task<HttpResponseMessage>> Send);

    /// <summary>A source row with a normal and a foil copy, and a target row that owns the foil only.</summary>
    private async Task<Merge> MergeAsync(string route)
    {
        if (route is "boardEdit" or "boardBulk")
        {
            var deck = await DeckAsync();
            var other = Id(await AddAsync(deck, printing: Second));
            var from = Id(await AddAsync(deck, 1, 1, printing: AllFinishesA));
            var into = Id(await AddAsync(deck, 0, 1, board: "side", printing: AllFinishesA));
            return new(deck, from, into, () => route == "boardBulk"
                ? _http.PostAsJsonAsync($"{deck}/cards/bulk", new { action = "move", board = "side", cardIds = new[] { other, from } })
                : _http.PutAsJsonAsync($"{deck}/cards/{from}",
                    new { board = "side", seen = Seen(1, 1), quantity = 1, quantityFoil = 1 }));
        }

        var binder = await BinderAsync();
        var targetId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/collections", new { name = "Target" })));
        var target = route == "printing" ? binder : $"/api/collections/{targetId}";
        if (route == "intoDeck")
        {
            targetId = Id(await JsonAsync(await _http.PostAsJsonAsync("/api/decks", new { name = "Deck", format = "commander" })));
            target = $"/api/decks/{targetId}";
        }

        // Another card goes first, so a refusal has to undo work already staged.
        var first = Id(await AddAsync(binder, printing: Second));
        var source = Id(await AddAsync(binder, 1, 1, printing: AllFinishesA));
        var held = Id(await AddAsync(target, 0, 1, printing: route == "printing" ? AllFinishesB : AllFinishesA));
        return new(target, source, held, () => route switch
        {
            "printing" => _http.PutAsJsonAsync($"{binder}/cards/{source}",
                new { quantity = 1, quantityFoil = 1, scryfallId = AllFinishesB }),
            "merge" => _http.PostAsJsonAsync($"{target}/merge", new { sourceCollectionId = Guid.Parse(binder.Split('/')[^1]) }),
            "bulk" => _http.PostAsJsonAsync($"{binder}/cards/move",
                new { targetCollectionId = targetId, cardIds = new[] { first, source } }),
            _ => _http.PostAsJsonAsync($"{binder}/cards/{source}/move", new { targetCollectionId = targetId }),
        });
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bulk")]
    [InlineData("merge")]
    [InlineData("intoDeck")]
    [InlineData("printing")]
    [InlineData("boardEdit")]
    [InlineData("boardBulk")]
    public async Task Merged_copies_join_their_tags_per_finish_and_the_target_keeps_the_rest(string route)
    {
        var merge = await MergeAsync(route);
        await SeedFinishAsync(merge.Source, "nonfoil", ["loan"], "MP", 4m, 2021);
        await SeedFinishAsync(merge.Source, "foil", ["Trade", "  signed ", " keep  ", " "], "LP", 9m, 2020);
        await SeedFinishAsync(merge.Target, "foil", ["trade", "keep"], "NM", 2m, 2025);

        (await merge.Send()).EnsureSuccessStatusCode();

        var foil = await StoredFinishAsync(merge.Target, "foil");
        Assert.Equal(["keep", "signed", "trade"], foil.Tags!);
        Assert.Equal(("NM", 2m, "USD", 2025, 2m), (foil.Condition, foil.PurchasePrice, foil.Currency, foil.AddedAt!.Value.Year, foil.PriceAtAdd));
        // The target had no normal copy, so that finish arrives as it was.
        var normal = await StoredFinishAsync(merge.Target, "nonfoil");
        Assert.Equal(["loan"], normal.Tags!);
        Assert.Equal(("MP", 4m, 2021), (normal.Condition, normal.PurchasePrice, normal.AddedAt!.Value.Year));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bulk")]
    [InlineData("merge")]
    [InlineData("intoDeck")]
    [InlineData("printing")]
    [InlineData("boardEdit")]
    [InlineData("boardBulk")]
    public async Task A_join_of_21_tags_is_refused_and_writes_nothing(string route)
    {
        var merge = await MergeAsync(route);
        await SeedFinishAsync(merge.Source, "foil", ["T01", "extra"]);
        await SeedFinishAsync(merge.Target, "foil", Numbered(20));

        await AssertRefusedAsync(merge.Send, TooManyFoilTags);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("merge")]
    [InlineData("boardBulk")]
    public async Task A_join_of_exactly_20_tags_is_saved(string route)
    {
        var merge = await MergeAsync(route);
        await SeedFinishAsync(merge.Source, "foil", ["T01", "extra"]);
        await SeedFinishAsync(merge.Target, "foil", Numbered(19));

        (await merge.Send()).EnsureSuccessStatusCode();

        string[] expected = ["extra", .. Numbered(19)];
        Assert.Equal(expected, await TagsAsync(merge.Target, "foil"));
    }

    [Theory]
    [InlineData("nonfoil", 1, 0)]
    [InlineData("etched", 0, 1)]
    public async Task The_refusal_names_the_finish_that_is_full(string finish, int normal, int etched)
    {
        var (source, target) = await TwoBindersAsync();
        var from = Id(await AddAsync(source, normal, 0, etched, printing: AllFinishesA));
        var into = Id(await AddAsync(target, normal, 0, etched, printing: AllFinishesA));
        await SeedFinishAsync(from, finish, ["extra"]);
        await SeedFinishAsync(into, finish, Numbered(20));

        await AssertRefusedAsync(
            () => _http.PostAsJsonAsync($"{source}/cards/{from}/move", new { targetCollectionId = Guid.Parse(target.Split('/')[^1]) }),
            $"Lightning Bolt would have more than 20 {finish} tags. Remove some first.");
    }

    [Fact]
    public async Task A_finish_that_does_not_move_keeps_its_details_on_both_sides()
    {
        var (source, target) = await TwoBindersAsync();
        var from = Id(await AddAsync(source, 2, 3, 1, printing: AllFinishesA));
        var into = Id(await AddAsync(target, 1, 1, printing: AllFinishesA));
        await SeedFinishAsync(from, "nonfoil", ["from normal"], "MP", 4m);
        await SeedFinishAsync(from, "foil", ["from foil"], "LP", 9m);
        await SeedFinishAsync(from, "etched", ["from etched"], "HP", 6m);
        await SeedFinishAsync(into, "nonfoil", ["into normal"], "NM", 2m);
        await SeedFinishAsync(into, "foil", ["into foil"], "DMG", 1m);

        (await _http.PostAsJsonAsync($"{source}/cards/{from}/move",
            new { targetCollectionId = Guid.Parse(target.Split('/')[^1]), quantity = 0, quantityFoil = 1, quantityEtched = 0 }))
            .EnsureSuccessStatusCode();

        await AssertFinishAsync(from, "nonfoil", "from normal", "MP", 4m);
        await AssertFinishAsync(from, "foil", "from foil", "LP", 9m);
        await AssertFinishAsync(from, "etched", "from etched", "HP", 6m);
        await AssertFinishAsync(into, "nonfoil", "into normal", "NM", 2m);
        Assert.Equal(["from foil", "into foil"], await TagsAsync(into, "foil"));
        Assert.DoesNotContain("etched", await _api.WithDbAsync(async db =>
            CollectionFinishData.All(await db.CollectionCards.AsNoTracking().SingleAsync(c => c.Id == into)).Keys.ToArray()));
    }

    private async Task AssertFinishAsync(Guid row, string finish, string tag, string condition, decimal price)
    {
        var stored = await StoredFinishAsync(row, finish);
        Assert.Equal([tag], stored.Tags!);
        Assert.Equal((condition, price), (stored.Condition, stored.PurchasePrice));
    }

    // The language cleanup can leave more than 20: only a join that adds tags is checked.
    [Theory]
    [InlineData(0, 22, 22)]
    [InlineData(22, 5, 22)]
    [InlineData(1, 22, null)]
    [InlineData(22, 23, null)]
    public async Task A_list_already_past_20_is_refused_only_when_the_join_adds_to_it(int held, int moved, int? saved)
    {
        var merge = await MergeAsync("single");
        await SeedFinishAsync(merge.Source, "foil", Numbered(moved));
        await SeedFinishAsync(merge.Target, "foil", Numbered(held));

        if (saved is null)
        {
            await AssertRefusedAsync(merge.Send, TooManyFoilTags);
            return;
        }

        (await merge.Send()).EnsureSuccessStatusCode();
        Assert.Equal(Numbered(saved.Value), await TagsAsync(merge.Target, "foil"));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("merge")]
    public async Task Undo_brings_the_tags_from_before_the_merge_back(string route)
    {
        var merge = await MergeAsync(route);
        await SeedFinishAsync(merge.Source, "foil", ["source"]);
        await SeedFinishAsync(merge.Target, "foil", ["target"]);
        var response = await merge.Send();
        response.EnsureSuccessStatusCode();
        Assert.Equal(["source", "target"], await TagsAsync(merge.Target, "foil"));

        var undone = await _http.PostAsync("/api/collections/undo/" + Assert.Single(response.Headers.GetValues("X-Compleat-Undo")), null);

        Assert.Equal(HttpStatusCode.NoContent, undone.StatusCode);
        Assert.Equal(["target"], await TagsAsync(merge.Target, "foil"));
        Assert.Equal(["source"], await TagsAsync(merge.Source, "foil"));
    }

    /// <summary>Saves the rival row between the add finding no row and inserting its own.</summary>
    private sealed class RivalAdd : SaveChangesInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var mine = eventData.Context!.ChangeTracker.Entries<CollectionCard>().SingleOrDefault(e => e.State == EntityState.Added)?.Entity;
            if (mine is not null && !Ran)
            {
                Ran = true;
                var options = new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(eventData.Context.Database.GetDbConnection()).Options;
                await using var rival = new MtgEngineDbContext(options);
                await rival.Database.UseTransactionAsync(eventData.Context.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken);
                rival.CollectionCards.Add(new CollectionCard(mine.CollectionId, mine.OracleId, mine.ScryfallId, 1, 0, "winner"));
                await rival.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task An_add_that_loses_the_insert_race_joins_its_note_to_the_winner()
    {
        var binder = await BinderAsync();
        var race = new RivalAdd();
        using var host = _host.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.ConfigureDbContext<MtgEngineDbContext>(o => o.AddInterceptors(race))));
        using var http = Client(host);
        http.DefaultRequestHeaders.Authorization = _http.DefaultRequestHeaders.Authorization;

        var response = await http.PostAsJsonAsync($"{binder}/cards",
            new { oracleId = Bolt, scryfallId = First, quantity = 1, notes = "loser" });

        response.EnsureSuccessStatusCode();
        Assert.True(race.Ran);
        var row = Assert.Single(await StoredRowsAsync(binder));
        Assert.Equal((2, "winner\nloser"), (row.Quantity, row.Notes));
    }
}

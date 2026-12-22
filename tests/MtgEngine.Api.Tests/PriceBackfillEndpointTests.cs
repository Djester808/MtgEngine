using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;
using static MtgEngine.Api.Tests.PriceBackfillBench;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The backfill inside the app as Program builds it (#765): what the card window's Prices chart and
/// the Value over time chart read before and after a pass.
/// </summary>
public sealed class PriceBackfillEndpointTests : IDisposable
{
    private const string Printing = "11111111-aaaa-4aaa-8aaa-111111111111";
    private static readonly DateTime Now = DateTime.UtcNow.Date;

    private readonly string _folder = Directory.CreateTempSubdirectory("price-backfill-api-").FullName;
    private readonly ApiFactory _api;
    private readonly Mtgjson _site = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public PriceBackfillEndpointTests()
    {
        _api = new ApiFactory(("PriceBackfill:Directory", _folder));
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(new Catalogue());
            services.AddHttpClient<MtgjsonFiles>().ConfigurePrimaryHttpMessageHandler(() => _site);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<string> SignInAsync(string username)
    {
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task BothChartsFillWithPastDaysAndOnlyTheOwnerSeesTheValue()
    {
        var owner = await _api.AddUserAsync("Owner");
        await _api.AddUserAsync("Stranger");
        var binder = new Collection(owner.Id.ToString(), "Binder") { CreatedAt = Now.AddDays(-4), UpdatedAt = Now.AddDays(-2) };
        await _api.WithDbAsync(db =>
        {
            db.AddRange(binder,
                new CollectionCard(binder.Id, "oracle", Printing, 3) { AddedAt = Now.AddDays(-4) },
                Added(1, Now.AddDays(-4)), Added(2, Now.AddDays(-2)),
                // Values wait for the daily recorder to have run today.
                new CardPriceSnapshot { ScryfallId = "other", CapturedAt = Now, Usd = 1m });
            return db.SaveChangesAsync();
            CollectionCardEvent Added(int copies, DateTime at) => new()
            {
                UserId = binder.UserId,
                CollectionId = binder.Id,
                OracleId = "oracle",
                ScryfallId = Printing,
                QuantityDelta = copies,
                CreatedAt = at,
            };
        });
        _site.ServeIds(("card", Printing));
        _site.ServePrices(Now, ("card", Card(usd: Flat(1.25m, Now))));
        var token = await SignInAsync("Owner");
        var pricePath = $"/api/cards/printings/{Printing}/price-history?days=365";
        var valuePath = $"/api/collections/{binder.Id}/value-history?days=365";
        async Task<JsonElement[]> PointsAsync(string path)
        {
            var response = await _http.SendAsync(ApiFactory.Get(path, token));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement[]>())!;
        }
        Assert.Empty(await PointsAsync(pricePath));
        Assert.Empty(await PointsAsync(valuePath));

        using (var worker = ActivatorUtilities.CreateInstance<PriceBackfillWorker>(_host.Services))
            await worker.BackfillAsync(default);

        var prices = await PointsAsync(pricePath);
        Assert.Equal(90, prices.Length);
        Assert.All(prices, p => Assert.Equal(1.25m, p.GetProperty("usd").GetDecimal()));
        var values = await PointsAsync(valuePath);
        Assert.Equal([1.25m, 1.25m, 3.75m, 3.75m], values.Select(v => v.GetProperty("valueUsd").GetDecimal()));
        Assert.Equal(Now.AddDays(-4), values[0].GetProperty("date").GetDateTime().Date);

        var stranger = await _http.SendAsync(ApiFactory.Get(valuePath, await SignInAsync("Stranger")));
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
    }

    /// <summary>Every row from before the column was recorded from Scryfall, and says so.</summary>
    [Fact]
    public async Task TheMigrationKeepsEveryRecordedPriceAndMarksItAsScryfalls()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261215201938_StorageLocations");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO CardPriceSnapshots (Id, ScryfallId, CapturedAt, Usd)
            VALUES ('11111111-1111-1111-1111-111111111111', 'printing', '2026-12-01 00:00:00', '1.25')
            """);

        await migrator.MigrateAsync();

        var row = await db.CardPriceSnapshots.AsNoTracking().SingleAsync();
        Assert.Equal((1.25m, PriceSource.Scryfall, new DateTime(2026, 12, 1)), (row.Usd, row.Source, row.CapturedAt));
    }
}

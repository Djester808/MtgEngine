using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>A writer already owns the WAL write lock when each read starts (#895).</summary>
public sealed class CollectionReadSnapshotTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"collection-read-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_file};Default Timeout=1;Pooling=False";

    public void Dispose()
    {
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
    }

    // Commit just before the next SELECT, when even an unprotected first reader has closed.
    private sealed class CommitAfter(string table) : DbCommandInterceptor
    {
        public IDbContextTransaction? Write { get; set; }
        private bool _read;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Write is { } write)
            {
                if (_read)
                {
                    await write.CommitAsync(cancellationToken);
                    Write = null;
                }
                else
                    _read = command.CommandText.Contains($"FROM \"{table}\"", StringComparison.Ordinal);
            }
            if (command.CommandText.Contains("FROM \"CardPriceSnapshots\"", StringComparison.Ordinal))
                Assert.Null(command.Transaction);
            return result;
        }
    }

    private sealed class Catalogue(MtgEngineDbContext db) : StubScryfallService
    {
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId)
        {
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Equal(System.Data.ConnectionState.Closed, db.Database.GetDbConnection().State);
            Assert.Equal("printing", scryfallId);
            return Task.FromResult<CardDefinition?>(new CardDefinition { OracleId = "oracle", Name = "Sol Ring" });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_answers_during_a_write_and_keeps_the_rows_that_were_visible_to_the_owner(bool limits)
    {
        var commit = new CommitAfter(limits ? "Collections" : "CollectionCards");
        using var api = new ApiFactory();
        using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(ConnectionString).AddInterceptors(commit));
            services.RemoveAll<ICardLookup>();
            services.AddScoped<ICardLookup, Catalogue>();
        }));
        using var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        await using var writer = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(ConnectionString).Options);
        await writer.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        var user = new User { Username = "owner", Email = "owner@example.test", PasswordHash = PasswordHasher.Hash(ApiFactory.Password) };
        var binder = new Collection(user.Id.ToString(), "Binder");
        var shelf = new StorageLocation { UserId = binder.UserId, Name = "Top shelf" };
        var card = new CollectionCard(binder.Id, "oracle", "printing", quantity: 2) { StorageLocationId = shelf.Id };
        writer.AddRange(user, binder, shelf, card);
        await writer.SaveChangesAsync();
        using var login = await http.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await using var write = await writer.Database.BeginTransactionAsync();
        if (limits)
            binder.DeletedAt = DateTime.UtcNow;
        else
        {
            card.Quantity = 7;
            shelf.Name = "Bottom shelf";
        }
        await writer.SaveChangesAsync();
        var path = $"/api/collections/{binder.Id}/export" + (limits ? "/limits" : "?format=text");
        using var held = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, held.StatusCode);

        commit.Write = write;
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(commit.Write);
        if (limits)
        {
            // A torn read sees the owner before deletion and an empty binder afterwards.
            var result = await response.Content.ReadFromJsonAsync<CollectionExportLimitsDto>();
            Assert.NotNull(result);
            Assert.Equal(["Storage locations on 2 cards will not be included."], result.Presets.Single(p => p.Format == "manabox").Warnings);
        }
        else
        {
            var line = Assert.Single((await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.StartsWith("2 Sol Ring | scryfallId=printing |", line);
            Assert.EndsWith(" | location=Top shelf", line.TrimEnd());
        }
    }

    [Fact]
    public async Task Value_backfill_reads_during_a_write_without_losing_a_day_to_a_newer_event()
    {
        await using var writer = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(ConnectionString).Options);
        await writer.Database.EnsureCreatedAsync();
        await writer.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        var first = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var second = first.AddDays(1);
        var binder = new Collection("owner", "Binder") { CreatedAt = first, UpdatedAt = first };
        var card = new CollectionCard(binder.Id, "oracle", "printing", quantity: 2) { AddedAt = first };
        CollectionCardEvent Change(DateTime at, int delta, CollectionCardEventType type) => new()
        {
            CollectionId = binder.Id,
            UserId = binder.UserId,
            OracleId = card.OracleId,
            ScryfallId = card.ScryfallId,
            CreatedAt = at,
            EventType = type,
            QuantityDelta = delta,
            QuantityAfter = card.Quantity,
        };
        writer.AddRange(binder, card, Change(first, 2, CollectionCardEventType.Added),
            new CardPriceSnapshot { ScryfallId = "printing", CapturedAt = first, Usd = 3m },
            new CardPriceSnapshot { ScryfallId = "printing", CapturedAt = second, Usd = 4m });
        await writer.SaveChangesAsync();

        await using var write = await writer.Database.BeginTransactionAsync();
        card.Quantity += 5;
        binder.UpdatedAt = second;
        writer.Add(Change(second, 5, CollectionCardEventType.QuantityChanged));
        await writer.SaveChangesAsync();

        // Seven copies in the events against two in the rows would make replay discard day one.
        var commit = new CommitAfter("CollectionCards") { Write = write };
        await using var reader = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite(ConnectionString).AddInterceptors(commit).Options);
        var backfill = new CollectionValueBackfill(reader, new Catalogue(reader), NullLogger<CollectionValueBackfill>.Instance);
        Assert.Equal(2, await backfill.FillAsync([first, second], default));
        Assert.Null(commit.Write);
        var values = await writer.CollectionValueSnapshots.OrderBy(s => s.CapturedAt).ToListAsync();
        Assert.Equal([(first, 2, 6m), (second, 2, 8m)], values.Select(s => (s.CapturedAt, s.PricedCopies, s.ValueUsd)));
    }
}

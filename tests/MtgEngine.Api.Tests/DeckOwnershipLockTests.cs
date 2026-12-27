using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>A file database in WAL mode, because only that shows what a read waits for (#861).</summary>
public sealed class DeckOwnershipLockTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"ownership-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
    }

    [Fact]
    public async Task Ownership_is_answered_while_another_connection_holds_an_open_write()
    {
        var connectionString = $"Data Source={_file};Default Timeout=1;Pooling=False";
        using var api = new ApiFactory();
        using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(connectionString));
        }));
        using var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });

        var user = new User { Username = "owner", Email = "owner@example.test", PasswordHash = PasswordHasher.Hash(ApiFactory.Password) };
        var deck = new Collection(user.Id.ToString(), "Burn", isDeck: true);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
            db.AddRange(user, deck);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }

        using var login = await http.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = ApiFactory.Password });
        var token = (await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await using var writer = new SqliteConnection(connectionString);
        await writer.OpenAsync();
        await using var write = writer.BeginTransaction();
        await using (var update = writer.CreateCommand())
        {
            update.Transaction = write;
            update.CommandText = "UPDATE Collections SET Name = Name";
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        using var response = await http.GetAsync($"/api/decks/{deck.Id}/ownership");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace ScanServerSpike;

/// <summary>
/// The real API over a fresh SQLite file and the generated card data, plus the prototype endpoint.
/// No workers, no network, no model. Rate limits are raised so that a run measures work, not waiting.
/// </summary>
internal sealed class SpikeHost(string database, string bulkFolder) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Jwt:Secret", new string('k', 64));
        builder.UseSetting("Anthropic:ApiKey", "not-a-key");
        builder.UseSetting("BulkData:Directory", bulkFolder);
        builder.UseSetting("RateLimiting:Global:PermitLimit", "1000000");
        builder.UseSetting("RateLimiting:Import:PermitLimit", "1000000");
        builder.ConfigureLogging(l => l.ClearProviders());
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={database}"));
            services.AddScoped<ScanBatchPrototype>();
            services.AddControllers().AddApplicationPart(typeof(SpikeHost).Assembly);
            services.ConfigureAll<HttpClientFactoryOptions>(o =>
                o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new NoNetwork()));
        });
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static async Task<SpikeHost> StartAsync(string work, GeneratedBulk bulk)
    {
        var database = Path.Combine(work, $"spike-{Guid.NewGuid():N}.db");
        var host = new SpikeHost(database, bulk.Folder);
        await host.Services.GetRequiredService<BulkDataService>().RefreshAsync();
        await host.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(ScanBatchPrototype.CreateReceipts));
        return host;
    }

    public async Task<T> WithDbAsync<T>(Func<MtgEngineDbContext, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>());
    }

    /// <summary>A new user and a signed-in client.</summary>
    public async Task<(string UserId, HttpClient Client)> UserAsync()
    {
        var name = "u" + Guid.NewGuid().ToString("N")[..12];
        var user = new User { Username = name, Email = $"{name}@example.test", EmailVerifiedAt = DateTime.UtcNow, PasswordHash = "none" };
        var family = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            db.Users.Add(user);
            db.AccountSessions.Add(new AccountSession { FamilyId = family, RefreshHash = family.ToString("N"), UserId = user.Id, ExpiresAt = DateTime.UtcNow.AddDays(1) });
            return await db.SaveChangesAsync();
        });
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.Timeout = TimeSpan.FromMinutes(10);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            Services.GetRequiredService<TokenService>().Generate(user, family));
        return (user.Id.ToString(), client);
    }

    public async Task<Guid> CollectionAsync(string userId, string name, IEnumerable<CollectionCard> cards, bool isDeck = false, string kind = CollectionKinds.Collection)
    {
        var collection = new Collection(userId, name, isDeck: isDeck) { Kind = kind };
        await WithDbAsync(async db =>
        {
            db.Collections.Add(collection);
            foreach (var card in cards)
            {
                card.CollectionId = collection.Id;
                db.CollectionCards.Add(card);
            }
            return await db.SaveChangesAsync();
        });
        return collection.Id;
    }

    public Task<CollectionCard[]> CardsAsync(Guid collection) =>
        WithDbAsync(db => db.CollectionCards.AsNoTracking().Where(c => c.CollectionId == collection).ToArrayAsync());
}

internal static class Http
{
    public static async Task<HttpResponseMessage> OkAsync(this Task<HttpResponseMessage> sent)
    {
        var response = await sent;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    public static string? Undo(this HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Compleat-Undo", out var values) ? values.First() : null;

    public static Task<HttpResponseMessage> UndoAsync(this HttpClient client, string token) =>
        client.PostAsync($"api/collections/undo/{token}", null);

    public static async Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string path, object body) =>
        await client.PostAsJsonAsync(path, body);
}

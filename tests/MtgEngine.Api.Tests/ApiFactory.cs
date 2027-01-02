using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using MtgEngine.Api.Data;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The real pipeline — authentication, authorization, rate limiting, cookies — over an
/// in-memory database, for the claims that only the pipeline can prove: which cookies a
/// response sets and which tokens an endpoint turns away.
/// </summary>
/// <remarks>
/// Background workers are removed (they download card data) and the database is a private
/// in-memory SQLite connection, so a run never touches <c>mtgengine.db</c>. The Anthropic
/// client is a stand-in and outbound HTTP is refused, so a run never leaves the machine.
/// </remarks>
internal sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Password = "ValidPassword!123";

    // Freeze only mutation offers. Authentication and other services keep their normal clocks.
    public ManualClock UndoClock { get; } = new();

    /// <summary>The one background service to leave running, when the claim is about it.</summary>
    public Type? KeptWorker { get; init; }

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly (string Key, string Value)[] _settings;

    /// <param name="settings">Configuration overrides for this host, e.g. a low rate limit.</param>
    public ApiFactory(params (string Key, string Value)[] settings)
    {
        _settings = settings;
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Jwt:Secret", new string('k', 64));
        builder.UseSetting("Anthropic:ApiKey", "sk-ant-test-not-a-real-key");
        foreach (var (key, value) in _settings)
            builder.UseSetting(key, value);
        builder.ConfigureTestServices(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType != KeptWorker).ToArray())
                services.Remove(worker);
            services.Replace(ServiceDescriptor.Scoped(sp =>
                ActivatorUtilities.CreateInstance<CollectionMutationUndoService>(sp, UndoClock)));
            services.RemoveAll<DbContextOptions<MtgEngineDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<MtgEngineDbContext>>();
            services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(_connection));
            // No test reaches a real model: an AI call answers ReachedService's fixed 404.
            services.RemoveAll<IAnthropicClient>();
            services.AddSingleton(_ => AiRequestLimitsEndpointTests.ReachedService.Create<IAnthropicClient>());
            // Nor any other host: every named HttpClient (Scryfall, EDHREC) is
            // refused before it opens a socket. A test that fakes a site sets its own handler
            // afterwards, which wins.
            services.ConfigureAll<HttpClientFactoryOptions>(o =>
                o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new NoNetwork()));
        });
    }

    /// <summary>The primary handler of every HttpClient a test host builds.</summary>
    internal sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new NetworkRefusedException(request.RequestUri);
    }

    internal sealed class NetworkRefusedException(Uri? uri)
        : InvalidOperationException($"A test host tried to reach {uri}; fake the site in the test instead.");

    public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    public async Task<User> AddUserAsync(string username, bool verified = true)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        var user = new User
        {
            Username = username.ToLowerInvariant(),
            Email = $"{username.ToLowerInvariant()}@example.test",
            EmailVerifiedAt = verified ? DateTime.UtcNow : null,
            PasswordHash = PasswordHasher.Hash(Password),
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task<T> WithDbAsync<T>(Func<MtgEngineDbContext, Task<T>> read)
    {
        using var scope = Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>());
    }

    public static HttpRequestMessage Post(string path, object body, string? bearer = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return request;
    }

    public static HttpRequestMessage Get(string path, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    /// <summary>The <c>name=value</c> part of the refresh cookie a response set, or null.</summary>
    public static string? RefreshCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';')[0]).FirstOrDefault(v => v.StartsWith("compleat_refresh=", StringComparison.Ordinal))
            : null;

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _connection.Dispose();
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Services;
using static MtgEngine.Api.Tests.AiFakes;

namespace MtgEngine.Api.Tests;

/// <summary>
/// With Anthropic:Enabled=false no request leaves for the provider, whichever route asks (#228).
/// The host keeps the client Program chose; only the provider's socket is replaced.
/// </summary>
public sealed class AnthropicSwitchTests : IDisposable
{
    private const string CommanderId = "00000000-0000-4000-8000-000000000999";
    private const string CardId = "00000000-0000-4000-8000-000000000000";
    private const string SwitchedOff = "The service is not fully configured. Please contact the administrator.";

    private readonly List<IDisposable> _hosts = [];

    public void Dispose() => _hosts.ForEach(h => h.Dispose());

    /// <summary>Counts what reaches the provider and answers each request with its own failure.</summary>
    private sealed class Provider : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private (WebApplicationFactory<Program> Host, ApiFactory Api, Provider Provider) Start(params (string Key, string Value)[] settings)
    {
        var provider = new Provider();
        var api = new ApiFactory(settings) { KeepAnthropicClient = true };
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            var pool = new ScoringBatchEndpointTests.Pool(new Dictionary<int, string>());
            services.RemoveAll<IScryfallService>();
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<IScryfallService>(pool);
            services.AddSingleton<ICardLookup>(pool);
            services.RemoveAll<IEdhrecPoolService>();
            services.AddSingleton<IEdhrecPoolService, NoEdhrec>();
            services.AddHttpClient("AnthropicApi").ConfigurePrimaryHttpMessageHandler(() => provider);
        }));
        _hosts.AddRange([host, api]);
        return (host, api, provider);
    }

    /// <summary>Signs in, makes an empty deck and sends one request as its owner.</summary>
    private static async Task<HttpResponseMessage> AskAsync(WebApplicationFactory<Program> host, ApiFactory api, string path, object? body)
    {
        var http = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await api.AddUserAsync("Jace");
        var login = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "jace", password = ApiFactory.Password }));
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var created = await http.SendAsync(ApiFactory.Post(
            "/api/decks", new { name = "Deck", format = "commander", commanderOracleId = CommanderId }, token));
        var deck = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        path = path.Replace("{deck}", deck.ToString(), StringComparison.Ordinal);
        return await http.SendAsync(body is null ? ApiFactory.Get(path, token) : ApiFactory.Post(path, body, token));
    }

    public static TheoryData<string, object?> AiRoutes() => new()
    {
        { "/api/vision/identify-card", new { imageBase64 = TestImages.ScanFrame } },
        { "/api/decks/synergy/batch", new { commanderOracleId = CommanderId, cardOracleIds = new[] { CardId } } },
        { "/api/decks/suggestions", new { commanderOracleId = CommanderId } },
        { "/api/decks/synergy", new { commanderOracleId = CommanderId, cardOracleId = CardId } },
        { "/api/decks/mana-tune", new { format = "commander", deckCardNames = new[] { "card00" }, activeColors = new[] { "G" } } },
        { "/api/decks/{deck}/ai-build/plan", new { commanderOracleId = CommanderId, bracket = 3, priceRange = "any" } },
        { $"/api/cards/candidates?commanderOracleId={CommanderId}&rank=synergy", null },
    };

    [Theory]
    [MemberData(nameof(AiRoutes))]
    public async Task An_ai_route_is_a_503_and_asks_the_provider_nothing_when_switched_off(string path, object? body)
    {
        // The same request with the AI on, or a route that never asks would pass.
        var on = Start(("Anthropic:Enabled", "true"));
        await AskAsync(on.Host, on.Api, path, body);
        Assert.NotEqual(0, on.Provider.Requests);

        var off = Start(("Anthropic:Enabled", "false"));
        var response = await AskAsync(off.Host, off.Api, path, body);

        Assert.Equal(0, off.Provider.Requests);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Service unavailable", problem.GetProperty("title").GetString());
        Assert.Equal(SwitchedOff, problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_streamed_ai_route_ends_in_a_503_event_when_switched_off()
    {
        const string path = "/api/decks/suggestions/stream";
        var body = new { commanderOracleId = CommanderId };

        // With the AI on the same stream asks the provider and does not end in this error.
        var on = Start(("Anthropic:Enabled", "true"));
        var asked = await (await AskAsync(on.Host, on.Api, path, body)).Content.ReadAsStringAsync();
        Assert.NotEqual(0, on.Provider.Requests);
        Assert.DoesNotContain(SwitchedOff, asked, StringComparison.Ordinal);

        var off = Start(("Anthropic:Enabled", "false"));
        var response = await AskAsync(off.Host, off.Api, path, body);

        var events = await response.Content.ReadAsStringAsync();
        Assert.Equal(0, off.Provider.Requests);
        Assert.Contains("event: error", events, StringComparison.Ordinal);
        Assert.Contains("\"status\":503", events, StringComparison.Ordinal);
        Assert.Contains(SwitchedOff, events, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_call_says_which_setting_and_which_call(bool streamed)
    {
        var (host, _, provider) = Start(("Anthropic:Enabled", "false"));
        var client = host.Services.GetRequiredService<IAnthropicClient>();
        var request = new AnthropicRequest("model", 1, []) { Operation = "vision" };

        var refused = await Assert.ThrowsAsync<ConfigurationException>(
            () => streamed ? client.StreamTextAsync(request, CancellationToken.None) : client.SendAsync(request));

        Assert.Equal("The AI is switched off for this run (Anthropic:Enabled is false); 'vision' was not sent.", refused.Message);
        Assert.Equal(0, provider.Requests);
    }

    [Fact]
    public void Only_a_run_with_the_ai_on_needs_a_key()
    {
        // Blank counts as absent, which is on.
        foreach (var on in new[] { "true", " " })
        {
            var refused = Assert.ThrowsAny<Exception>(() => Start(("Anthropic:ApiKey", ""), ("Anthropic:Enabled", on)).Host.CreateClient());
            Assert.Contains("Anthropic:ApiKey is not configured", refused.GetBaseException().Message, StringComparison.Ordinal);
        }

        Start(("Anthropic:ApiKey", ""), ("Anthropic:Enabled", "False")).Host.CreateClient().Dispose();
    }

    [Theory]
    [InlineData("off")]
    [InlineData("0")]
    public void A_value_that_is_neither_true_nor_false_stops_the_app(string value)
    {
        var refused = Assert.ThrowsAny<Exception>(() => Start(("Anthropic:Enabled", value)).Host.CreateClient());

        Assert.Equal("Anthropic:Enabled must be true or false.", refused.GetBaseException().Message);
    }

    /// <summary>
    /// What the profile in launchSettings.json contains. That its variables win over user-secrets
    /// is the framework's order of configuration sources, which this test does not exercise.
    /// </summary>
    [Fact]
    public async Task The_no_ai_launch_profile_switches_the_ai_off_and_sets_a_dummy_key()
    {
        var settings = ProfileVariables("no-ai")
            .Where(v => v.Name.StartsWith("Anthropic__", StringComparison.Ordinal))
            .Select(v => (v.Name.Replace("__", ":", StringComparison.Ordinal), v.Value.GetString()!));
        var (host, api, provider) = Start([.. settings]);

        var response = await AskAsync(host, api, "/api/vision/identify-card", new { imageBase64 = TestImages.ScanFrame });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0, provider.Requests);
        Assert.Equal("dummy", host.Services.GetRequiredService<IConfiguration>()["Anthropic:ApiKey"]);
    }

    private static JsonProperty[] ProfileVariables(string profile)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "MtgEngine.sln")))
            folder = folder.Parent!;
        var file = Path.Combine(folder.FullName, "MtgEngine.Api", "Properties", "launchSettings.json");
        var profiles = JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("profiles");
        return [.. profiles.GetProperty(profile).GetProperty("environmentVariables").EnumerateObject()];
    }
}

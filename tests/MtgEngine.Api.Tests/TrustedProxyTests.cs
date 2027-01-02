using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Security;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Whose forwarded headers are believed (#61), through the real pipeline. The sign-in limit is one an
/// hour for each address, so the second sign-in tells whether two requests count as one client: 401
/// is another client, 429 the same one.
/// </summary>
/// <remarks>
/// Every request names its peer: the test server has none, and the middleware believes a request
/// without a peer address.
/// </remarks>
public sealed class TrustedProxyTests
{
    private const string Proxy = "10.0.0.5";
    private const string Stranger = "192.0.2.77";
    private const string ClientA = "203.0.113.1";
    private const string ClientB = "203.0.113.2";

    private static readonly (string, string) OneProxy = ("ReverseProxy:KnownProxies:0", Proxy);

    private sealed class Site : IDisposable
    {
        private readonly ApiFactory _api;
        private readonly IDisposable _host;
        private readonly HttpClient _http;

        public Site(params (string Key, string Value)[] settings)
        {
            _api = new([("RateLimiting:Auth:PermitLimit", "1"), ("RateLimiting:Auth:Window", "01:00:00"), ("https_port", "443"), .. settings]);
            var host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, RateLimitingTests.PeerFromHeader>()));
            _host = host;
            _http = host.CreateClient(new() { AllowAutoRedirect = false });
        }

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string peer, params (string Name, string Value)[] headers)
        {
            request.Headers.Add("X-Test-Peer", peer);
            foreach (var (name, value) in headers)
                request.Headers.Add(name, value);
            return await _http.SendAsync(request);
        }

        public async Task<HttpStatusCode> SignInAsync(string peer, string forwardedFor)
        {
            var request = ApiFactory.Post("https://localhost/api/auth/login", new { username = "nobody", password = "wrong-password" });
            return (await SendAsync(request, peer, ("X-Forwarded-For", forwardedFor))).StatusCode;
        }

        public void Dispose()
        {
            _http.Dispose();
            _host.Dispose();
            _api.Dispose();
        }
    }

    [Fact]
    public async Task Each_client_behind_the_configured_proxy_has_its_own_limit()
    {
        using var site = new Site(OneProxy);

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Proxy, ClientA));
        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Proxy, ClientB));
        Assert.Equal(HttpStatusCode.TooManyRequests, await site.SignInAsync(Proxy, ClientA));
    }

    [Fact]
    public async Task A_sender_that_is_not_listed_cannot_choose_its_address()
    {
        using var site = new Site(OneProxy);

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Stranger, ClientA));
        Assert.Equal(HttpStatusCode.TooManyRequests, await site.SignInAsync(Stranger, ClientB));
    }

    // 127.0.0.1 is in the lists the framework starts with: clearing them, and leaving the middleware
    // out when nothing is configured, are both needed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task This_machine_is_not_believed_unless_it_is_listed(bool anotherIsListed)
    {
        using var site = anotherIsListed ? new Site(OneProxy) : new Site();

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync("127.0.0.1", ClientA));
        Assert.Equal(HttpStatusCode.TooManyRequests, await site.SignInAsync("127.0.0.1", ClientB));
    }

    [Fact]
    public async Task An_address_the_client_wrote_itself_does_not_count()
    {
        // The client's own address is listed too, so only the limit of one keeps the false value out.
        using var site = new Site(OneProxy, ("ReverseProxy:KnownProxies:1", ClientA));

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Proxy, $"198.51.100.9, {ClientA}"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await site.SignInAsync(Proxy, $"198.51.100.10, {ClientA}"));
    }

    [Fact]
    public async Task Behind_two_proxies_the_client_counts_and_not_the_outer_proxy()
    {
        using var site = new Site(OneProxy, ("ReverseProxy:KnownProxies:1", "10.0.0.6"), ("ReverseProxy:ForwardLimit", "2"));

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Proxy, $"{ClientA}, 10.0.0.6"));
        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(Proxy, $"{ClientB}, 10.0.0.6"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await site.SignInAsync(Proxy, $"{ClientA}, 10.0.0.6"));
    }

    [Theory]
    [InlineData("ReverseProxy:KnownNetworks:0", "10.0.0.0/24", "10.0.0.200")]
    [InlineData("ReverseProxy:KnownNetworks:0", "10.0.0.0/24", "::ffff:10.0.0.200")]
    [InlineData("ReverseProxy:KnownProxies:0", Proxy, "::ffff:10.0.0.5")]
    [InlineData("ReverseProxy:KnownProxies:0", "2001:db8::5", "2001:db8::5")]
    public async Task A_network_and_an_address_in_IPv6_form_are_recognised(string key, string value, string peer)
    {
        using var site = new Site((key, value));

        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(peer, ClientA));
        Assert.Equal(HttpStatusCode.Unauthorized, await site.SignInAsync(peer, ClientB));
    }

    [Fact]
    public async Task Https_at_the_proxy_is_not_redirected_and_the_same_claim_from_a_stranger_is()
    {
        using var site = new Site(OneProxy);
        static HttpRequestMessage Plain() => ApiFactory.Get("http://localhost/api/rules/meta");

        var proxied = await site.SendAsync(Plain(), Proxy, ("X-Forwarded-For", ClientA), ("X-Forwarded-Proto", "https"));
        var claimed = await site.SendAsync(Plain(), Stranger, ("X-Forwarded-For", ClientA), ("X-Forwarded-Proto", "https"));

        Assert.Equal(HttpStatusCode.OK, proxied.StatusCode);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, claimed.StatusCode);
    }

    [Fact]
    public async Task A_forwarded_host_changes_nothing()
    {
        using var site = new Site(OneProxy);

        var response = await site.SendAsync(ApiFactory.Get("http://localhost/api/rules/meta"), Proxy,
            ("X-Forwarded-For", ClientA), ("X-Forwarded-Host", "evil.example"));

        Assert.Equal(new Uri("https://localhost/api/rules/meta"), response.Headers.Location);
    }

    // ---- The settings ----------------------------------------

    private static ForwardedHeadersOptions? Read(params (string Key, string Value)[] settings) =>
        TrustedProxies.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
            .Build());

    [Fact]
    public void Without_a_proxy_there_is_nothing_to_add()
    {
        Assert.Null(Read());
        Assert.Null(Read(("ReverseProxy:KnownProxies:0", " "), ("ReverseProxy:KnownNetworks", ""), ("ReverseProxy:ForwardLimit", "3")));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("1", 1)]
    [InlineData("10", 10)]
    public void The_forward_limit_is_1_to_10_and_1_when_blank(string value, int expected) =>
        Assert.Equal(expected, Read(OneProxy, ("ReverseProxy:ForwardLimit", value))?.ForwardLimit);

    private const string BadProxy = "ReverseProxy:KnownProxies must list IP addresses, such as 10.0.0.5.";
    private const string BadNetwork = "ReverseProxy:KnownNetworks must list networks such as 10.0.0.0/24, never every address.";
    private const string BadLimit = "ReverseProxy:ForwardLimit must be from 1 to 10.";
    private const string BadSwitch = "Remove ASPNETCORE_FORWARDEDHEADERS_ENABLED and list the proxies in ReverseProxy:KnownProxies.";

    [Theory]
    [InlineData("ReverseProxy:KnownProxies:0", "proxy.internal", BadProxy)]
    [InlineData("ReverseProxy:KnownProxies:0", "10.0.0.0/24", BadProxy)]
    [InlineData("ReverseProxy:KnownProxies:0", "10.5", BadProxy)]
    [InlineData("ReverseProxy:KnownProxies", "proxy.internal", BadProxy)]
    [InlineData("ReverseProxy:KnownNetworks:0", "10.0.0.5", BadNetwork)]
    [InlineData("ReverseProxy:KnownNetworks:0", "0.0.0.0/0", BadNetwork)]
    [InlineData("ReverseProxy:KnownNetworks:0", "::/0", BadNetwork)]
    [InlineData("ReverseProxy:KnownNetworks:0", "::ffff:0:0/96", BadNetwork)]
    [InlineData("ReverseProxy:ForwardLimit", "0", BadLimit)]
    [InlineData("ReverseProxy:ForwardLimit", "11", BadLimit)]
    [InlineData("ReverseProxy:ForwardLimit", "-1", BadLimit)]
    [InlineData("ReverseProxy:ForwardLimit", "two", BadLimit)]
    [InlineData("FORWARDEDHEADERS_ENABLED", "True", BadSwitch)]
    public void A_bad_setting_is_refused(string key, string value, string sentence) =>
        Assert.Equal(sentence, Assert.Throws<ConfigurationException>(() => Read((key, value))).Message);

    [Fact]
    public void The_framework_switch_turned_off_is_no_fault() =>
        Assert.NotNull(Read(OneProxy, ("FORWARDEDHEADERS_ENABLED", "false")));

    [Theory]
    [InlineData("ReverseProxy:KnownNetworks:0", "0.0.0.0/0", BadNetwork)]
    [InlineData("FORWARDEDHEADERS_ENABLED", "true", BadSwitch)]
    [InlineData("Cors:AllowedOrigins:0", "*", "Cors:AllowedOrigins must list full origins such as https://app.example.com, without a path, '*' or plain http.")]
    public void A_bad_setting_stops_the_start(string key, string value, string sentence)
    {
        using var api = new ApiFactory((key, value));

        var error = Assert.ThrowsAny<Exception>(() => api.CreateClient());

        Assert.Equal(sentence, Assert.IsType<ConfigurationException>(error.GetBaseException()).Message);
    }
}

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using static MtgEngine.Api.Tests.ApiFactory;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A test host built by <see cref="ApiFactory"/> never opens a connection to another host,
/// whichever HttpClient the code under test asks for.
/// </summary>
/// <remarks>
/// The target is a listener on loopback that never answers. A client that is refused throws
/// <see cref="NetworkRefusedException"/> at once and the listener sees no connection; a client
/// that is not refused connects and waits, and the short deadline ends it.
/// </remarks>
public sealed class TestHostIsolationTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public TestHostIsolationTests() => _listener.Start();

    public void Dispose()
    {
        _listener.Stop();
        _listener.Dispose();
        _api.Dispose();
    }

    [Theory]
    [InlineData("ScryfallApi")]
    [InlineData("ScryfallBulk")] // configures a primary handler of its own in Program
    [InlineData("AnthropicApi")] // behind the resilience pipeline
    [InlineData("DeckImport")]
    [InlineData("")] // the default client
    [InlineData("NamedAfterThisTestWasWritten")]
    public async Task Every_http_client_is_refused_before_it_connects(string name)
    {
        using var http = _api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        var refused = await Assert.ThrowsAsync<NetworkRefusedException>(
            () => http.GetAsync(new Uri($"http://127.0.0.1:{port}/cards"), deadline.Token));

        Assert.Contains($"127.0.0.1:{port}/cards", refused.Message, StringComparison.Ordinal);
        Assert.False(_listener.Pending(), "The client opened a connection.");
    }
}

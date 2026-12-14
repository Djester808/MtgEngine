using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The live-API cache keyed by card name has a size bound in memory and on disk (#28): names
/// are free text, so without one every distinct junk name was kept for the life of the process.
/// </summary>
public sealed class ScryfallNameCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-name-cache", Guid.NewGuid().ToString("N"));

    private sealed class Network(HttpStatusCode status) : HttpMessageHandler
    {
        public readonly List<string> Names = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = Uri.UnescapeDataString(request.RequestUri!.Query["?fuzzy=".Length..]);
            Names.Add(name);
            var body = $$"""{"oracle_id":"{{Guid.NewGuid()}}","name":"{{name}}","type_line":"Artifact"}""";
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false) { BaseAddress = new Uri("https://scryfall.invalid/") };
    }

    private ScryfallService Service(Network network, string? maxNames) =>
        new(new Factory(network), NullLogger<ScryfallService>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ScryfallCache:Directory"] = _dir,
                ["ScryfallCache:MaxNameEntries"] = maxNames,
            }).Build());

    private string[] NameFiles() =>
        [.. Directory.GetFiles(Path.Combine(_dir, "by-name")).Select(Path.GetFileNameWithoutExtension).Order()!];

    [Fact]
    public async Task A_full_memory_cache_is_emptied_before_the_next_name_is_kept()
    {
        // 404s: nothing is written to disk, so only the memory layer can answer a repeat.
        var network = new Network(HttpStatusCode.NotFound);
        using var service = Service(network, "2");

        foreach (var name in new[] { "Alpha", "Beta", "Gamma", "Gamma", "Alpha" })
            await service.GetByNameAsync(name, CancellationToken.None);

        // Gamma found the cache full and emptied it, so its repeat is a hit and Alpha's is not.
        Assert.Equal(["Alpha", "Beta", "Gamma", "Alpha"], network.Names);
    }

    [Fact]
    public async Task Names_under_the_bound_stay_cached()
    {
        var network = new Network(HttpStatusCode.NotFound);
        using var service = Service(network, "3");

        foreach (var name in new[] { "Alpha", "Beta", "Gamma", "Alpha", "Beta" })
            await service.GetByNameAsync(name, CancellationToken.None);

        Assert.Equal(["Alpha", "Beta", "Gamma"], network.Names);
    }

    [Fact]
    public async Task A_full_name_folder_is_emptied_before_the_next_file_is_written()
    {
        var network = new Network(HttpStatusCode.OK);
        using var service = Service(network, "2");

        await service.GetByNameAsync("Alpha", CancellationToken.None);
        await service.GetByNameAsync("Beta", CancellationToken.None);
        Assert.Equal(["Alpha", "Beta"], NameFiles());

        await service.GetByNameAsync("Gamma", CancellationToken.None);
        Assert.Equal(["Gamma"], NameFiles());
    }

    [Fact]
    public async Task A_name_folder_that_cannot_be_emptied_does_not_fail_the_lookup()
    {
        var network = new Network(HttpStatusCode.NotFound);
        using var service = Service(network, "1");
        // An open handle with no sharing makes the delete throw, as a locked file would.
        using var locked = new FileStream(Path.Combine(_dir, "by-name", "Locked.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.Null(await service.GetByNameAsync("Alpha", CancellationToken.None));
        Assert.Equal(["Alpha"], network.Names);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void A_bound_below_one_is_refused(string maxNames)
    {
        var error = Assert.Throws<ConfigurationException>(() => Service(new Network(HttpStatusCode.NotFound), maxNames));
        Assert.Equal("ScryfallCache:MaxNameEntries must be above zero.", error.Message);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

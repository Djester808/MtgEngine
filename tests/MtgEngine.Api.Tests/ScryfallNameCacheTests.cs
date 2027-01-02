using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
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

    private ScryfallService Service(
        Network network, string? maxNames, Action<string>? delete = null, ILogger<ScryfallService>? logger = null) =>
        new(new Factory(network), logger ?? NullLogger<ScryfallService>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ScryfallCache:Directory"] = _dir,
                ["ScryfallCache:MaxNameEntries"] = maxNames,
            }).Build())
        { DeleteFile = delete ?? File.Delete };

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

        // The count starts again from the emptied folder, so the next name is kept beside it.
        await service.GetByNameAsync("Delta", CancellationToken.None);
        Assert.Equal(["Delta", "Gamma"], NameFiles());
    }

    [Fact]
    public async Task A_name_folder_that_cannot_be_emptied_does_not_fail_the_lookup()
    {
        // Full at start (one file, bound one), so the first lookup tries to empty it. An open
        // handle with no sharing makes the delete throw, as a locked file would.
        Directory.CreateDirectory(Path.Combine(_dir, "by-name"));
        using var locked = new FileStream(Path.Combine(_dir, "by-name", "Locked.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var network = new Network(HttpStatusCode.NotFound);
        using var service = Service(network, "1");

        Assert.Null(await service.GetByNameAsync("Alpha", CancellationToken.None));
        Assert.Equal(["Alpha"], network.Names);
    }

    [Fact]
    public async Task One_file_that_cannot_be_deleted_does_not_let_the_folder_pass_its_bound()
    {
        PlantNameFiles("Old1", "Old2");
        // The first file the trim reaches is the held one, whatever order the folder lists in.
        string? held = null;
        var network = new Network(HttpStatusCode.OK);
        using var service = Service(network, "2", file =>
        {
            held ??= file;
            if (file == held)
                throw new IOException("in use");
            File.Delete(file);
        });

        // Each of these finds the folder full: the held file and the one name before it.
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
        {
            await service.GetByNameAsync(name, CancellationToken.None);
            Assert.Equal([name, Path.GetFileNameWithoutExtension(held!)], NameFiles());
        }
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task A_folder_still_full_after_a_trim_is_trimmed_again_on_the_next_lookup(Type refusal)
    {
        PlantNameFiles("Held");
        var tries = 0;
        using var logs = new LogCapture();
        var network = new Network(HttpStatusCode.NotFound);
        using var service = Service(network, "1", file =>
        {
            if (++tries <= 2)
                throw (Exception)Activator.CreateInstance(refusal)!;
            File.Delete(file);
        }, logs.For<ScryfallService>());

        await service.GetByNameAsync("Alpha", CancellationToken.None);
        await service.GetByNameAsync("Beta", CancellationToken.None);
        Assert.Equal(["Held"], NameFiles());
        Assert.Equal(2, tries);

        // Once the file is free, the next lookup removes it, and only the failures were logged.
        await service.GetByNameAsync("Gamma", CancellationToken.None);
        Assert.Empty(NameFiles());
        Assert.Equal([refusal, refusal], logs.Entries.Select(entry => entry.Exception?.GetType()));
    }

    [Fact]
    public async Task A_name_filed_while_a_trim_runs_stays_counted()
    {
        PlantNameFiles("Old1", "Old2");
        var network = new Network(HttpStatusCode.OK);
        ScryfallService? service = null;
        var during = false;
        using (service = Service(network, "2", file =>
        {
            File.Delete(file);
            if (during)
                return;
            during = true;
            service!.GetByNameAsync("During", CancellationToken.None).GetAwaiter().GetResult();
        }))
        {
            await service.GetByNameAsync("Alpha", CancellationToken.None);
            Assert.Equal(["Alpha", "During"], NameFiles());

            // Two files fill the bound, so the next name empties the folder first.
            await service.GetByNameAsync("Beta", CancellationToken.None);
            Assert.Equal(["Beta"], NameFiles());
        }
    }

    [Fact]
    public async Task A_folder_already_full_at_start_is_emptied_before_the_first_write()
    {
        PlantNameFiles("Old1", "Old2");
        var network = new Network(HttpStatusCode.OK);
        using var service = Service(network, "2");

        await service.GetByNameAsync("Alpha", CancellationToken.None);

        Assert.Equal(["Alpha"], NameFiles());
    }

    [Fact]
    public async Task A_lookup_keeps_a_count_of_its_writes_instead_of_listing_the_folder()
    {
        var network = new Network(HttpStatusCode.OK);
        using var service = Service(network, "2");
        await service.GetByNameAsync("Alpha", CancellationToken.None);

        // Files this service did not write do not move its count. A lookup that listed the
        // folder would see it full here and empty it.
        PlantNameFiles("Foreign1", "Foreign2");
        await service.GetByNameAsync("Beta", CancellationToken.None);
        Assert.Equal(["Alpha", "Beta", "Foreign1", "Foreign2"], NameFiles());

        // Its own two writes reach the bound, so the next lookup empties the folder.
        await service.GetByNameAsync("Gamma", CancellationToken.None);
        Assert.Equal(["Gamma"], NameFiles());
    }

    [Fact]
    public async Task A_lookup_served_from_disk_does_not_count_as_a_write()
    {
        PlantNameFiles("Alpha");
        var network = new Network(HttpStatusCode.OK);
        using var service = Service(network, "2");

        await service.GetByNameAsync("Alpha", CancellationToken.None);
        await service.GetByNameAsync("Beta", CancellationToken.None);

        Assert.Equal(["Beta"], network.Names);
        Assert.Equal(["Alpha", "Beta"], NameFiles());
    }

    private void PlantNameFiles(params string[] names)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "by-name"));
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(_dir, "by-name", name + ".json"),
                $$"""{"oracle_id":"{{Guid.NewGuid()}}","name":"{{name}}","type_line":"Artifact"}""");
        }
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

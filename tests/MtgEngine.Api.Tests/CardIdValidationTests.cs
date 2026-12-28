using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Card ids name files in the Scryfall disk cache, so an id that is not a Guid must never
/// reach a path. Before the fix a route id of <c>..%5C..%5Cx</c> (ASP.NET decodes <c>%5C</c>,
/// and <c>\</c> separates paths on Windows) or a body ScryfallId of <c>..\..\x</c> read a
/// planted card from outside the cache and wrote a fetched card outside it (reproduced
/// against a running API, see the PR for #30). These pin the service boundary and the route
/// templates; <see cref="CardIdEndpointTests"/> drives routes and request bodies over HTTP.
/// </summary>
public sealed class CardIdValidationTests : IDisposable
{
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string PrintingId = "0000419b-0bba-4488-8f7a-6194544ce91e";

    // root/cache is the cache directory; root/outside.json sits beside it.
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "mtg-cardid-tests", Guid.NewGuid().ToString("N"));
    private string CacheDir => Path.Combine(_root, "cache");

    public static TheoryData<string> BadIds() =>
    [
        @"..\..\outside",
        "../../outside",
        @"..\..\cards\" + RealId, // lands in root/cards, which exists
        RealId + @"\..\..\..\outside",
        "outside",
        "",
        " ",
        RealId + "x",
    ];

    /// <summary>Valid Guids in spellings other than Scryfall's.</summary>
    public static TheoryData<string> OtherSpellings() =>
    [
        RealId.ToUpperInvariant(),
        RealId.Replace("-", "", StringComparison.Ordinal),
        "{" + RealId + "}",
        " " + RealId + " ",
    ];

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Calls;
        public List<string> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = Card("11111111-1111-1111-1111-111111111111");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            lock (Requests)
                Requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.scryfall.test/") };
    }

    private static string Card(string oracleId) =>
        $$"""{"oracle_id":"{{oracleId.Replace(@"\", @"\\")}}","name":"Planted","type_line":"Artifact","prices":{"usd":"1.00"},"data":[{"comment":"planted"}]}""";

    private ScryfallService Service(StubHandler handler)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ScryfallCache:Directory"] = CacheDir })
            .Build();
        return new ScryfallService(new StubFactory(handler), NullLogger<ScryfallService>.Instance, config);
    }

    /// <summary>Plants a fresh, parseable card beside every folder a traversal could land in.</summary>
    private void PlantOutsideCache()
    {
        Directory.CreateDirectory(Path.Combine(_root, "cards"));
        Directory.CreateDirectory(CacheDir);
        foreach (var path in new[] { Path.Combine(_root, "outside.json"), Path.Combine(CacheDir, "outside.json") })
            File.WriteAllText(path, Card("22222222-2222-2222-2222-222222222222"));
    }

    private string[] FilesOutsideTheCacheFolders()
    {
        var planted = new[] { Path.Combine(_root, "outside.json"), Path.Combine(CacheDir, "outside.json") };
        return Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !planted.Contains(f))
            .Where(f => Path.GetDirectoryName(Path.GetDirectoryName(f)) != CacheDir)
            .ToArray();
    }

    [Theory]
    [MemberData(nameof(BadIds))]
    public async Task NonGuidIdsNeverTouchDiskOrNetwork(string id)
    {
        PlantOutsideCache();
        var handler = new StubHandler();
        using var service = Service(handler);

        Assert.Null(await service.GetByOracleIdAsync(id, CancellationToken.None));
        Assert.Null(await service.GetByScryfallIdAsync(id, CancellationToken.None));
        Assert.Empty(await service.GetRulingsByScryfallIdAsync(id));
        Assert.Empty(await service.GetPrintingsAsync(id, CancellationToken.None));
        Assert.Empty(await service.GetRulingsAsync(id, CancellationToken.None));

        Assert.Equal(0, handler.Calls);
        Assert.Empty(FilesOutsideTheCacheFolders());
    }

    [Fact]
    public async Task PlantedCardOutsideTheCacheIsNotRead()
    {
        // Upstream says "no such card", so a non-null answer can only come from the planted
        // file one folder above the cache: the read half of the traversal.
        PlantOutsideCache();
        var handler = new StubHandler { Status = HttpStatusCode.NotFound };
        using var service = Service(handler);

        Assert.Null(await service.GetByOracleIdAsync(@"..\..\outside", CancellationToken.None));
        Assert.Null(await service.GetByScryfallIdAsync(@"..\..\outside", CancellationToken.None));
    }

    [Fact]
    public async Task UpstreamOracleIdThatIsNotAGuidIsNotWrittenToDisk()
    {
        // GetByNameAsync caches the response under the oracle_id Scryfall returned. That
        // value is upstream data, not ours: it must be a Guid before it names a file.
        Directory.CreateDirectory(Path.Combine(_root, "cards"));
        var handler = new StubHandler { Body = Card(@"..\..\cards\escaped") };
        using var service = Service(handler);

        await service.GetByNameAsync("Planted", CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(_root, "cards", "escaped.json")));
        Assert.Empty(FilesOutsideTheCacheFolders());
    }

    private string CacheFile(string folder, string id) => Path.Combine(CacheDir, folder, id + ".json");

    private const string OracleSearch = "/cards/search?q=oracleid%3A" + RealId;
    private static string Results => $$"""{"data":[{{Card(RealId)}},{{Card(PrintingId)}}]}""";

    [Fact]
    public async Task OracleSearchCachesOnlyAnUpstream404AsMissing()
    {
        var handler = new StubHandler { Status = HttpStatusCode.NotFound };
        using var service = Service(handler);

        Assert.Null(await service.GetByOracleIdAsync(RealId));
        handler.Status = HttpStatusCode.OK;
        handler.Body = Results;
        Assert.Null(await service.GetByOracleIdAsync(RealId));
        Assert.Equal([OracleSearch], handler.Requests);
        Assert.False(File.Exists(CacheFile("by-oracle", RealId)));
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{}]}""")]
    [InlineData("""{"data":[{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","name":"Missing type"}]}""")]
    [InlineData("""{"data":[{"oracle_id":"0000419b-0bba-4488-8f7a-6194544ce91e","name":"Other","type_line":"Artifact"}]}""")]
    public async Task UnusableSearchResultsAreRetriedWithoutCaching(string body)
    {
        var handler = new StubHandler { Body = body };
        using var service = Service(handler);
        Assert.Null(await service.GetByOracleIdAsync(RealId));
        Assert.False(File.Exists(CacheFile("by-oracle", RealId)));

        handler.Body = Results;
        Assert.Equal(RealId, (await service.GetByOracleIdAsync(RealId))?.OracleId);
        Assert.Equal([OracleSearch, OracleSearch], handler.Requests);
    }

    [Fact]
    public async Task OracleLookupFetchesThatIdAndFilesTheCardUnderIt()
    {
        var handler = new StubHandler { Body = Results };
        using var service = Service(handler);

        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["BulkData:Directory"] = _root;
        using var bulk = new BulkDataService(service, new StubFactory(handler), NullLogger<BulkDataService>.Instance, config);
        await bulk.RebuildIndexesAsync();

        Assert.Null(await bulk.GetLocalByOracleIdAsync(RealId));
        Assert.Equal("Planted", (await bulk.GetByOracleIdAsync(RealId))?.Name);

        Assert.Equal([OracleSearch], handler.Requests);
        using var cold = Service(handler);
        Assert.Equal(RealId, (await cold.GetByOracleIdAsync(RealId))?.OracleId);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public async Task OtherGuidSpellingsAreFetchedAndFiledUnderTheCanonicalId(string spelling)
    {
        var handler = new StubHandler { Body = Results };
        using var service = Service(handler);

        Assert.NotNull(await service.GetByOracleIdAsync(spelling, CancellationToken.None));
        Assert.NotNull(await service.GetByOracleIdAsync(RealId, CancellationToken.None)); // same memory entry

        Assert.Equal([OracleSearch], handler.Requests);
        Assert.Equal([CacheFile("by-oracle", RealId)], Directory.GetFiles(Path.Combine(CacheDir, "by-oracle")));
    }

    [Fact]
    public async Task PrintingLookupFetchesThatPrintingAndFilesItUnderBothIds()
    {
        var handler = new StubHandler { Body = Card(RealId) };
        using var service = Service(handler);

        Assert.Equal("Planted", (await service.GetByScryfallIdAsync(PrintingId, CancellationToken.None))!.Name);

        Assert.Equal(["/cards/" + PrintingId], handler.Requests);
        Assert.True(File.Exists(CacheFile("by-scryfall", PrintingId)));
        Assert.True(File.Exists(CacheFile("by-oracle", RealId))); // the oracle id came from the response
    }

    [Fact]
    public async Task NameLookupFilesTheCardUnderTheOracleIdItReturned()
    {
        var handler = new StubHandler { Body = Card(RealId) };
        using var service = Service(handler);

        await service.GetByNameAsync("Planted", CancellationToken.None);

        Assert.True(File.Exists(CacheFile("by-oracle", RealId)));
    }

    [Fact]
    public async Task UpstreamOracleIdThatIsNotAStringIsNotFiled()
    {
        var handler = new StubHandler { Body = """{"oracle_id":42,"name":"Planted","type_line":"Artifact"}""" };
        using var service = Service(handler);

        await service.GetByNameAsync("Planted", CancellationToken.None);

        Assert.False(Directory.EnumerateFiles(Path.Combine(CacheDir, "by-oracle")).Any());
    }

    [Fact]
    public async Task PrintingsSearchAsksForThatOracleId()
    {
        var handler = new StubHandler { Body = """{"data":[]}""" };
        using var service = Service(handler);

        await service.GetPrintingsAsync(RealId, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.StartsWith("/cards/search?q=oracleid%3A" + RealId + "&", request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RulingsLookupAsksForTheCanonicalPrintingAndFilesItThere()
    {
        var handler = new StubHandler { Body = """{"data":[]}""" };
        using var service = Service(handler);

        await service.GetRulingsByScryfallIdAsync(PrintingId.ToUpperInvariant());

        Assert.Equal(["/cards/" + PrintingId + "/rulings"], handler.Requests);
        Assert.True(File.Exists(CacheFile("rulings", PrintingId)));
    }

    // ---- route constraints -----------------------------------------------

    private static readonly Regex UnconstrainedCardId =
        new(@"\{(?<name>\w*(?:oracleId|scryfallId))(?<rest>[^}]*)\}", RegexOptions.IgnoreCase);

    [Fact]
    public void EveryCardIdRouteParameterIsGuidConstrained()
    {
        var templates = typeof(CardsController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>().Select(r => (Owner: t.Name, r.Template))
                .Concat(t.GetMethods().SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                    .Where(a => a.Template is not null)
                    .Select(a => (Owner: $"{t.Name}.{m.Name}", Template: a.Template!)))))
            .ToArray();

        var cardIdTemplates = templates.Where(t => UnconstrainedCardId.IsMatch(t.Template)).ToArray();
        Assert.NotEmpty(cardIdTemplates); // the scan must see the routes it guards

        var loose = cardIdTemplates
            .SelectMany(t => UnconstrainedCardId.Matches(t.Template)
                .Where(m => m.Groups["rest"].Value != ":guid")
                .Select(m => $"{t.Owner}: {t.Template}"))
            .ToArray();
        Assert.Empty(loose);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

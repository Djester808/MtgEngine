using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Card ids name files in the Scryfall disk cache, so an id that is not a Guid must never
/// reach a path. Before the fix a route id of <c>..%5C..%5Cx</c> (ASP.NET decodes <c>%5C</c>,
/// and <c>\</c> separates paths on Windows) or a body ScryfallId of <c>..\..\x</c> read a
/// planted card from outside the cache and wrote a fetched card outside it (reproduced
/// against a running API, see the PR for #30). Each layer is pinned separately: the
/// service boundary, the route constraints and the request DTOs.
/// </summary>
public sealed class CardIdValidationTests : IDisposable
{
    private const string RealId = "00037840-6089-42ec-8c5c-281f9f474504";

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
        // Guid spellings other than the canonical one: valid Guids, but they would be
        // stored and looked up as typed, missing the ordinal-keyed catalog and stored rows.
        RealId.ToUpperInvariant(),
        RealId.Replace("-", "", StringComparison.Ordinal),
        "{" + RealId + "}",
        " " + RealId,
    ];

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Calls;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = Card("11111111-1111-1111-1111-111111111111");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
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

    [Fact]
    public async Task CanonicalIdIsFetchedOnceThenServedFromItsCacheFile()
    {
        var handler = new StubHandler { Body = Card(RealId) };
        using (var service = Service(handler))
            Assert.NotNull(await service.GetByOracleIdAsync(RealId, CancellationToken.None));

        Assert.True(File.Exists(Path.Combine(CacheDir, "by-oracle", RealId + ".json")));
        using var fresh = Service(handler);
        Assert.NotNull(await fresh.GetByOracleIdAsync(RealId, CancellationToken.None));
        Assert.Equal(1, handler.Calls); // the second instance read the file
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

    // ---- request bodies --------------------------------------------------

    /// <summary>
    /// Validates a positional record the way MVC does: its attributes sit on the primary
    /// constructor's parameters (CLAUDE.md forbids <c>property:</c>), where
    /// <see cref="Validator.TryValidateObject(object, ValidationContext, ICollection{ValidationResult}?, bool)"/>
    /// never looks.
    /// </summary>
    private static bool IsValid(object request)
    {
        var type = request.GetType();
        var constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        var parametersValid = constructor.GetParameters().All(parameter =>
        {
            var value = type.GetProperty(parameter.Name!)!.GetValue(request);
            return parameter.GetCustomAttributes<ValidationAttribute>().All(a => a.IsValid(value));
        });
        return parametersValid
            && Validator.TryValidateObject(request, new ValidationContext(request), [], validateAllProperties: true);
    }

    [Theory]
    [MemberData(nameof(BadIds))]
    public void CollectionRequestsRejectNonGuidCardIds(string id)
    {
        Assert.False(IsValid(new AddCardToCollectionRequest(OracleId: id)));
        Assert.False(IsValid(new AddCardToCollectionRequest(OracleId: RealId, ScryfallId: id)));
        Assert.False(IsValid(new UpdateCollectionCardRequest(1, 0, ScryfallId: id)));
        Assert.False(IsValid(new CreateDeckRequest("Deck", CommanderOracleId: id)));
        Assert.False(IsValid(new CreateDeckRequest("Deck", SecondaryCommanderOracleId: id)));
        Assert.False(IsValid(new UpdateDeckRequest("Deck", CommanderOracleId: id)));
        Assert.False(IsValid(new UpdateDeckRequest("Deck", SecondaryCommanderOracleId: id)));
        Assert.False(IsValid(new AiApplyPlanRequest { CommanderOracleId = id }));
    }

    [Fact]
    public void CollectionRequestsAcceptGuidsAndAnAbsentPrinting()
    {
        Assert.True(IsValid(new AddCardToCollectionRequest(OracleId: RealId)));
        Assert.True(IsValid(new AddCardToCollectionRequest(OracleId: RealId, ScryfallId: RealId)));
        Assert.True(IsValid(new UpdateCollectionCardRequest(1, 0)));
        Assert.True(IsValid(new UpdateCollectionCardRequest(1, 0, ScryfallId: RealId)));
        Assert.True(IsValid(new CreateDeckRequest("Deck")));
        Assert.True(IsValid(new UpdateDeckRequest("Deck", CommanderOracleId: RealId, SecondaryCommanderOracleId: RealId)));
        Assert.True(IsValid(new AiApplyPlanRequest { CommanderOracleId = RealId }));
    }

    [Fact]
    public void CandidatesQueryRequiresACardId()
    {
        var parameter = typeof(CardsController).GetMethod(nameof(CardsController.Candidates))!
            .GetParameters().Single(p => p.Name == "commanderOracleId");
        Assert.NotNull(parameter.GetCustomAttribute<CardIdAttribute>());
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

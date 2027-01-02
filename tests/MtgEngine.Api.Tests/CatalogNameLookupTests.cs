using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

// GetLocalByNameAsync is what a collection import calls once per distinct name in the file,
// so a miss has to cost one dictionary lookup, not a pass over every name in the catalogue.
public sealed class CatalogNameLookupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "catalog-names-" + Guid.NewGuid());
    private readonly ScryfallService _api;
    private readonly BulkDataService _catalog;

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Offline()) { BaseAddress = new Uri("https://catalog.invalid/") };
    }

    public CatalogNameLookupTests()
    {
        Directory.CreateDirectory(_dir);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = Path.Combine(_dir, "cache"),
        }).Build();
        var factory = new Factory();
        _api = new(factory, NullLogger<ScryfallService>.Instance, config);
        _catalog = new(_api, factory, NullLogger<BulkDataService>.Instance, config);
    }

    private async Task LoadAsync(IEnumerable<(string Id, string Name)> cards)
    {
        var lines = new StringBuilder();
        foreach (var (id, name) in cards)
            lines.Append("{\"oracle_id\":\"").Append(id).Append("\",\"name\":\"").Append(name)
                .Append("\",\"type_line\":\"Instant\",\"cmc\":1,\"mana_cost\":\"{R}\"}\n");
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"), lines.ToString());
        await _catalog.RebuildIndexesAsync();
    }

    private Task LoadNamedAsync() => LoadAsync(
    [
        ("fire-ice", "Fire // Ice"),
        ("bolt", "Lightning Bolt"),
        ("three", "Who // What // When // Where // Why"),
        ("alone", "Ice"),
        ("punctuation", "’"),
        ("peni", "SP//dr, Piloted by Peni"),
    ]);

    [Theory]
    [InlineData("Fire // Ice", "fire-ice")]
    [InlineData("Fire", "fire-ice")]
    [InlineData("fIRE", "fire-ice")]
    [InlineData("Who", "three")]
    [InlineData("What", "three")]
    [InlineData("Who // What", "three")]
    [InlineData("Who // What // When // Where", "three")]
    [InlineData("Ice", "alone")]
    [InlineData("’", "punctuation")]
    [InlineData("lightning bolt", "bolt")]
    [InlineData("sp//DR, piloted by peni", "peni")]
    public async Task A_full_name_or_a_face_finds_the_card(string name, string oracleId)
    {
        await LoadNamedAsync();

        Assert.Equal(oracleId, (await _catalog.GetLocalByNameAsync(name, CancellationToken.None))?.OracleId);
    }

    [Theory]
    [InlineData("Lightning")]
    [InlineData("Wha")]
    [InlineData("Fire///Ice")]
    [InlineData("'")]
    [InlineData("Fire //")]
    [InlineData("Fire // Ic")]
    [InlineData("Who // What // When // Where // Why // ")]
    [InlineData("")]
    [InlineData("Fire/")]
    [InlineData("SP")]
    [InlineData("dr, Piloted by Peni")]
    public async Task A_name_that_is_neither_a_card_nor_a_face_finds_nothing(string name)
    {
        await LoadNamedAsync();

        Assert.Null(await _catalog.GetLocalByNameAsync(name, CancellationToken.None));
    }

    // An import's cancelled request stops at the next lookup, even with the catalogue loaded.
    [Fact]
    public async Task A_cancelled_lookup_throws_rather_than_answering()
    {
        await LoadNamedAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _catalog.GetLocalByNameAsync("Fire", cancelled.Token));
    }

    // Both names fold to one key. Each card's own spelling still finds that card (#224).
    [Theory]
    [InlineData("Séance", "accented")]
    [InlineData("Seance", "plain")]
    public async Task An_exact_name_wins_over_another_cards_name_that_differs_only_in_accents(string name, string oracleId)
    {
        await LoadAsync([("accented", "Séance"), ("plain", "Seance")]);

        Assert.Equal(oracleId, (await _catalog.GetLocalByNameAsync(name, CancellationToken.None))?.OracleId);
    }

    // A later face that two cards print names neither: picking one would be a guess (#1120).
    [Fact]
    public async Task A_later_face_on_two_cards_finds_nothing()
    {
        await LoadAsync([("first", "Improviser // Soul Tether"), ("second", "Crafter // Soul Tether")]);

        Assert.Null(await _catalog.GetLocalByNameAsync("Soul Tether", CancellationToken.None));
    }

    // A front face that two cards print names neither, as a later one; a whole name still does.
    [Fact]
    public async Task A_front_face_on_two_cards_finds_nothing()
    {
        await LoadAsync([("first", "Bind // Determine"), ("second", "Bind // Unbind")]);

        Assert.Null(await _catalog.GetLocalByNameAsync("Bind", CancellationToken.None));
        Assert.Equal("second", (await _catalog.GetLocalByNameAsync("Bind // Unbind", CancellationToken.None))?.OracleId);
    }

    // The defect: each miss scanned all ~33k names, so 5,000 unknown names took 22 s of CPU in
    // one preview. With 20,000 names a scan needs ~100 million prefix compares here; a lookup
    // index needs 5,000 hash probes. The bound sits far from both.
    [Fact]
    public async Task Five_thousand_misses_against_a_large_catalogue_take_no_scan()
    {
        await LoadAsync(Enumerable.Range(0, 20_000).Select(i => ($"id-{i}", $"Card {i:D5} // Back {i:D5}")));
        Assert.Equal("id-12345", (await _catalog.GetLocalByNameAsync("Card 12345", CancellationToken.None))?.OracleId);

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 5_000; i++)
            Assert.Null(await _catalog.GetLocalByNameAsync($"Unknown card {i}", CancellationToken.None));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"5,000 misses took {clock.ElapsedMilliseconds} ms");
    }

    public void Dispose()
    {
        _catalog.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, true);
    }
}

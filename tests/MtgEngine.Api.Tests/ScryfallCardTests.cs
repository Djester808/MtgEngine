using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

public sealed class ScryfallCardTests : IDisposable
{
    private const string Oracle = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Print = "a471b306-4941-4e46-a0cb-d92895c16f8a";
    private const string Regular = "120e2b4b-afc7-4bf0-a09f-568e08f6bd8f";
    private const string Search = "/cards/search?q=oracleid%3A" + Oracle;
    private const string Prints = Search + "&unique=prints&order=released&dir=desc";
    private const string Named = "/cards/named?fuzzy=X";
    private const string ById = "/cards/" + Print;
    private const string Normal = $$$"""
        {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"X","type_line":"Artifact","set":"old",
         "collector_number":"1","released_at":"2020-01-01","image_uris":{"normal":"regular"}}
        """;
    private const string Reversible = $$$"""
        {"id":"{{{Print}}}","name":"X // X","layout":"reversible_card","set":"rev","set_name":"Reverse",
         "collector_number":"42","released_at":"2026-01-01","finishes":["foil"],"prices":{"usd_foil":"3.75"},
         "color_identity":["U"],"keywords":["Flying"],"legalities":{"commander":"legal"},
         "card_faces":[
           {"oracle_id":"{{{Oracle}}}","layout":"normal","name":"X","type_line":"Artifact","mana_cost":"{2/U}",
            "cmc":2,"colors":["U"],"oracle_text":"Draw.","image_uris":{"normal":"front","small":"thumb"}},
           {"oracle_id":"{{{Oracle}}}","layout":"normal","name":"X","type_line":"Artifact","mana_cost":"{2/U}",
            "cmc":2,"colors":["U"],"oracle_text":"Draw.","image_uris":{"normal":"back"}}]}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly Network _network = new();
    private readonly IConfiguration _config;

    public ScryfallCardTests()
    {
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BulkData:Directory"] = _dir,
            ["ScryfallCache:Directory"] = _dir,
        }).Build();
    }

    private sealed class Network : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string> Replies { get; } = [];
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://catalog.invalid/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);
            return Task.FromResult(request.Method == HttpMethod.Get && Replies.TryGetValue(path, out var json)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    public void Dispose()
    {
        _network.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private ScryfallService Live() => new(_network, NullLogger<ScryfallService>.Instance, _config);

    private static Task<CardDefinition?> Lookup(ScryfallService live, string path) => path switch
    {
        Named => live.GetByNameAsync("X"),
        ById => live.GetByScryfallIdAsync(Print),
        Search => live.GetByOracleIdAsync(Oracle),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    private void Reply(string path, string card) =>
        _network.Replies[path] = path == Search ? $$"""{"data":[{{card}}]}""" : card;

    [Theory]
    [InlineData(Named)]
    [InlineData(ById)]
    [InlineData(Search)]
    public async Task Reversible_card_uses_front_characteristics_and_survives_a_cold_lookup(string path)
    {
        Reply(path, Reversible);
        using var live = Live();
        var card = await Lookup(live, path);
        Assert.NotNull(card);
        Assert.Equal((Oracle, "X", CardType.Artifact), (card.OracleId, card.Name, card.CardTypes));
        Assert.Equal(("{2/U}", 2, "Draw."), (card.ManaCostRaw, card.Cmc, card.OracleText));
        Assert.Equal([ManaColor.Blue], card.Colors);
        Assert.Equal([ManaColor.Blue], card.ColorIdentity);
        Assert.Equal(["Flying"], card.Keywords);
        Assert.Equal("legal", card.Legalities["commander"]);
        Assert.Equal(("front", "back"), (card.ImageUriNormal, card.ImageUriNormalBack));
        _network.Replies.Clear();
        using var cold = Live();
        var cached = await Lookup(cold, path);
        Assert.Equal((Print, "front"), (cached?.ScryfallId, cached?.ImageUriNormal));
        Assert.Equal([path], _network.Requests);
    }

    [Theory]
    [InlineData("transform", "Draw.\n//\nBack.", 1)]
    [InlineData("reversible_card", "Draw.\n//\nBack.", 5)]
    public async Task Root_fields_win_and_only_transform_combines_text_and_counts_front_symbols(
        string layout, string text, int cmc)
    {
        _network.Replies[Named] = $$"""
            {"oracle_id":"{{Oracle}}","layout":"{{layout}}","name":"X // X","type_line":"Land // Artifact",
             "cmc":5,"colors":["R"],"mana_cost":"{5}","card_faces":[
               {"oracle_id":"{{Print}}","type_line":"Creature","mana_cost":"{U}","cmc":3,"colors":["U"],"oracle_text":"Draw."},
               {"oracle_id":"{{Regular}}","oracle_text":"Back."}]}
            """;
        using var live = Live();
        var card = await live.GetByNameAsync("X");
        Assert.NotNull(card);
        Assert.Equal((Oracle, CardType.Land, "{5}", cmc, text), (card.OracleId, card.CardTypes, card.ManaCostRaw, card.Cmc, card.OracleText));
        Assert.Equal([ManaColor.Red], card.Colors);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"oracle_id":"00000000-0000-0000-0000-000000000000","name":"X","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","type_line":"Artifact"}""")]
    [InlineData("""{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","name":"X","type_line":false}""")]
    [InlineData("""{"name":"X","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":null,"name":"X","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":"invalid","name":"X","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":42,"name":"X","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","name":" ","type_line":"Land"}""")]
    [InlineData("""{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504","name":false,"type_line":"Land"}""")]
    [InlineData("""{"name":"X","type_line":"Land","card_faces":[{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504"},{}]}""")]
    [InlineData("""{"name":"X","type_line":"Land","card_faces":[{"oracle_id":"00037840-6089-42ec-8c5c-281f9f474504"},{"oracle_id":"120e2b4b-afc7-4bf0-a09f-568e08f6bd8f"}]}""")]
    public async Task Invalid_card_is_neither_filed_nor_remembered_as_a_name_miss(string body)
    {
        using var live = Live();
        Reply(Named, body);
        Assert.Null(await live.GetByNameAsync("X"));
        Assert.Empty(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
        Reply(Named, Normal);
        Assert.Equal(Oracle, (await live.GetByNameAsync("X"))?.OracleId);
        Assert.Equal([Named, Named], _network.Requests);
    }

    [Theory]
    [InlineData("colors", "42")]
    [InlineData("color_identity", "false")]
    [InlineData("keywords", "{}")]
    [InlineData("finishes", "[42]")]
    [InlineData("produced_mana", "true")]
    [InlineData("prices", "[]")]
    [InlineData("prices", """{"usd":false}""")]
    [InlineData("card_faces", """[{"colors":42}]""")]
    [InlineData("card_faces", "[false]")]
    [InlineData("id", "42")]
    [InlineData("id", "\"120e2b4b-afc7-4bf0-a09f-568e08f6bd8f\"")]
    public async Task Invalid_printing_fields_are_retried_but_absent_optional_fields_are_allowed(string field, string value)
    {
        using var live = Live();
        const string minimal = $$"""{"oracle_id":"{{Oracle}}","type_line":"Artifact","name":"X"}""";
        Reply(ById, minimal[..^1] + $",\"{field}\":{value}}}");
        Assert.Null(await live.GetByScryfallIdAsync(Print));
        Assert.Empty(Directory.GetFiles(_dir, "*", SearchOption.AllDirectories));
        Reply(ById, minimal);
        Assert.Equal(Oracle, (await live.GetByScryfallIdAsync(Print))?.OracleId);
        Assert.Equal([ById, ById], _network.Requests);
    }

    [Theory]
    [InlineData(Named)]
    [InlineData(ById)]
    public async Task Opening_a_variant_preserves_the_regular_oracle_default_across_restarts(string path)
    {
        Reply(Search, Normal);
        Reply(path, Reversible);
        using var live = Live();
        Assert.Equal("regular", (await live.GetByOracleIdAsync(Oracle))?.ImageUriNormal);
        Assert.Equal("front", (await Lookup(live, path))?.ImageUriNormal);
        Assert.Equal("regular", (await live.GetByOracleIdAsync(Oracle))?.ImageUriNormal);
        using var cold = Live();
        Assert.Equal("regular", (await cold.GetByOracleIdAsync(Oracle))?.ImageUriNormal);
        Assert.Equal([Search, path], _network.Requests);
    }

    [Theory]
    [InlineData(Named, "by-name", "X")]
    [InlineData(ById, "by-scryfall", Print)]
    [InlineData(Search, "by-oracle", Oracle)]
    public async Task Failed_refresh_preserves_expired_card_and_retries_immediately(string path, string folder, string key)
    {
        using var live = Live();
        var file = Path.Combine(_dir, folder, key + ".json");
        var original = Normal.Replace(Regular, Print);
        await File.WriteAllTextAsync(file, original);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        Reply(path, $$"""{"oracle_id":"{{Oracle}}","name":null,"type_line":"Artifact"}""");
        Assert.Equal("regular", (await Lookup(live, path))?.ImageUriNormal);
        Assert.Equal(original, await File.ReadAllTextAsync(file));
        if (path != Search)
            Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "by-oracle")));
        Reply(path, $$"""{"oracle_id":"{{Oracle}}","name":"Recovered","type_line":"Artifact"}""");
        Assert.Equal("Recovered", (await Lookup(live, path))?.Name);
        Assert.Equal([path, path], _network.Requests);
    }

    [Theory]
    [InlineData(Named, "by-name", "X")]
    [InlineData(ById, "by-scryfall", Print)]
    [InlineData(Search, "by-oracle", Oracle)]
    public async Task Fresh_invalid_file_is_replaced_on_the_first_read(string path, string folder, string key)
    {
        using var live = Live();
        var file = Path.Combine(_dir, folder, key + ".json");
        await File.WriteAllTextAsync(file, path == Search ? Normal.Replace(Oracle, Print) : "[]");
        Reply(path, Reversible);
        Assert.Equal("front", (await Lookup(live, path))?.ImageUriNormal);
        using var cold = Live();
        Assert.Equal("front", (await Lookup(cold, path))?.ImageUriNormal);
        Assert.Equal([path], _network.Requests);
    }

    [Fact]
    public async Task Confirmed_rulings_miss_supersedes_a_previously_read_good_copy()
    {
        _network.Replies[Prints] = $$"""{"data":[{{Reversible}}]}""";
        _network.Replies[ById + "/rulings"] = """{"data":[{"comment":"old"}]}""";
        using var first = Live();
        Assert.Equal("old", Assert.Single(await first.GetRulingsAsync(Oracle)).Comment);
        var file = Path.Combine(_dir, "rulings", Print + ".json");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        _network.Replies.Remove(ById + "/rulings");
        using var cold = Live();
        Assert.Empty(await cold.GetRulingsAsync(Oracle));
        Assert.Equal([Prints, ById + "/rulings", Prints, ById + "/rulings"], _network.Requests);
    }

    [Fact]
    public async Task Reversible_token_is_not_offered_as_a_card()
    {
        _network.Replies[ById] = Reversible.Replace("\"type_line\":\"Artifact\"", "\"type_line\":\"Token Artifact\"");
        using var live = Live();
        var token = await live.GetByScryfallIdAsync(Print);
        Assert.NotNull(token);
        Assert.True(token.IsNonCard);
        Assert.Equal((Oracle, Print, "front"), (token.OracleId, token.ScryfallId, token.ImageUriNormal));
    }

    // The Tarkir "Regent" shape: a reversible printing of an adventure card, whose faces are its two halves.
    [Fact]
    public async Task Reversible_adventure_keeps_both_halves_under_the_regular_name()
    {
        _network.Replies[ById] = $$"""
            {"id":"{{Print}}","name":"Regent // Omen // Regent","layout":"reversible_card","card_faces":[
               {"oracle_id":"{{Oracle}}","name":"Regent","type_line":"Creature","cmc":6,"mana_cost":"{4}{U}{U}","oracle_text":"Flying","image_uris":{"normal":"front"} },
               {"oracle_id":"{{Oracle}}","name":"Omen","type_line":"Instant","cmc":6,"mana_cost":"{3}{U}","oracle_text":"Draw."}]}
            """;
        _network.Replies[Prints] = $$"""{"data":[{{_network.Replies[ById]}}]}""";
        using var live = Live();
        var card = await live.GetByScryfallIdAsync(Print);
        Assert.NotNull(card);
        Assert.Equal(("Regent // Omen", CardType.Creature, 6, "Flying\n//\nDraw."), (card.Name, card.CardTypes, card.Cmc, card.OracleText));
        Assert.Equal("Flying\n//\nDraw.", Assert.Single(await live.GetPrintingsAsync(Oracle)).OracleText);
    }

    [Fact]
    public async Task Live_picker_keeps_a_newer_reversible_printing_behind_the_default()
    {
        _network.Replies[Prints] = $$"""{"data":[{{Reversible}},{{Normal}}]}""";
        using var live = Live();
        var prints = await live.GetPrintingsAsync(Oracle);
        Assert.Equal([Regular, Print], prints.Select(p => p.ScryfallId));
        Assert.Equal("Draw.", prints[1].OracleText);
        Assert.Equal([Prints], _network.Requests);
    }

    private async Task<BulkDataService> CatalogAsync(string oracle, string prints)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"), $"[{oracle}]");
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), $"[{prints}]");
        var catalog = new BulkDataService(Live(), _network, NullLogger<BulkDataService>.Instance, _config);
        await catalog.RebuildIndexesAsync();
        return catalog;
    }

    [Theory]
    [InlineData("\"border_color\":\"gold\"")]
    [InlineData("\"oversized\":true")]
    [InlineData("\"set_type\":\"memorabilia\"")]
    [InlineData("\"set_type\":\"promo\"")]
    [InlineData("\"promo\":true")]
    public async Task A_newer_priced_special_printing_loses_to_a_regular_one_in_bulk_and_live_pickers(string special)
    {
        var recent = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","name":"X","type_line":"Artifact","set":"alt",
             "released_at":"2026-01-01","image_uris":{"normal":"special","small":"thumb"},
             "prices":{"usd":"2.00"},{{{special}}} }
            """;
        using var catalog = await CatalogAsync(Normal, $"{recent},{Normal}");
        Assert.Equal([Regular, Print], (await catalog.GetPrintingsAsync(Oracle)).Select(p => p.ScryfallId));
        Assert.Equal("special", Assert.Single(await catalog.SearchAsync("s:alt")).ImageUriNormal);
        Assert.Equal("special", (await catalog.GetByScryfallIdAsync(Print))?.ImageUriNormal);
        Assert.Empty(_network.Requests);

        _network.Replies[Prints] = $$"""{"data":[{{recent}},{{Normal}}]}""";
        using var live = Live();
        Assert.Equal([Regular, Print], (await live.GetPrintingsAsync(Oracle)).Select(p => p.ScryfallId));
        Assert.Equal([Prints], _network.Requests);
    }

    [Theory]
    [InlineData("\"border_color\":\"borderless\"", Regular)]
    [InlineData("\"frame_effects\":[\"legendary\",\"showcase\"]", Regular)]
    [InlineData("\"frame_effects\":[\"extendedart\"]", Regular)]
    [InlineData("\"set_type\":\"masterpiece\"", Regular)]
    [InlineData("\"set_type\":\"box\"", Regular)]
    // A frame effect every legend or double-faced card has is not a special frame.
    [InlineData("\"frame_effects\":[\"legendary\"],\"full_art\":true", Print)]
    public async Task A_newer_special_frame_or_bonus_sheet_printing_loses_to_a_plain_one(string mark, string expected)
    {
        var recent = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"alt","released_at":"2026-01-01",
             "image_uris":{"normal":"recent"},"prices":{"usd":"2.00"},{{{mark}}} }
            """;
        using var catalog = await CatalogAsync(Normal, $"{recent},{Normal}");
        Assert.Equal(expected, (await catalog.GetPrintingsAsync(Oracle))[0].ScryfallId);
    }

    [Fact]
    public async Task A_plain_promo_does_not_beat_a_special_frame_from_a_normal_release()
    {
        const string borderless = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","set":"bdl","border_color":"borderless",
             "released_at":"2020-01-01","image_uris":{"normal":"borderless"}}
            """;
        const string promo = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"pro","promo":true,
             "released_at":"2026-01-01","image_uris":{"normal":"promo"}}
            """;
        using var catalog = await CatalogAsync(Normal, $"{promo},{borderless}");
        Assert.Equal(Regular, (await catalog.GetPrintingsAsync(Oracle))[0].ScryfallId);
    }

    [Theory]
    [InlineData("2025-01-01", "usd", "2.00", Regular)]
    [InlineData("2024-01-01", "usd_foil", "2.00", Regular)]
    [InlineData("2025-12-31", "usd_etched", "2.00", Regular)]
    [InlineData("2023-12-31", "usd", "2.00", Print)]
    [InlineData("2016-01-01", "usd", "2.00", Print)]
    [InlineData("2025-01-01", "usd", "0.00", Print)]
    [InlineData("2025-01-01", "eur", "2.00", Print)]
    public async Task Only_a_dollar_price_within_two_years_can_displace_an_unpriced_release(
        string date, string finish, string amount, string expected)
    {
        var older = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","set":"old","released_at":"{{{date}}}",
             "image_uris":{"normal":"older"},"prices":{"{{{finish}}}":"{{{amount}}}"}}
            """;
        const string recent = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"new","released_at":"2026-01-01",
             "image_uris":{"normal":"latest"},"tcgplayer_id":101}
            """;
        using var catalog = await CatalogAsync(Normal, $"{recent},{older}");
        Assert.Equal(expected, (await catalog.GetPrintingsAsync(Oracle))[0].ScryfallId);
    }

    [Fact]
    public async Task A_card_with_no_chosen_printing_stays_on_the_oracle_records_price_and_history()
    {
        const string record = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"X","type_line":"Artifact","set":"old",
             "collector_number":"1","released_at":"2025-01-01","image_uris":{"normal":"record","small":"record-small"},
             "prices":{"usd":"8.00"}}
            """;
        const string reprint = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"new","collector_number":"2",
             "released_at":"2026-01-01","image_uris":{"normal":"reprint"},"prices":{"usd":"2.00"}}
            """;
        using var catalog = await CatalogAsync(record, $"{record},{reprint}");

        var printings = await catalog.GetPrintingsAsync(Oracle);
        Assert.Equal(Print, printings[0].ScryfallId);
        Assert.Equal(8m, (await catalog.GetByOracleIdAsync(Oracle))?.Prices.Usd);
        // The collection value history is read from this printing's price line.
        Assert.Equal(Regular, await catalog.ShownPrintingAsync(Oracle, printings, default));
    }

    [Fact]
    public async Task A_card_named_by_a_digital_printing_keeps_old_rows_while_search_shows_the_usual_one()
    {
        const string digital = $$$"""
            {"oracle_id":"{{{Oracle}}}","name":"X","type_line":"Artifact","set":"ha1","digital":true,
             "image_uris":{"normal":"digital","small":"digital-small"}}
            """;
        const string gold = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"gld","border_color":"gold",
             "released_at":"2026-01-01","image_uris":{"normal":"gold","small":"gold-small"},"prices":{"usd":"900"}}
            """;
        const string regular = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","set":"old","released_at":"2020-01-01",
             "image_uris":{"normal":"regular","small":"regular-small"},"prices":{"usd":"3"}}
            """;
        using var catalog = await CatalogAsync(digital, $"{gold},{regular}");

        var printings = await catalog.GetPrintingsAsync(Oracle);
        Assert.Equal(Regular, printings[0].ScryfallId);
        Assert.Equal(900m, (await catalog.GetByOracleIdAsync(Oracle))?.Prices.Usd);
        Assert.Equal(Print, await catalog.ShownPrintingAsync(Oracle, printings, default));
        Assert.Equal("regular", Assert.Single(await catalog.SearchAsync("t:artifact")).ImageUriNormal);
    }

    [Theory]
    [InlineData("foil")]
    [InlineData("etched")]
    public async Task A_copy_that_comes_in_nonfoil_beats_a_newer_priced_one_that_does_not(string finish)
    {
        const string nonfoil = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","set":"old","released_at":"2025-01-01",
             "finishes":["nonfoil","foil"],"image_uris":{"normal":"nonfoil"}}
            """;
        var shiny = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"new","released_at":"2026-01-01",
             "finishes":["{{{finish}}}"],"image_uris":{"normal":"shiny"},"prices":{"usd_foil":"9","usd_etched":"9"}}
            """;
        using var catalog = await CatalogAsync(Normal, $"{shiny},{nonfoil}");
        Assert.Equal(Regular, (await catalog.GetPrintingsAsync(Oracle))[0].ScryfallId);
    }

    [Fact]
    public async Task The_daily_recorder_prices_both_the_printing_a_row_with_no_pin_shows_and_the_usual_one()
    {
        const string record = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"X","type_line":"Artifact","set":"old",
             "collector_number":"1","released_at":"2025-01-01","image_uris":{"normal":"record"},"prices":{"usd":"8.00"}}
            """;
        const string reprint = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"new","collector_number":"2",
             "released_at":"2026-01-01","image_uris":{"normal":"reprint"},"prices":{"usd":"2.00"}}
            """;
        using var catalog = await CatalogAsync(record, $"{record},{reprint}");
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        await db.Database.EnsureCreatedAsync();
        var binder = new Collection("owner", "Binder");
        db.Collections.Add(binder);
        db.CollectionCards.Add(new CollectionCard(binder.Id, Oracle, null) { Quantity = 1 });
        await db.SaveChangesAsync();
        using var worker = new PriceSnapshotWorker(
            provider.GetRequiredService<IServiceScopeFactory>(), catalog, NullLogger<PriceSnapshotWorker>.Instance);

        await worker.SnapshotAsync(default);

        var recorded = await db.CardPriceSnapshots.AsNoTracking().ToDictionaryAsync(s => s.ScryfallId, s => s.Usd);
        Assert.Equal([(Regular, 8m), (Print, 2m)], recorded.OrderBy(r => r.Key).Select(r => (r.Key, r.Value!.Value)));
    }

    [Fact]
    public async Task A_card_named_by_a_digital_printing_looks_up_as_a_regular_copy_before_a_newer_reversible_one()
    {
        const string digital = $$$"""
            {"oracle_id":"{{{Oracle}}}","name":"X","type_line":"Artifact","set":"ha1","digital":true,
             "image_uris":{"normal":"digital"}}
            """;
        using var catalog = await CatalogAsync(digital, $"{Reversible},{Normal}");
        Assert.Equal("regular", (await catalog.GetByOracleIdAsync(Oracle))?.ImageUriNormal);
    }

    [Fact]
    public void Browsing_two_sets_of_one_day_takes_the_first_set_code()
    {
        var day = new DateOnly(2026, 1, 1);
        PrintingDto[] printings =
        [
            new() { ScryfallId = "b", SetCode = "bbb", SetRelease = day },
            new() { ScryfallId = "a", SetCode = "aaa", SetRelease = day },
        ];
        var sets = new HashSet<string> { "aaa", "bbb" };
        Assert.Equal("a", UsualPrinting.ForBrowse(printings, sets)?.ScryfallId);
    }

    [Fact]
    public async Task A_partner_with_no_picture_of_its_own_is_listed_on_its_usual_printing()
    {
        const string leader = """
            {"oracle_id":"00000000-0000-0000-0000-000000000001","id":"10000000-0000-0000-0000-000000000001",
             "name":"Leader","type_line":"Legendary Creature","keywords":["Partner"],"oracle_text":"Partner",
             "legalities":{"commander":"legal"},"image_uris":{"normal":"leader","small":"leader-small"}}
            """;
        const string partner = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"Partner","type_line":"Legendary Creature",
             "keywords":["Partner"],"oracle_text":"Partner","legalities":{"commander":"legal"},"set":"old"}
            """;
        const string printed = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"new","released_at":"2026-01-01",
             "image_uris":{"normal":"printed","small":"printed-small"}}
            """;
        using var catalog = await CatalogAsync($"{leader},{partner}", $"{printed},{leader}");

        var found = await catalog.SearchPartnersAsync(
            Guid.Parse("00000000-0000-0000-0000-000000000001"), false, null, 10, 0, default);

        var card = Assert.Single(found.Cards);
        Assert.Equal(("new", "printed-small"), (card.SetCode, card.ImageUriSmall));
    }

    [Fact]
    public async Task With_only_special_editions_a_playable_promo_beats_a_newer_gold_card()
    {
        const string promo = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","set":"pro","promo":true,
             "released_at":"2020-01-01","image_uris":{"normal":"promo"}}
            """;
        const string gold = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"gld","border_color":"gold",
             "released_at":"2026-01-01","image_uris":{"normal":"gold"}}
            """;
        using var catalog = await CatalogAsync(Normal, $"{gold},{promo}");
        Assert.Equal([Regular, Print], (await catalog.GetPrintingsAsync(Oracle)).Select(p => p.ScryfallId));
    }

    // The oracle printing has no thumbnail, so a search without a set will use the reprint.
    private const string Original = $$$"""
        {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"Dawn // Dusk","layout":"transform",
         "type_line":"Artifact // Creature","set":"old","collector_number":"7","released_at":"2020-01-01",
         "finishes":["nonfoil","foil"],"prices":{"usd":"8.50","usd_foil":"12.00"},"tcgplayer_id":101,
         "card_faces":[
           {"image_uris":{"normal":"old-front","large":"old-large","art_crop":"old-art"}},
           {"image_uris":{"normal":"old-back"}}]}
        """;
    private const string Reprint = $$$"""
        {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","name":"Dawn // Dusk","layout":"transform",
         "type_line":"Artifact // Creature","set":"new","set_name":"New Set","set_type":"expansion",
         "collector_number":"31","released_at":"2025-01-01",
         "finishes":["nonfoil"],"prices":{"usd":"1.25"},"tcgplayer_id":202,
         "artist":"New Artist","flavor_text":"New flavor",
         "card_faces":[
           {"image_uris":{"normal":"new-front","small":"new-small","large":"new-large","art_crop":"new-art"}},
           {"image_uris":{"normal":"new-back"}}]}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latest_browse_shows_the_selected_sets_printing_even_when_a_newer_promo_exists(bool hasThumbnail)
    {
        // A release needs 50 Commander-legal cards. The first also serves as the commander.
        var others = string.Join(",", Enumerable.Range(1, 49).Select(i => $$$"""
            {"oracle_id":"00000000-0000-0000-0000-{{{i:D12}}}","id":"10000000-0000-0000-0000-{{{i:D12}}}",
             "name":"Other {{{i}}}","type_line":"Creature","legalities":{"commander":"legal"},
             "set":"new","set_type":"expansion","released_at":"2025-01-01","image_uris":{"normal":"other"}}
            """));
        var images = hasThumbnail ? """{"normal":"old-front","small":"old-small"}""" : "{}";
        var original = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"Dawn // Dusk","type_line":"Artifact // Creature",
             "set":"old","legalities":{"commander":"legal"},"prices":{"usd_foil":"12"},"image_uris":{{{images}}} }
            """;
        const string promo = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"20000000-0000-0000-0000-000000000001","set":"prm","set_type":"promo",
             "released_at":"2026-01-01","image_uris":{"normal":"promo","small":"promo-small"},"prices":{"usd":"99"}}
            """;
        // Lower collector number than 31, so the old date/code/number sort put this promo first.
        const string variant = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"20000000-0000-0000-0000-000000000002","set":"new","set_type":"expansion",
             "collector_number":"1","promo":true,"border_color":"borderless","image_uris":{"normal":"variant"}}
            """;
        using var catalog = await CatalogAsync($"{original},{others}", $"{original},{Reprint},{variant},{promo},{others}");
        var browse = new CandidateBrowseService(catalog, null!);

        var page = await browse.BrowseAsync("00000000-0000-0000-0000-000000000001", "Dawn", "latest", null, null, null, null, null, 30, 0, default);

        var row = Assert.Single(page.Cards);
        Assert.Equal((Print, "NEW", "New Set"), (row.ScryfallId, row.SetCode, row.SetName));
        var card = row.Card;
        Assert.Equal(Print, card.ScryfallId);
        Assert.Equal(("new", "31"), (card.SetCode, card.CollectorNumber));
        Assert.Equal(("new-small", "new-front", "new-large"), (card.ImageUriSmall, card.ImageUriNormal, card.ImageUriLarge));
        Assert.Equal(("new-back", "new-art"), (card.ImageUriNormalBack, card.ImageUriArtCrop));
        Assert.Equal(("New Artist", "New flavor"), (card.Artist, card.FlavorText));
        Assert.Equal(1.25m, card.Prices?.Usd);
        Assert.Equal(202, card.Prices?.TcgplayerId);
        Assert.Null(card.Prices?.UsdFoil);
        Assert.Equal(["nonfoil"], card.Finishes);
        Assert.Empty(_network.Requests);
    }

    [Fact]
    public async Task Unscoped_browse_takes_no_price_or_back_from_the_default_when_the_newest_printing_has_none()
    {
        const string commander = """
            {"oracle_id":"00000000-0000-0000-0000-000000000001","id":"10000000-0000-0000-0000-000000000001",
             "name":"Other","type_line":"Creature","legalities":{"commander":"legal"},"image_uris":{"normal":"other"}}
            """;
        const string original = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Regular}}}","name":"Dawn // Dusk","layout":"transform",
             "type_line":"Artifact // Creature","set":"old","released_at":"2020-01-01",
             "legalities":{"commander":"legal"},"prices":{"usd":"8.50"},
             "card_faces":[
               {"image_uris":{"normal":"old-front","small":"old-small"}},
               {"image_uris":{"normal":"old-back"}}]}
            """;
        const string newest = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"alt","released_at":"2026-01-01",
             "image_uris":{"normal":"alt-front","small":"alt-small"}}
            """;
        using var catalog = await CatalogAsync($"{original},{commander}", $"{original},{newest},{commander}");
        var browse = new CandidateBrowseService(catalog, null!);

        var page = await browse.BrowseAsync("00000000-0000-0000-0000-000000000001", "Dawn", null, null, null, null, null, null, 30, 0, default);

        var row = Assert.Single(page.Cards);
        Assert.Equal((Print, "alt-front"), (row.ScryfallId, row.Card.ImageUriNormal));
        Assert.Null(row.Card.Prices);
        Assert.Null(row.Card.ImageUriNormalBack);
    }

    [Fact]
    public async Task Deck_rows_keep_the_saved_pin_separate_from_the_printing_shown_on_both_faces()
    {
        using var catalog = await CatalogAsync(Original, $"{Original},{Reprint}");
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("owner", "Deck", isDeck: true);
        deck.Cards.Add(new CollectionCard(deck.Id, Oracle, Print));
        deck.Cards.Add(new CollectionCard(deck.Id, Oracle, null));
        db.Collections.Add(deck);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var collections = new CollectionService(db, catalog, new CardHistoryService(db));
        var result = await collections.GetDeckAsync(deck.Id, "owner");
        Assert.NotNull(result);
        var pinned = Assert.Single(result.Cards, row => row.ScryfallId == Print).CardDetails;
        var unpinned = Assert.Single(result.Cards, row => row.ScryfallId is null).CardDetails;
        Assert.NotNull(pinned);
        Assert.NotNull(unpinned);
        Assert.Equal(
            (Print, "new", "31", "new-front", "new-back"),
            (pinned.ScryfallId, pinned.SetCode, pinned.CollectorNumber, pinned.ImageUriNormal, pinned.ImageUriNormalBack));
        Assert.Equal(
            (Regular, "old", "7", "old-front", "old-back"),
            (unpinned.ScryfallId, unpinned.SetCode, unpinned.CollectorNumber, unpinned.ImageUriNormal, unpinned.ImageUriNormalBack));
        Assert.Equal(1.25m, pinned.Prices?.Usd);
        Assert.Equal(8.50m, unpinned.Prices?.Usd);
        Assert.Equal(["nonfoil"], pinned.Finishes);
        Assert.Equal(["nonfoil", "foil"], unpinned.Finishes);
        // The card's record and its printing entry hold one string for the id, not one each.
        var prints = await catalog.GetPrintingsAsync(Oracle);
        Assert.Same(Assert.Single(prints, p => p.ScryfallId == Regular).ScryfallId, unpinned.ScryfallId);
        Assert.Empty(_network.Requests);
    }

    [Fact]
    public async Task Set_search_keeps_prices_faces_and_finishes_together_for_each_printing()
    {
        using var catalog = await CatalogAsync(Original, $"{Original},{Reprint}");

        var original = Assert.Single(await catalog.SearchAsync("s:old"));
        Assert.Equal(("old", "7"), (original.SetCode, original.CollectorNumber));
        Assert.Equal(("old-front", "old-back", "old-art"), (original.ImageUriNormal, original.ImageUriNormalBack, original.ImageUriArtCrop));
        Assert.Equal(["nonfoil", "foil"], original.Finishes);
        Assert.Equal(8.50m, original.Prices.Usd);
        Assert.Equal(12m, original.Prices.UsdFoil);
        Assert.Equal(101, original.Prices.TcgplayerId);

        var reprint = Assert.Single(await catalog.SearchAsync("s:new"));
        Assert.Equal(("new", "31"), (reprint.SetCode, reprint.CollectorNumber));
        Assert.Equal(("new-front", "new-back"), (reprint.ImageUriNormal, reprint.ImageUriNormalBack));
        Assert.Equal(["nonfoil"], reprint.Finishes);
        Assert.Equal(1.25m, reprint.Prices.Usd);
        Assert.Null(reprint.Prices.UsdFoil);
        Assert.Equal(202, reprint.Prices.TcgplayerId);
        Assert.Equal(("new-small", "new-large", "new-art"), (reprint.ImageUriSmall, reprint.ImageUriLarge, reprint.ImageUriArtCrop));
    }

    [Fact]
    public async Task Set_search_returns_no_price_for_an_unlisted_printing_of_a_priced_card()
    {
        const string unlisted = $$$"""
            {"oracle_id":"{{{Oracle}}}","id":"{{{Print}}}","set":"alt","finishes":["foil"],
             "card_faces":[{"image_uris":{"normal":"alt-front"}},{"image_uris":{"normal":"alt-back"}}]}
            """;
        using var catalog = await CatalogAsync(Original, $"{Original},{unlisted}");

        var hit = DomainMapper.ToDeckCard(Assert.Single(await catalog.SearchAsync("s:alt")));
        Assert.Equal(("alt", "alt-front"), (hit.SetCode, hit.ImageUriNormal));
        Assert.Null(hit.Prices);
    }

    [Fact]
    public async Task Search_takes_price_and_both_faces_from_the_printing_that_supplies_a_missing_thumbnail()
    {
        using var catalog = await CatalogAsync(Original, $"{Original},{Reprint}");

        var hit = Assert.Single(await catalog.SearchAsync("Dawn"));
        Assert.Equal(("new", "new-small", "new-front"), (hit.SetCode, hit.ImageUriSmall, hit.ImageUriNormal));
        Assert.Equal(1.25m, hit.Prices.Usd);
        Assert.Null(hit.Prices.UsdFoil);
        Assert.Equal(("new-back", "new-art"), (hit.ImageUriNormalBack, hit.ImageUriArtCrop));
    }

    [Fact]
    public async Task Bulk_picker_and_search_keep_regular_default_and_offer_the_exact_reversible_print()
    {
        using var catalog = await CatalogAsync(Normal, $"{Reversible},{Normal}");
        var prints = await catalog.GetPrintingsAsync(Oracle);
        Assert.Equal([Regular, Print], prints.Select(p => p.ScryfallId));
        Assert.Equal("regular", (await catalog.GetLocalByOracleIdAsync(Oracle))?.ImageUriNormal);
        Assert.Equal("regular", (await catalog.GetByNameAsync("X"))?.ImageUriNormal);
        // Another site's list writes the printing's own name.
        Assert.Equal("X", (await catalog.GetLocalByNameAsync("X // X"))?.Name);
        Assert.Equal("regular", (await catalog.GetByNameAsync("X // X"))?.ImageUriNormal);
        var pinned = await catalog.GetByScryfallIdAsync(Print);
        Assert.Equal(("X", "front", "back"), (pinned?.Name, pinned?.ImageUriNormal, pinned?.ImageUriNormalBack));
        Assert.Equal(("rev", "42", "front", "back"), (prints[1].SetCode, prints[1].CollectorNumber, prints[1].ImageUriNormal, prints[1].ImageUriNormalBack));
        Assert.Equal(["foil"], prints[1].Finishes);
        Assert.Equal(3.75m, prints[1].Prices?.UsdFoil);
        var hit = Assert.Single(await catalog.SearchAsync("s:rev"));
        Assert.Equal((Oracle, "front", "42"), (hit.OracleId, hit.ImageUriNormal, hit.CollectorNumber));
        Assert.Equal(("rev", "back"), (hit.SetCode, hit.ImageUriNormalBack));
        Assert.Equal(["foil"], hit.Finishes);
        Assert.Equal(3.75m, hit.Prices.UsdFoil);
        Assert.Empty(_network.Requests);
    }

    // An array file cut off part-way fails that file's read; the cards read before it still load.
    [Fact]
    public async Task Cut_off_printing_array_after_a_reversible_row_still_loads_the_cards()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"), $"[{Normal}]");
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), $"[{Reversible},{{\"id\":");
        using var catalog = new BulkDataService(Live(), _network, NullLogger<BulkDataService>.Instance, _config);
        await catalog.RebuildIndexesAsync();
        Assert.Equal("regular", (await catalog.GetLocalByNameAsync("X"))?.ImageUriNormal);
        Assert.Empty(_network.Requests);
    }

    [Fact]
    public async Task Scan_and_binder_add_and_import_keep_the_selected_printing()
    {
        using var catalog = await CatalogAsync(Normal, $"{Reversible},{Normal}");
        const string response = """
            {"content":[{"type":"text","text":"{\"cardName\":\"X\",\"collectorNumber\":\"42\",\"setName\":null}"}],"stop_reason":"end_turn"}
            """;
        var scanner = new CardVisionService(
            AnthropicStopReasonTests.Answer(response),
            TestModels.Options,
            catalog,
            NullLogger<CardVisionService>.Instance);
        var scan = await scanner.IdentifyCardAsync(TestImages.ScanFrame, CancellationToken.None);
        Assert.True(scan.Verified);
        Assert.Equal((Oracle, Print, "rev", "42"), (scan.OracleId, scan.ScryfallId, scan.SetCode, scan.CollectorNumber));

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new MtgEngineDbContext(new DbContextOptionsBuilder<MtgEngineDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var binder = new Collection("owner", "Binder");
        db.Collections.Add(binder);
        await db.SaveChangesAsync();
        var history = new CardHistoryService(db);
        var collections = new CollectionService(db, catalog, history);
        var added = await collections.AddCardToCollectionAsync(
            binder.Id,
            "owner",
            new AddCardToCollectionRequest(Oracle, scan.ScryfallId, Quantity: 0, QuantityFoil: 1));
        Assert.Equal("front", added.Card.CardDetails?.ImageUriNormal);
        Assert.Equal(Print, added.Card.CardDetails?.ScryfallId);
        Assert.Equal(3.75m, added.Card.PriceUsdFoilAtAdd);
        db.ChangeTracker.Clear();

        var importer = new CollectionImportService(db, catalog, history, TimeProvider.System, NullLogger<CollectionImportService>.Instance);
        var csv = Encoding.UTF8.GetBytes("Quantity,Name,Finish,Edition Code,Collector Number\n2,X,Foil,rev,42\n");
        using var input = new MemoryStream(csv);
        var preview = await importer.PreviewAsync(binder.Id, "owner", input, csv.Length, null, default);
        var match = Assert.Single(preview.Rows);
        Assert.Equal(Print, match.Match?.ScryfallId);
        var request = new CollectionImportRequest([new CollectionImportLine(match.Match!.ScryfallId, match.Language, match.Finish, match.Quantity)]);
        await importer.ApplyAsync(await importer.PlanAsync(binder.Id, "owner", request, default), "owner", default);
        var row = await db.CollectionCards.AsNoTracking().SingleAsync();
        Assert.Equal((Oracle, Print, 2), (row.OracleId, row.ScryfallId, row.QuantityFoil));
        Assert.Empty(_network.Requests);
    }
}

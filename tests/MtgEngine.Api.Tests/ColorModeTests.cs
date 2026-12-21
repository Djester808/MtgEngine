using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

public sealed class ColorModeTests
{
    // The same contract as mtg-client/src/app/utils/color-cases.json. C denotes an empty identity.
    private sealed record Table(string[] Identities, string[] Modes, string[][] Cases);
    private static readonly Table Matrix = JsonSerializer.Deserialize<Table>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "color-cases.json")), JsonSerializerOptions.Web)!;

    private static string[] Pips(string id) => id == "C" ? [] : id.Select(c => c.ToString()).ToArray();

    private static IEnumerable<(string Picks, string? Mode, string[] Expected)> Cases()
    {
        yield return ("G", null, ["G"]);
        foreach (var row in Matrix.Cases)
            for (var i = 0; i < Matrix.Modes.Length; i++)
                yield return (row[0], Matrix.Modes[i], row[i + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Binder_filters_the_whole_identity_before_paging()
    {
        var binder = new CollectionDetailDto
        {
            Cards = Matrix.Identities.Select(id => new CollectionCardDto
            {
                OracleId = id,
                Quantity = 1,
                CardDetails = new CardDto { Name = id, ColorIdentity = Pips(id).Select(Enum.Parse<ManaColorDto>).ToArray() }
            }).ToArray()
        };
        foreach (var (picks, mode, expected) in Cases())
        {
            var json = JsonSerializer.Serialize(new { colors = picks.Select(c => c.ToString()), colorMode = mode });
            var query = JsonSerializer.Deserialize<CollectionPageQuery>(json, JsonSerializerOptions.Web)!;
            var page = CollectionReadService.Project(binder, query);
            Assert.Equal(expected.Order(), page.Cards.Select(c => c.OracleId).Order());
        }
    }

    [Fact]
    public async Task Search_and_set_choices_follow_the_same_identity_table()
    {
        // One printing per set makes both responses independently observable.
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            var cards = Matrix.Identities.Select(name => JsonSerializer.Serialize(new
            {
                oracle_id = Guid.NewGuid(),
                id = Guid.NewGuid(),
                name,
                lang = "en",
                type_line = "Creature",
                color_identity = Pips(name),
                set = "s" + name.ToLowerInvariant(),
                set_name = "Set " + name,
                set_type = "expansion",
                collector_number = "1",
                released_at = "2026-01-01",
                rarity = "rare",
                image_uris = new { small = "https://img.invalid/s.jpg", normal = "https://img.invalid/n.jpg" }
            })).ToArray();
            foreach (var file in new[] { "oracle_cards.json", "default_cards.json" })
                await File.WriteAllLinesAsync(Path.Combine(dir.FullName, file), cards);
            using var api = new ApiFactory(("BulkData:Directory", dir.FullName));
            using var client = api.Client();
            await api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();
            await api.AddUserAsync("picker");
            var login = await client.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "picker", password = ApiFactory.Password }));
            var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            foreach (var (picks, mode, expected) in Cases())
            {
                var query = "?q=c:" + picks.ToLowerInvariant() + (mode is null ? "" : "&colorMode=" + mode);
                var search = await client.SendAsync(ApiFactory.Get("/api/cards/search" + query, token));
                search.EnsureSuccessStatusCode();
                var results = await search.Content.ReadFromJsonAsync<JsonElement[]>();
                Assert.Equal(expected.Order(), results!.Select(c => c.GetProperty("name").GetString()).Order());
                var sets = await client.SendAsync(ApiFactory.Get("/api/cards/sets" + query, token));
                sets.EnsureSuccessStatusCode();
                var choices = await sets.Content.ReadFromJsonAsync<SetSummaryDto[]>();
                Assert.Equal(expected.Select(id => "S" + id).Order(), choices!.Select(s => s.Code).Order());
            }
            foreach (var endpoint in new[] { "search", "sets" })
            {
                var bad = await client.SendAsync(ApiFactory.Get($"/api/cards/{endpoint}?q=c:g&colorMode=any", token));
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

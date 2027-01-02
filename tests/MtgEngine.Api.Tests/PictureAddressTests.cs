using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Scryfall's JPEG addresses end after 2027-01-01 (#1290). Card data, saved covers and cached answers
/// that still hold one leave the API with the WebP address. No test asks Scryfall for a picture.
/// </summary>
public sealed class PictureAddressTests : IDisposable
{
    private const string Card = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Oracle = "021b91ea-18d8-4b50-97da-dd003380cd68";
    private const string OldArt = "https://cards.scryfall.io/art_crop/front/0/0/" + Card + ".jpg?1562";
    private const string NewArt = "https://cards.scryfall.io/art/front/0/0/" + Card + ".webp?1562";

    private readonly string _dir = Directory.CreateTempSubdirectory("picture-addresses-").FullName;
    private readonly ApiFactory _api;
    private readonly HttpClient _http;
    private string? _token;

    public PictureAddressTests()
    {
        _api = new ApiFactory(("BulkData:Directory", _dir), ("ScryfallCache:Directory", Path.Combine(_dir, "cache")));
        _http = _api.Client();
    }

    private static string Old(string size, string side) =>
        $"https://cards.scryfall.io/{size}/{side}/0/0/{Card}.{(size == "png" ? "png" : "jpg")}?1562";

    private static string New(string size, string side) => $"https://cards.scryfall.io/{size}/{side}/0/0/{Card}.webp?1562";

    private sealed record TokenBody(string Token);

    private static async Task<string> LoginAsync(ApiFactory api, HttpClient http)
    {
        await api.AddUserAsync("Painter");
        var response = await http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Painter", password = ApiFactory.Password }));
        return (await response.Content.ReadFromJsonAsync<TokenBody>())!.Token;
    }

    private static async Task<JsonElement> SendAsync(HttpClient http, string token, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null) =>
        await SendAsync(_http, _token ??= await LoginAsync(_api, _http), method, path, body);

    [Theory]
    [InlineData("small", "thumb")]
    [InlineData("normal", "grid")]
    [InlineData("large", "display")]
    [InlineData("png", "display")]
    [InlineData("art_crop", "art")]
    [InlineData("border_crop", "crop")]
    public void Each_old_size_becomes_its_webp_size_and_keeps_host_side_card_and_number(string old, string current)
    {
        Assert.Equal(New(current, "front"), ScryfallPictures.Current(Old(old, "front")));
        Assert.Equal(New(current, "back").Replace("?1562", ""), ScryfallPictures.Current(Old(old, "back").Replace("?1562", "")));
    }

    [Theory]
    [InlineData(NewArt)]
    [InlineData("https://cards.scryfall.io/soon.webp")]
    [InlineData("https://errors.scryfall.com/soon.jpg")]
    [InlineData("https://images.example.test/art_crop/front/0/0/" + Card + ".jpg?1562")]
    [InlineData("https://images.example.test/?from=" + OldArt)]
    [InlineData("https://cardsxscryfall.io/art_crop/front/0/0/" + Card + ".jpg?1562")]
    [InlineData("https://cards.scryfallxio/art_crop/front/0/0/" + Card + ".jpg?1562")]
    [InlineData("https://cards.scryfall.io/art_crop/front/0/0/" + Card + ".jpg.exe")]
    [InlineData("https://cards.scryfall.io/art_crop/front/" + Card + ".jpg")]
    public void Any_other_address_is_left_alone(string address) => Assert.Equal(address, ScryfallPictures.Current(address));

    private static Dictionary<string, string> OldKeys(string side) => new()
    {
        ["small"] = Old("small", side),
        ["normal"] = Old("normal", side),
        ["large"] = Old("large", side),
        ["png"] = Old("png", side),
        ["art_crop"] = Old("art_crop", side),
        ["border_crop"] = Old("border_crop", side),
    };

    // Its own number shows that the value came from the new key and was not built from the old one.
    private static Dictionary<string, string> NewKeys(string side) => new()
    {
        ["thumb"] = New("thumb", side) + "9",
        ["grid"] = New("grid", side) + "9",
        ["display"] = New("display", side) + "9",
        ["art"] = New("art", side) + "9",
        ["crop"] = New("crop", side) + "9",
    };

    private static Dictionary<string, string> Keys(string keys, string side) => keys switch
    {
        "old" => OldKeys(side),
        "new" => NewKeys(side),
        _ => OldKeys(side).Concat(NewKeys(side)).ToDictionary(),
    };

    private static JsonElement CardJson(string layout, string keys, bool perFace) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["id"] = Card,
        ["oracle_id"] = Oracle,
        ["name"] = "Front // Back",
        ["layout"] = layout,
        ["type_line"] = "Instant",
        ["lang"] = "en",
        ["set"] = "tst",
        ["set_name"] = "Test",
        ["card_faces"] = perFace
            ? new object[] { new { name = "Front", image_uris = Keys(keys, "front") }, new { name = "Back", image_uris = Keys(keys, "back") } }
            : [new { name = "Front" }, new { name = "Back" }],
        [perFace ? "unused" : "image_uris"] = Keys(keys, "front"),
    });

    private static void AssertPictures(JsonElement shown, string keys, bool perFace)
    {
        var number = keys == "old" ? "" : "9";
        Assert.Equal(New("thumb", "front") + number, shown.GetProperty("imageUriSmall").GetString());
        Assert.Equal(New("grid", "front") + number, shown.GetProperty("imageUriNormal").GetString());
        Assert.Equal(New("display", "front") + number, shown.GetProperty("imageUriLarge").GetString());
        Assert.Equal(perFace ? New("grid", "back") + number : null, shown.GetProperty("imageUriNormalBack").GetString());
    }

    [Theory]
    [InlineData("transform", "old", true)]
    [InlineData("transform", "new", true)]
    [InlineData("transform", "both", true)]
    [InlineData("split", "old", false)]
    [InlineData("split", "new", false)]
    [InlineData("split", "both", false)]
    public async Task A_card_and_its_printings_show_the_webp_pictures(string layout, string keys, bool perFace)
    {
        string[] lines = [CardJson(layout, keys, perFace).GetRawText()];
        await File.WriteAllLinesAsync(Path.Combine(_dir, "oracle_cards.json"), lines);
        await File.WriteAllLinesAsync(Path.Combine(_dir, "default_cards.json"), lines);
        await _api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();

        var card = await SendAsync(HttpMethod.Get, $"/api/cards/{Oracle}");
        AssertPictures(card, keys, perFace);
        Assert.Equal(New("art", "front") + (keys == "old" ? "" : "9"), card.GetProperty("imageUriArtCrop").GetString());
        var printings = await SendAsync(HttpMethod.Get, $"/api/cards/{Oracle}/printings");
        AssertPictures(Assert.Single(printings.EnumerateArray()), keys, perFace);
    }

    // The catalogue does not index these, so the reader of a printing is asked directly.
    [Theory]
    [InlineData("token", false)]
    [InlineData("double_faced_token", true)]
    [InlineData("art_series", true)]
    public void A_token_and_an_art_card_keep_their_picture_when_the_old_keys_are_gone(string layout, bool perFace)
    {
        var printing = ScryfallPrintingMapper.Parse(CardJson(layout, "new", perFace));

        Assert.NotNull(printing);
        AssertPictures(JsonSerializer.SerializeToElement(printing.Value.Dto, JsonSerializerOptions.Web), "new", perFace);
    }

    [Fact]
    public void A_picture_of_the_whole_card_wins_over_the_pictures_of_its_faces()
    {
        var printing = ScryfallPrintingMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            id = Card,
            image_uris = new { grid = "whole" },
            card_faces = new[] { new { image_uris = new { grid = "front" } }, new { image_uris = new { grid = "back" } } },
        }));

        Assert.NotNull(printing);
        Assert.Equal(("whole", null), (printing.Value.Dto.ImageUriNormal, printing.Value.Dto.ImageUriNormalBack));
    }

    [Fact]
    public void A_card_without_pictures_or_faces_is_passed_over() =>
        Assert.Null(ScryfallPrintingMapper.Parse(JsonSerializer.SerializeToElement(new { id = Card, card_faces = (object[]?)null })));

    [Fact]
    public void A_placeholder_picture_is_passed_on_as_it_is()
    {
        const string soon = "https://cards.scryfall.io/soon.webp";
        var printing = ScryfallPrintingMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            id = Card,
            image_uris = new { thumb = soon, grid = soon, display = soon, art = soon },
        }));

        Assert.NotNull(printing);
        Assert.Equal((soon, soon, soon, soon),
            (printing.Value.Dto.ImageUriSmall, printing.Value.Dto.ImageUriNormal, printing.Value.Dto.ImageUriLarge, printing.Value.ImageUriArtCrop));
    }

    private static Task SaveOldCoverAsync(ApiFactory api, Guid id) =>
        api.WithDbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE Collections SET CoverUri = {OldArt} WHERE Id = {id}"));

    private static Task<string?> StoredAsync(ApiFactory api, Guid id) =>
        api.WithDbAsync(db => db.Database.SqlQuery<string?>($"SELECT CoverUri AS Value FROM Collections WHERE Id = {id}").SingleAsync());

    [Fact]
    public async Task A_cover_saved_before_the_change_leaves_every_read_as_the_new_address()
    {
        var binder = (await SendAsync(HttpMethod.Post, "/api/collections", new { name = "Binder" })).GetProperty("id").GetGuid();
        var deck = (await SendAsync(HttpMethod.Post, "/api/decks", new { name = "Deck" })).GetProperty("id").GetGuid();
        var post = (await SendAsync(HttpMethod.Post, "/api/forum", new { deckId = deck })).GetProperty("id").GetGuid();
        await SaveOldCoverAsync(_api, binder);
        await SaveOldCoverAsync(_api, deck);

        static string? Cover(JsonElement row, string name = "coverUri") => row.GetProperty(name).GetString();
        Assert.Equal(NewArt, Cover(Assert.Single((await SendAsync(HttpMethod.Get, "/api/collections")).EnumerateArray())));
        Assert.Equal(NewArt, Cover(await SendAsync(HttpMethod.Get, $"/api/collections/{binder}")));
        Assert.Equal(NewArt, Cover(Assert.Single((await SendAsync(HttpMethod.Get, "/api/decks")).EnumerateArray())));
        Assert.Equal(NewArt, Cover(await SendAsync(HttpMethod.Get, $"/api/decks/{deck}")));
        Assert.Equal(NewArt, Cover(await SendAsync(HttpMethod.Get, $"/api/forum/{post}"), "deckCoverUri"));
        var profile = await SendAsync(HttpMethod.Get, "/api/users/Painter");
        Assert.Equal(NewArt, Cover(Assert.Single(profile.GetProperty("recentlyActive").EnumerateArray())));
        // Reading changes nothing in the database.
        Assert.Equal(OldArt, await StoredAsync(_api, deck));
    }

    [Theory]
    [InlineData("collections")]
    [InlineData("decks")]
    public async Task A_cover_sent_in_either_form_is_accepted_and_kept_as_the_new_address(string resource)
    {
        var created = await SendAsync(HttpMethod.Post, $"/api/{resource}", new { name = "Covered", coverUri = OldArt });
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(NewArt, created.GetProperty("coverUri").GetString());
        Assert.Equal(NewArt, await StoredAsync(_api, id));

        var other = New("grid", "back");
        var changed = await SendAsync(HttpMethod.Put, $"/api/{resource}/{id}", new { name = "Covered", coverUri = other });
        Assert.Equal(other, changed.GetProperty("coverUri").GetString());
        changed = await SendAsync(HttpMethod.Put, $"/api/{resource}/{id}", new { name = "Covered", coverUri = OldArt });
        Assert.Equal(NewArt, changed.GetProperty("coverUri").GetString());
        Assert.Equal(NewArt, await StoredAsync(_api, id));
    }

    [Theory]
    [InlineData("collections", OldArt)]
    [InlineData("collections", NewArt)]
    [InlineData("decks", OldArt)]
    [InlineData("decks", NewArt)]
    public async Task A_rename_may_send_back_either_form_of_a_saved_old_cover(string resource, string echoed)
    {
        // Under another picture host only the saved cover passes, so a 400 here means it was not recognised.
        using var api = new ApiFactory(("Scryfall:ImageHost", "images.example.test"));
        using var http = api.Client();
        var token = await LoginAsync(api, http);
        var id = (await SendAsync(http, token, HttpMethod.Post, $"/api/{resource}", new { name = "Before" })).GetProperty("id").GetGuid();
        await SaveOldCoverAsync(api, id);

        var renamed = await SendAsync(http, token, HttpMethod.Put, $"/api/{resource}/{id}", new { name = "After", coverUri = echoed });

        Assert.Equal("After", renamed.GetProperty("name").GetString());
        Assert.Equal(NewArt, renamed.GetProperty("coverUri").GetString());
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
        Directory.Delete(_dir, recursive: true);
    }
}

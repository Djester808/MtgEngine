using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// #121: a card's language is one of Scryfall's codes. The client reads the list from
/// <c>GET /api/collections/languages</c>; adding a card or editing its metadata maps an alias to
/// its code and answers 400 for anything else. Only the card catalogue is faked.
/// </summary>
public sealed class CollectionLanguageEndpointTests : IDisposable
{
    private const string Bolt = "00037840-6089-42ec-8c5c-281f9f474504";

    private readonly ApiFactory _api = new();
    private readonly AiFakes.Cards _cards = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private string? _token;

    public CollectionLanguageEndpointTests()
    {
        _cards.ById[Bolt] = new CardDefinition { OracleId = Bolt, Name = "Lightning Bolt", SetCode = "lea" };
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_cards);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    [Fact]
    public async Task The_language_list_is_every_scryfall_code_once_with_its_name()
    {
        var response = await SendAsync("GET", "/api/collections/languages");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var languages = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Select(l => $"{l.GetProperty("code").GetString()}={l.GetProperty("name").GetString()}").ToArray();
        Assert.Equal(
        [
            "en=English", "ja=Japanese", "de=German", "fr=French", "it=Italian", "es=Spanish", "pt=Portuguese",
            "ko=Korean", "ru=Russian", "zhs=Chinese", "zht=Traditional Chinese", "he=Hebrew", "la=Latin",
            "grc=Ancient Greek", "ar=Arabic", "sa=Sanskrit", "ph=Phyrexian", "qya=Quenya", "dw=Dwarvish", "tlh=Klingon",
        ], languages);
    }

    [Fact]
    public async Task Adding_a_card_stores_the_code_an_alias_stands_for()
    {
        var collection = await CreateAsync();

        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Bolt, quantity = 1, language = "JP" });

        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        Assert.Equal("ja", (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("language").GetString());
    }

    [Fact]
    public async Task Adding_a_card_under_the_longest_alias_stores_its_code()
    {
        var collection = await CreateAsync();

        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Bolt, quantity = 1, language = "Portuguese (Brazil)" });

        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        Assert.Equal("pt", (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("language").GetString());
    }

    [Fact]
    public async Task Adding_a_card_in_an_unknown_language_is_a_400_and_adds_nothing()
    {
        var collection = await CreateAsync();

        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Bolt, quantity = 1, language = "xx" });

        Assert.Equal(HttpStatusCode.BadRequest, add.StatusCode);
        Assert.Equal(0, await _api.WithDbAsync(db => Task.FromResult(db.CollectionCards.Count())));
    }

    [Fact]
    public async Task Editing_metadata_to_an_unknown_language_is_a_400_and_an_alias_stores_its_code()
    {
        var collection = await CreateAsync();
        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Bolt, quantity = 1 });
        var row = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var path = $"/api/collections/{collection}/cards/{row}/metadata";

        var unknown = await SendAsync("PUT", path, new { language = "xx", tags = Array.Empty<string>() });
        var alias = await SendAsync("PUT", path, new { language = "kr", tags = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.True(alias.IsSuccessStatusCode, alias.StatusCode.ToString());
        Assert.Equal("ko", await _api.WithDbAsync(db => Task.FromResult(db.CollectionCards.Single().Language)));
    }

    private async Task<Guid> CreateAsync()
    {
        var response = await SendAsync("POST", "/api/collections", new { name = "Binder" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private sealed record TokenBody(string Token);

    private async Task<HttpResponseMessage> SendAsync(string method, string path, object? body = null)
    {
        if (_token is null)
        {
            await _api.AddUserAsync("Languages");
            var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Languages", password = ApiFactory.Password }));
            _token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return await _http.SendAsync(request);
    }
}

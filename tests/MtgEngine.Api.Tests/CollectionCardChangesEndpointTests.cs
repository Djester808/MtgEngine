using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>
/// #115: a card change answers with what the collection page shows, so the client needs no
/// refetch. Each test makes the change through the real pipeline and then asks
/// <c>POST .../query</c> for the page: the summary the change returned must equal the page's
/// whole-collection totals. Only the card catalogue is faked (two priced cards in two sets).
/// </summary>
public sealed class CollectionCardChangesEndpointTests : IDisposable
{
    private const string Bolt = "00037840-6089-42ec-8c5c-281f9f474504";
    private const string Ring = "6ad8011d-3471-4369-9d68-b264cc027487";

    private readonly ApiFactory _api = new();
    private readonly AiFakes.Cards _cards = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private string? _token;

    public CollectionCardChangesEndpointTests()
    {
        _cards.ById[Bolt] = new CardDefinition { OracleId = Bolt, Name = "Lightning Bolt", SetCode = "lea", Prices = new CardPrices { Usd = 2m, UsdFoil = 10m } };
        _cards.ById[Ring] = new CardDefinition { OracleId = Ring, Name = "Sol Ring", SetCode = "c21", Prices = new CardPrices { Usd = 1.5m } };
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
    public async Task Adding_a_card_answers_with_the_row_and_the_totals_the_page_then_shows()
    {
        var collection = await CreateAsync();
        await AddAsync(collection, Ring, 1);

        var add = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId = Bolt, quantity = 2 });

        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var body = await add.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Bolt, body.GetProperty("oracleId").GetString());
        Assert.Equal(2, body.GetProperty("quantity").GetInt32());
        var summary = body.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("totalRows").GetInt32());
        Assert.Equal(5.5m, summary.GetProperty("valuation").GetProperty("value").GetDecimal());
        Assert.Equal(["__all", "c21", "lea"], summary.GetProperty("setOptions").EnumerateArray().Select(o => o.GetProperty("value").GetString()));
        Assert.Equal(["All Sets", "C21", "LEA"], summary.GetProperty("setOptions").EnumerateArray().Select(o => o.GetProperty("label").GetString()));
        await AssertPageAgreesAsync(collection, summary);
    }

    [Fact]
    public async Task Editing_a_row_answers_with_totals_that_value_each_finish_at_its_own_price()
    {
        var collection = await CreateAsync();
        var row = await AddAsync(collection, Bolt, 1);

        var edit = await SendAsync("PUT", $"/api/collections/{collection}/cards/{row}", new { quantity = 1, quantityFoil = 2 });

        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var body = await edit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("quantityFoil").GetInt32());
        var valuation = body.GetProperty("summary").GetProperty("valuation");
        Assert.Equal(22m, valuation.GetProperty("value").GetDecimal());
        Assert.Equal(3, valuation.GetProperty("copies").GetInt32());
        await AssertPageAgreesAsync(collection, body.GetProperty("summary"));
    }

    [Fact]
    public async Task Removing_a_row_answers_with_its_id_and_the_totals_without_it()
    {
        var collection = await CreateAsync();
        await AddAsync(collection, Ring, 1);
        var row = await AddAsync(collection, Bolt, 1);

        var remove = await SendAsync("DELETE", $"/api/collections/{collection}/cards/{row}");

        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        var body = await remove.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal([row], body.GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Empty(body.GetProperty("rows").EnumerateArray());
        Assert.Equal(1, body.GetProperty("summary").GetProperty("totalRows").GetInt32());
        Assert.Equal(["__all", "c21"], body.GetProperty("summary").GetProperty("setOptions").EnumerateArray().Select(o => o.GetProperty("value").GetString()));
        await AssertPageAgreesAsync(collection, body.GetProperty("summary"));
    }

    [Fact]
    public async Task Owned_names_accept_phone_quotes_but_regex_keeps_the_exact_signs()
    {
        var collection = await CreateAsync();
        _cards.ById[Bolt] = new CardDefinition { OracleId = Bolt, Name = "Mage \"Ace\"" };
        _cards.ById[Ring] = new CardDefinition { OracleId = Ring, Name = "Mage “King”" };
        await AddAsync(collection, Bolt, 1);
        await AddAsync(collection, Ring, 1);

        async Task<string[]> Query(string query, bool regex = false)
        {
            using var page = await SendAsync("POST", $"/api/collections/{collection}/query", new { query, regex });
            page.EnsureSuccessStatusCode();
            var body = await page.Content.ReadFromJsonAsync<JsonElement>();
            return [.. body.GetProperty("cards").EnumerateArray().Select(row => row.GetProperty("oracleId").GetString()!).Order()];
        }

        Assert.Equal([Bolt], await Query("Mage «Ace»"));
        Assert.Equal([Ring], await Query("Mage \"King\""));
        Assert.Equal([Ring], await Query("Mage “King”", regex: true));
        Assert.Empty(await Query("Mage “Ace”", regex: true));
    }

    [Theory]
    [InlineData("(a+)+$", "This expression took too long to run. Refine your expression.")]
    [InlineData("(abc", "This regular expression is invalid.")]
    public async Task A_refused_regex_on_owned_cards_returns_an_empty_page_with_the_reason(string query, string reason)
    {
        var collection = await CreateAsync();
        _cards.ById[Bolt] = new CardDefinition { OracleId = Bolt, Name = new string('a', 48) + "!" };
        await AddAsync(collection, Ring, 1);
        await AddAsync(collection, Bolt, 1);

        var page = await SendAsync("POST", $"/api/collections/{collection}/query", new { query, regex = true });

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var body = await page.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(body.GetProperty("cards").EnumerateArray());
        Assert.Equal(reason, body.GetProperty("pageData").GetProperty("queryError").GetString());
    }

    [Fact]
    public async Task Removing_a_row_that_a_concurrent_request_already_deleted_is_a_404_without_totals()
    {
        using var raced = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_cards);
            services.AddScoped<ICollectionService>(sp =>
                LosesTheDeleteRace.Wrap(ActivatorUtilities.CreateInstance<CollectionService>(sp)));
        }));
        using var http = raced.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        var collection = await CreateAsync(http);
        var row = await AddAsync(collection, Bolt, 1, http);

        var remove = await SendAsync("DELETE", $"/api/collections/{collection}/cards/{row}", http: http);

        Assert.Equal(HttpStatusCode.NotFound, remove.StatusCode);
        var problem = await remove.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Collection card not found", problem.GetProperty("detail").GetString());
        Assert.False(problem.TryGetProperty("summary", out _));
    }

    /// <summary>
    /// The real collection service, except that a remove deletes the row and then reports
    /// false: another request deleted it between the existence check and the delete.
    /// </summary>
    private class LosesTheDeleteRace : DispatchProxy
    {
        private ICollectionService _inner = null!;

        public static ICollectionService Wrap(ICollectionService inner)
        {
            var proxy = Create<ICollectionService, LosesTheDeleteRace>();
            ((LosesTheDeleteRace)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            return targetMethod.Name == nameof(ICollectionService.RemoveCardFromCollectionAsync)
                ? ((Task<bool>)result!).ContinueWith(_ => false, TaskScheduler.Default)
                : result;
        }
    }

    [Fact]
    public async Task A_bulk_tag_answers_with_the_tagged_rows_only()
    {
        var collection = await CreateAsync();
        var bolt = await AddAsync(collection, Bolt, 1);
        await AddAsync(collection, Ring, 1);

        var bulk = await SendAsync("POST", $"/api/collections/{collection}/cards/bulk", new { cardIds = new[] { bolt }, action = "tag", tag = "burn" });

        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode);
        var changes = (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("changes");
        var rows = changes.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(bolt, Assert.Single(rows).GetProperty("id").GetGuid());
        Assert.Equal(["burn"], rows[0].GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Empty(changes.GetProperty("removedIds").EnumerateArray());
        await AssertPageAgreesAsync(collection, changes.GetProperty("summary"));
    }

    [Fact]
    public async Task A_bulk_remove_answers_with_the_removed_ids_and_the_totals_without_them()
    {
        var collection = await CreateAsync();
        var bolt = await AddAsync(collection, Bolt, 3);
        await AddAsync(collection, Ring, 1);

        var bulk = await SendAsync("POST", $"/api/collections/{collection}/cards/bulk", new { cardIds = new[] { bolt }, action = "remove" });

        var changes = (await bulk.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("changes");
        Assert.Equal([bolt], changes.GetProperty("removedIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.Empty(changes.GetProperty("rows").EnumerateArray());
        Assert.Equal(1.5m, changes.GetProperty("summary").GetProperty("valuation").GetProperty("value").GetDecimal());
        await AssertPageAgreesAsync(collection, changes.GetProperty("summary"));
    }

    [Fact]
    public async Task Moves_answer_with_the_source_collections_new_totals()
    {
        var from = await CreateAsync();
        var to = await CreateAsync();
        var bolt = await AddAsync(from, Bolt, 2);
        var ring = await AddAsync(from, Ring, 1);

        var one = await SendAsync("POST", $"/api/collections/{from}/cards/{bolt}/move", new { targetCollectionId = to, quantity = 1, quantityFoil = 0 });
        var oneSummary = (await one.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("summary");
        Assert.Equal(3.5m, oneSummary.GetProperty("valuation").GetProperty("value").GetDecimal());
        await AssertPageAgreesAsync(from, oneSummary);

        var many = await SendAsync("POST", $"/api/collections/{from}/cards/move", new { targetCollectionId = to, cardIds = new[] { ring } });
        var manySummary = (await many.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("summary");
        Assert.Equal(1, manySummary.GetProperty("totalRows").GetInt32());
        await AssertPageAgreesAsync(from, manySummary);
    }

    /// <summary>The summary a change returned equals what the page reports right after it.</summary>
    private async Task AssertPageAgreesAsync(Guid collection, JsonElement summary)
    {
        var page = await SendAsync("POST", $"/api/collections/{collection}/query", new { pageSize = 100 });
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var data = (await page.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pageData");
        Assert.Equal(data.GetProperty("totalRows").GetInt32(), summary.GetProperty("totalRows").GetInt32());
        Assert.Equal(data.GetProperty("valuation").GetRawText(), summary.GetProperty("valuation").GetRawText());
        Assert.Equal(data.GetProperty("insights").GetRawText(), summary.GetProperty("insights").GetRawText());
        Assert.Equal(data.GetProperty("setOptions").GetRawText(), summary.GetProperty("setOptions").GetRawText());
    }

    private async Task<Guid> AddAsync(Guid collection, string oracleId, int quantity, HttpClient? http = null)
    {
        var response = await SendAsync("POST", $"/api/collections/{collection}/cards", new { oracleId, quantity }, http);
        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> CreateAsync(HttpClient? http = null)
    {
        var response = await SendAsync("POST", "/api/collections", new { name = "Binder" }, http);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private sealed record TokenBody(string Token);

    private async Task<HttpResponseMessage> SendAsync(string method, string path, object? body = null, HttpClient? http = null)
    {
        if (_token is null)
        {
            await _api.AddUserAsync("Changes");
            var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Changes", password = ApiFactory.Password }));
            _token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        }
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return await (http ?? _http).SendAsync(request);
    }
}

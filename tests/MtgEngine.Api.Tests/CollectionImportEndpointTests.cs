using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// CSV collection import (#116) through the real pipeline: authentication, ownership, multipart
/// binding, request validation, the Undo headers and the import rate limit.
/// </summary>
public sealed class CollectionImportEndpointTests : IDisposable
{
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;
    private readonly ImportCatalog _catalog = ImportCatalog.Samples();

    public CollectionImportEndpointTests() : this(("RateLimiting:Import:PermitLimit", "100")) { }

    private CollectionImportEndpointTests(params (string Key, string Value)[] settings)
    {
        _api = new ApiFactory(settings);
        _host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICardLookup>();
            services.AddSingleton<ICardLookup>(_catalog);
        }));
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
        _api.Dispose();
    }

    private async Task<string> SignInAsync(string username)
    {
        await _api.AddUserAsync(username);
        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username, password = ApiFactory.Password }));
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    private async Task<Guid> CreateCollectionAsync(string token)
    {
        var created = await SendAsync(HttpMethod.Post, "/api/collections", token, JsonContent.Create(new { name = "Binder" }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetGuid();
    }

    /// <summary>The fixture as a browser uploads it, with the byte order mark a spreadsheet may add.</summary>
    private static MultipartFormDataContent Upload(string csv)
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        return new MultipartFormDataContent { { file, "file", "export.csv" } };
    }

    private Task<HttpResponseMessage> PreviewAsync(string token, Guid collection, HttpContent content, string query = "") =>
        SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import/preview{query}", token, content);

    private Task<HttpResponseMessage> CommitAsync(string token, Guid collection, params CollectionImportLine[] lines) =>
        SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new CollectionImportRequest(lines)));

    private static async Task<string> DetailAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("detail").GetString()!;
    }

    private static object[] Lines(JsonElement preview) =>
        [.. preview.GetProperty("rows").EnumerateArray()
            .Where(r => r.GetProperty("status").GetString() == "matched")
            .Select(r => new
            {
                scryfallId = r.GetProperty("match").GetProperty("scryfallId").GetString(),
                language = r.GetProperty("language").GetString(),
                finish = r.GetProperty("finish").GetString(),
                quantity = r.GetProperty("quantity").GetInt32(),
                condition = r.GetProperty("condition").GetString(),
            })];

    // The foil-only promo and nonfoil-only basic from PrintingFinishesTests.
    private const string SolRingPfdn = "120e2b4b-afc7-4bf0-a09f-568e08f6bd8f";
    private const string WastesCmm = "2585d250-1cce-431c-a9d1-a3adce9d70cd";

    private void AddFinishFixtures() => _catalog
        .Add(
            "Sol Ring",
            ImportCatalog.Oracle(9),
            new ImportCatalog.Printing(SolRingPfdn, "pfdn", "Foundations Promos", "1") { Finishes = ["foil"] },
            new ImportCatalog.Printing(ImportCatalog.Id(91), "cmr", "Commander Legends", "472") { Finishes = ["nonfoil", "foil"] })
        .Add(
            "Wastes",
            ImportCatalog.Oracle(17),
            new ImportCatalog.Printing(WastesCmm, "cmm", "Commander Masters", "1056") { Finishes = ["nonfoil"] });

    [Fact]
    public async Task Partial_preview_keeps_file_order_and_record_start_lines_and_counts_only_selected_rows()
    {
        var token = await SignInAsync("partialcsv");
        var collection = await CreateCollectionAsync(token);
        const string csv = "name,quantity,finish,location,notes,oracleId,unpinned\n"
            + "Sol Ring,1,foil,First,\"two\nlines\",,True\n"
            + "Sol Ring,2,nonfoil,Second,,,True\n"
            + "Unknown,1,foil,,,,True\n"
            + "Lightning Bolt,1,foil,,,,True\n"
            + "Sol Ring,1,bad,,,,True";
        using var form = Upload(csv);
        form.Add(new StringContent("7,6,4"), "lineNumbers");
        using var response = await PreviewAsync(token, collection, form);
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("newLocations").ValueKind);
        var preview = body.Deserialize<CollectionImportPreviewDto>(JsonSerializerOptions.Web)!;
        Assert.Equal("csv", preview.Source);
        Assert.Equal((1, 1, 0, 1), (preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal([(4, "matched"), (6, "ambiguous"), (7, "invalid")], preview.Rows.Select(r => (r.Line, r.Status)));
        Assert.Equal("Second", preview.Rows[0].Location);
        Assert.Equal(ImportCatalog.Id(91), preview.Rows[0].Match!.ScryfallId);
        Assert.Equal(new CollectionImportCounts(0, 0, 0), preview.Rows[0].Match!.Owned);
        Assert.Equal("The finish is not normal, foil or etched.", preview.Rows[2].Reason);
        Assert.All(preview.Rows, row => Assert.Null(row.ReasonCode));
    }

    private const string BadSelection = "Choose 1 to 500 different card lines from this file.";

    // Request validation answers with the field's errors, like the commit's.
    private static async Task<string> FieldErrorAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Assert.Single(body.RootElement.GetProperty("errors").GetProperty("lineNumbers").EnumerateArray()).GetString()!;
    }

    [Theory]
    [InlineData("")]
    [InlineData("2,")]
    [InlineData("02")]
    [InlineData("2, 4")]
    [InlineData("2147483648")]
    [InlineData("2", "4")]
    public async Task A_blank_malformed_or_second_selection_field_is_a_400_instead_of_a_preview(string numbers, string? second = null)
    {
        var token = await SignInAsync("malformedselection");
        var collection = await CreateCollectionAsync(token);
        using var form = Upload("Count,Name\n1,Sol Ring\n\n1,Lightning Bolt");
        form.Add(new StringContent(numbers), "lineNumbers");
        if (second is not null)
            form.Add(new StringContent(second), "lineNumbers");
        using var response = await PreviewAsync(token, collection, form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(BadSelection, await FieldErrorAsync(response));
    }

    [Theory]
    [InlineData("2,2")]
    [InlineData("2,7")]
    [InlineData("1")]
    [InlineData("3")]
    public async Task A_selection_naming_anything_but_distinct_card_rows_refuses_the_whole_preview(string numbers)
    {
        var token = await SignInAsync("badselection");
        var collection = await CreateCollectionAsync(token);
        // Rows start on lines 2 and 4. Line 1 is the header and line 3 continues a quoted name.
        using var form = Upload("Count,Name\n1,\"Sol\nRing\"\n1,Sol Ring");
        form.Add(new StringContent(numbers), "lineNumbers");
        using var response = await PreviewAsync(token, collection, form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(BadSelection, await DetailAsync(response));
    }

    [Fact]
    public async Task A_selection_accepts_500_real_lines_and_refuses_501_even_when_all_exist()
    {
        var token = await SignInAsync("selectionlimit");
        var collection = await CreateCollectionAsync(token);
        var text = string.Concat(Enumerable.Repeat("1 Sol Ring\n", 501));
        var numbers = string.Join(",", Enumerable.Range(1, 500));
        using var limit = Upload(text);
        limit.Add(new StringContent(numbers), "lineNumbers");
        using var accepted = await PreviewAsync(token, collection, limit);
        var preview = (await accepted.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!;
        Assert.Equal(500, preview.Matched);
        Assert.Equal(500, preview.Rows[^1].Line);

        using var over = Upload(text);
        over.Add(new StringContent(numbers + ",501"), "lineNumbers");
        using var refused = await PreviewAsync(token, collection, over);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(BadSelection, await FieldErrorAsync(refused));
    }

    [Fact]
    public async Task Preview_excludes_impossible_finishes_by_id_and_by_set_but_leaves_unresolved_rows_for_review()
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishpreview");
        var collection = await CreateCollectionAsync(token);
        using var response = await PreviewAsync(token, collection, Upload($"""
            name,setCode,collectorNumber,scryfallId,quantity,finish,location,oracleId,unpinned
            Sol Ring,CMR,472,{SolRingPfdn},2,nonfoil,Bad pin,,False
            Wastes,CMM,1056,,3,foil,Bad set,,False
            Sol Ring,PFDN,1,,4,etched,Bad finish,,False
            Sol Ring,PFDN,1,,5,foil,Shelf,,False
            Sol Ring,,,,6,nonfoil,,,True
            Unknown,,,,7,etched,,,True
            """));
        var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!;
        Assert.Equal((1, 1, 1, 3), (preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid));
        Assert.Equal("Shelf", Assert.Single(preview.NewLocations!));
        var rows = preview.Rows;
        Assert.Equal(["invalid", "invalid", "invalid", "matched", "ambiguous", "unmatched"], rows.Select(r => r.Status));
        Assert.All(rows, row => Assert.Null(row.ReasonCode));
        Assert.Equal("This printing doesn't come in nonfoil.", rows[0].Reason);
        Assert.Equal("This printing doesn't come in foil.", rows[1].Reason);
        Assert.Equal("This printing doesn't come in etched.", rows[2].Reason);
        Assert.All(rows.Take(3), r =>
        {
            Assert.Null(r.Match);
            Assert.Empty(r.Candidates);
            Assert.Equal(0, r.Quantity);
        });
        Assert.Equal((2, "Sol Ring"), (rows[0].Line, rows[0].Name));
        Assert.Equal(SolRingPfdn, rows[3].Match!.ScryfallId);
        Assert.Equal("Choose which printing.", rows[4].Reason);
        Assert.Equal([ImportCatalog.Id(91)], rows[4].Candidates.Select(p => p.ScryfallId));
        Assert.All(rows[4].Candidates, p => Assert.Equal(new CollectionImportCounts(0, 0, 0), p.Owned));
        Assert.Equal("No card has this name.", rows[5].Reason);
    }

    [Fact]
    public async Task Preview_and_commit_use_nonfoil_then_foil_then_etched_when_a_text_line_omits_the_finish()
    {
        AddFinishFixtures();
        var etched = ImportCatalog.Id(191);
        var both = ImportCatalog.Id(192);
        _catalog.Add(
            "Probe",
            ImportCatalog.Oracle(19),
            new ImportCatalog.Printing(etched, "tst", "Test", "1") { Finishes = ["etched"] },
            new ImportCatalog.Printing(both, "tst", "Test", "2") { Finishes = ["etched", "foil"] });
        var token = await SignInAsync("finishassumed");
        var collection = await CreateCollectionAsync(token);
        using var seed = await CommitAsync(
            token,
            collection,
            new CollectionImportLine(SolRingPfdn, "en", "foil", 1),
            new CollectionImportLine(etched, "en", "etched", 2),
            new CollectionImportLine(both, "en", "etched", 3));
        seed.EnsureSuccessStatusCode();

        using var response = await PreviewAsync(token, collection, Upload($"""
            4 Sol Ring [PFDN] 1
            5 Probe | scryfallId={etched}
            6 Probe [TST] 2
            7 Sol Ring [CMR] 472
            """));
        var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!;
        Assert.Equal((4, 0), (preview.Matched, preview.Invalid));
        Assert.All(preview.Rows, r => Assert.True(r.FinishAssumed));
        Assert.Equal(
        [
            "foil x4 Finish not given; counted as foil.",
            "etched x5 Finish not given; counted as etched.",
            "foil x6 Finish not given; counted as foil.",
            "nonfoil x7 Finish not given; counted as regular.",
        ], preview.Rows.Select(r => $"{r.Finish} x{r.Quantity} {r.Reason}"));
        var lines = preview.Rows.Select(r => new CollectionImportLine(
            r.Match!.ScryfallId,
            r.Language,
            r.Finish,
            r.Quantity,
            Board: r.Board,
            Seen: r.Match.Owned)).ToArray();
        Assert.Equal([SolRingPfdn, etched, both, ImportCatalog.Id(91)], lines.Select(l => l.ScryfallId));
        Assert.Equal(
        [
            new CollectionImportCounts(0, 1, 0),
            new CollectionImportCounts(0, 0, 2),
            new CollectionImportCounts(0, 0, 3),
            new CollectionImportCounts(0, 0, 0),
        ], lines.Select(l => l.Seen));

        using var commit = await CommitAsync(token, collection, lines);
        var result = await commit.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportResultDto>();
        Assert.Equal(new CollectionImportResultDto(1, 3, 0, 22), result);
        var saved = await _api.WithDbAsync(db => db.CollectionCards.ToDictionaryAsync(
            c => c.ScryfallId!,
            c => new CollectionImportCounts(c.Quantity, c.QuantityFoil, c.QuantityEtched)));
        Assert.Equal(new CollectionImportCounts(0, 4, 0), saved[SolRingPfdn]);
        Assert.Equal(new CollectionImportCounts(0, 0, 5), saved[etched]);
        Assert.Equal(new CollectionImportCounts(0, 6, 3), saved[both]);
        Assert.Equal(new CollectionImportCounts(7, 0, 0), saved[ImportCatalog.Id(91)]);
    }

    [Fact]
    public async Task Unresolved_text_lines_keep_nonfoil_and_an_explicit_finish_is_never_substituted()
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishchoice");
        var collection = await CreateCollectionAsync(token);
        using var response = await PreviewAsync(token, collection, Upload("""
            2 Sol Ring
            3 Unknown
            4 Sol Ring [PFDN] 1 | finish=nonfoil
            5 Sol Ring [PFDN] 1 *E*
            6 Sol Ring [PFDN] 1
            """));
        var rows = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!.Rows;
        Assert.Equal(
        [
            "ambiguous nonfoil x2 Choose which printing. Finish not given; counted as regular.",
            "unmatched nonfoil x3 No card has this name. Finish not given; counted as regular.",
            "invalid nonfoil x0 This printing doesn't come in nonfoil.",
            "invalid nonfoil x0 This printing doesn't come in etched.",
            "matched foil x6 Finish not given; counted as foil.",
        ], rows.Select(r => $"{r.Status} {r.Finish} x{r.Quantity} {r.Reason}"));
        Assert.Equal([true, true, false, false, true], rows.Select(r => r.FinishAssumed));
        Assert.Equal([ImportCatalog.Id(91)], rows[0].Candidates.Select(p => p.ScryfallId));
        // The client's "Fix name" builds its own candidates, so the commit can still get the promo.
        var choice = new CollectionImportLine(SolRingPfdn, rows[0].Language, rows[0].Finish, rows[0].Quantity);
        using var refused = await CommitAsync(token, collection, choice);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("Sol Ring (PFDN 1) doesn't come in nonfoil.", await DetailAsync(refused));
    }

    [Fact]
    public async Task An_empty_finish_list_refuses_assumed_and_explicit_finishes_but_null_allows_both()
    {
        _catalog.Add(
            "Probe",
            ImportCatalog.Oracle(18),
            new ImportCatalog.Printing(ImportCatalog.Id(181), "tst", "Test", "1") { Finishes = [] },
            new ImportCatalog.Printing(ImportCatalog.Id(182), "tst", "Test", "2") { Finishes = null! });
        var token = await SignInAsync("finishdata");
        var collection = await CreateCollectionAsync(token);
        using var response = await PreviewAsync(token, collection, Upload("""
            1 Probe [TST] 1
            2 Probe [TST] 1 *F*
            3 Probe [TST] 2 *F*
            4 Probe [TST] 2
            """));
        var rows = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!.Rows;
        Assert.Equal(("invalid", true, "This printing doesn't come in nonfoil."), (rows[0].Status, rows[0].FinishAssumed, rows[0].Reason));
        Assert.Equal(("invalid", "This printing doesn't come in foil."), (rows[1].Status, rows[1].Reason));
        Assert.Equal(("matched", "foil", false), (rows[2].Status, rows[2].Finish, rows[2].FinishAssumed));
        Assert.Equal(
            ("matched", "nonfoil", true, "Finish not given; counted as regular."),
            (rows[3].Status, rows[3].Finish, rows[3].FinishAssumed, rows[3].Reason));
        var line = new CollectionImportLine(ImportCatalog.Id(181), "en", "foil", 2);
        using var refused = await CommitAsync(token, collection, line);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("Probe (TST 1) doesn't come in foil.", await DetailAsync(refused));
        var accepted = new CollectionImportLine(rows[2].Match!.ScryfallId, "en", "foil", 3);
        using var commit = await CommitAsync(token, collection, accepted);
        commit.EnsureSuccessStatusCode();
        Assert.Equal(3, await CardCountAsync(token));
    }

    [Theory]
    [InlineData(SolRingPfdn, "foil", "nonfoil", "Sol Ring (PFDN 1)")]
    [InlineData(SolRingPfdn, "foil", "etched", "Sol Ring (PFDN 1)")]
    [InlineData(WastesCmm, "nonfoil", "foil", "Wastes (CMM 1056)")]
    public async Task A_second_finish_the_printing_lacks_refuses_the_whole_commit_before_cards_locations_or_undo(
        string id, string supported, string missing, string named)
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishcommit");
        var collection = await CreateCollectionAsync(token);
        var first = new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 4, Location: "Drawer");
        var valid = new CollectionImportLine(id, "en", supported, 2);
        var invalid = new CollectionImportLine(id, "en", missing, 1, Seen: new(0, 0, 0));
        using var response = await CommitAsync(token, collection, first, valid, invalid);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"{named} doesn't come in {missing}.", await DetailAsync(response));
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equal((0, 0, 0), await _api.WithDbAsync(async db =>
            (await db.CollectionCards.CountAsync(), await db.StorageLocations.CountAsync(), await db.CollectionUndos.CountAsync())));

        using var retry = await CommitAsync(token, collection, first, valid);
        var result = await retry.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportResultDto>();
        Assert.Equal(new CollectionImportResultDto(2, 0, 0, 6), result);
        Assert.Equal(6, await CardCountAsync(token));
    }

    [Fact]
    public async Task Reimporting_the_valid_lines_of_an_old_export_preserves_the_unsupported_copies_already_owned()
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishlegacy");
        var collection = await CreateCollectionAsync(token);
        var old = new CollectionCard(collection, ImportCatalog.Oracle(9), SolRingPfdn, quantity: 0, quantityFoil: 2) { QuantityEtched = 3 };
        await _api.WithDbAsync(db =>
        {
            db.CollectionCards.Add(old);
            return db.SaveChangesAsync();
        });
        var card = DomainMapper.ToDto(old, await _catalog.GetLocalByScryfallIdAsync(SolRingPfdn, default));
        var csv = CollectionExportService.Format(new CollectionDetailDto { Cards = [card] }, new Dictionary<Guid, CollectionCard> { [old.Id] = old }, "csv");
        using var response = await PreviewAsync(token, collection, Upload(csv.Content));
        var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!;
        Assert.Equal(["matched", "invalid"], preview.Rows.Select(r => r.Status));
        Assert.Equal("This printing doesn't come in etched.", preview.Rows[1].Reason);
        var valid = preview.Rows[0];
        Assert.Equal(new CollectionImportCounts(0, 2, 3), valid.Match!.Owned);
        var line = new CollectionImportLine(valid.Match.ScryfallId, valid.Language, valid.Finish, valid.Quantity, Seen: valid.Match.Owned);
        using var refused = await CommitAsync(token, collection, line with { Finish = "etched", Quantity = 3 });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("Sol Ring (PFDN 1) doesn't come in etched.", await DetailAsync(refused));
        using var commit = await CommitAsync(token, collection, line);
        var result = await commit.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportResultDto>();
        Assert.Equal(2, result!.Copies);
        var saved = await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
        Assert.Equal((old.Id, 0, 2, 3), (saved.Id, saved.Quantity, saved.QuantityFoil, saved.QuantityEtched));
    }

    private async Task<CollectionImportRowDto[]> PreviewRowsAsync(string token, Guid collection, string file, string query = "")
    {
        using var response = await PreviewAsync(token, collection, Upload(file), query);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CollectionImportPreviewDto>())!.Rows;
    }

    private static ImportCatalog.Printing Made(int id, params string[] finishes) =>
        new(ImportCatalog.Id(id), "tst", "Test", $"{id}") { Finishes = finishes };

    [Fact]
    public async Task A_named_finish_offers_only_candidates_that_have_it_and_looks_past_the_cap()
    {
        ImportCatalog.Printing[] many = [.. Enumerable.Range(200, 12).Select(n => Made(n, "nonfoil")), Made(212, "foil")];
        _catalog
            .Add("Many", ImportCatalog.Oracle(20), many)
            .Add(
                "Unread",
                ImportCatalog.Oracle(21),
                Made(220, "foil"),
                new ImportCatalog.Printing(ImportCatalog.Id(221), "tst", "Test", "221") { Finishes = null! },
                Made(222, "nonfoil"));
        var token = await SignInAsync("finishnamed");
        var collection = await CreateCollectionAsync(token);

        var rows = await PreviewRowsAsync(token, collection, """
            2 Many *F*
            3 Many *E*
            4 Unread *E*
            """);

        Assert.Equal(["ambiguous", "invalid", "ambiguous"], rows.Select(r => r.Status));
        Assert.Equal([ImportCatalog.Id(212)], rows[0].Candidates.Select(p => p.ScryfallId));
        Assert.Equal(("foil", "Choose which printing.", 2), (rows[0].Finish, rows[0].Reason, rows[0].Quantity));
        Assert.Equal("This printing doesn't come in etched.", rows[1].Reason);
        Assert.Empty(rows[1].Candidates);
        Assert.Equal([ImportCatalog.Id(221)], rows[2].Candidates.Select(p => p.ScryfallId));
    }

    [Fact]
    public async Task A_line_without_a_finish_takes_the_first_finish_any_candidate_has_and_offers_only_those()
    {
        _catalog
            .Add("Shiny", ImportCatalog.Oracle(22), Made(230, "etched"), Made(231, "foil"))
            .Add("Etching", ImportCatalog.Oracle(23), Made(232, "etched"), Made(233, "etched"))
            .Add("Plain", ImportCatalog.Oracle(24), Made(234, "foil"), Made(235, "nonfoil", "foil"))
            .Add("Nothing", ImportCatalog.Oracle(25), Made(236), Made(237));
        var token = await SignInAsync("finishmixed");
        var collection = await CreateCollectionAsync(token);

        var rows = await PreviewRowsAsync(token, collection, """
            2 Shiny
            3 Etching
            4 Plain
            5 Nothing
            """);

        Assert.Equal(
        [
            "ambiguous foil Choose which printing. Finish not given; counted as foil.",
            "ambiguous etched Choose which printing. Finish not given; counted as etched.",
            "ambiguous nonfoil Choose which printing. Finish not given; counted as regular.",
            "invalid nonfoil This printing doesn't come in nonfoil.",
        ], rows.Select(r => $"{r.Status} {r.Finish} {r.Reason}"));
        Assert.Equal([ImportCatalog.Id(231)], rows[0].Candidates.Select(p => p.ScryfallId));
        Assert.Equal([ImportCatalog.Id(232), ImportCatalog.Id(233)], rows[1].Candidates.Select(p => p.ScryfallId));
        Assert.Equal([ImportCatalog.Id(235)], rows[2].Candidates.Select(p => p.ScryfallId));
    }

    [Theory]
    [InlineData("csv", "name,setCode,collectorNumber,quantity,oracleId,unpinned\nSol Ring,PFDN,1,2,,True")]
    [InlineData("manabox", "Name,Set code,Collector number,Quantity\nSol Ring,PFDN,1,2")]
    [InlineData("moxfield", "Count,Name,Edition,Collector Number\n2,Sol Ring,PFDN,1")]
    [InlineData("archidekt", "Quantity,Name,Edition Code,Collector Number\n2,Sol Ring,PFDN,1")]
    [InlineData("tcgplayer", "Quantity,Simple Name,Set Code,Card Number\n2,Sol Ring,PFDN,1")]
    public async Task A_CSV_without_a_finish_column_does_not_state_a_finish(string source, string file)
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishnocolumn");
        var collection = await CreateCollectionAsync(token);

        var row = Assert.Single(await PreviewRowsAsync(token, collection, file, $"?source={source}"));

        Assert.Equal(
            ("matched", "foil", true, "Finish not given; counted as foil."),
            (row.Status, row.Finish, row.FinishAssumed, row.Reason));
    }

    [Theory]
    [InlineData("csv", "name,setCode,collectorNumber,quantity,finish,oracleId,unpinned\nSol Ring,PFDN,1,2,,,True", "The finish is not normal, foil or etched.")]
    [InlineData("manabox", "Name,Set code,Collector number,Quantity,Foil\nSol Ring,PFDN,1,2,", "This printing doesn't come in nonfoil.")]
    [InlineData("moxfield", "Count,Name,Edition,Collector Number,Foil\n2,Sol Ring,PFDN,1,", "This printing doesn't come in nonfoil.")]
    [InlineData("archidekt", "Quantity,Name,Edition Code,Collector Number,Finish\n2,Sol Ring,PFDN,1,", "This printing doesn't come in nonfoil.")]
    [InlineData("tcgplayer", "Quantity,Simple Name,Set Code,Card Number,Printing\n2,Sol Ring,PFDN,1,", "This printing doesn't come in nonfoil.")]
    public async Task A_blank_cell_in_a_finish_column_is_not_replaced_with_another_finish(string source, string file, string reason)
    {
        AddFinishFixtures();
        var token = await SignInAsync("finishblank");
        var collection = await CreateCollectionAsync(token);

        var row = Assert.Single(await PreviewRowsAsync(token, collection, file, $"?source={source}"));

        Assert.Equal(("invalid", false, reason), (row.Status, row.FinishAssumed, row.Reason));
    }

    [Fact]
    public async Task An_etched_only_card_exported_for_TCGplayer_comes_back_as_an_unsupported_foil()
    {
        _catalog.Add("Etching", ImportCatalog.Oracle(23), Made(232, "etched"));
        var token = await SignInAsync("finishtcgplayer");
        var collection = await CreateCollectionAsync(token);
        var owned = new CollectionCard(collection, ImportCatalog.Oracle(23), ImportCatalog.Id(232), quantity: 0) { QuantityEtched = 2 };
        var card = DomainMapper.ToDto(owned, await _catalog.GetLocalByScryfallIdAsync(ImportCatalog.Id(232), default));
        var export = CollectionExportService.Format(new CollectionDetailDto { Cards = [card] }, new Dictionary<Guid, CollectionCard> { [owned.Id] = owned }, "tcgplayer");

        var row = Assert.Single(await PreviewRowsAsync(token, collection, export.Content));

        Assert.Equal(("invalid", "This printing doesn't come in foil."), (row.Status, row.Reason));
    }

    [Fact]
    public async Task A_supplied_import_snapshot_requires_three_nonnegative_counts()
    {
        var token = await SignInAsync("importcounts");
        var collection = await CreateCollectionAsync(token);
        object[] invalid =
        [
            new { foil = 0, etched = 0 },
            new { nonfoil = 0, etched = 0 },
            new { nonfoil = 0, foil = 0 },
            new { nonfoil = -1, foil = 0, etched = 0 },
            new { nonfoil = 0, foil = -1, etched = 0 },
            new { nonfoil = 0, foil = 0, etched = -1 },
        ];
        foreach (var seen in invalid)
        {
            var line = new { scryfallId = ImportCatalog.Id(91), language = "en", finish = "nonfoil", quantity = 1, seen };
            using var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
                JsonContent.Create(new { lines = new[] { line } }));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task A_legacy_set_invalidates_the_preview_and_a_fresh_preview_can_set_the_same_printing()
    {
        var token = await SignInAsync("importseen");
        var collection = await CreateCollectionAsync(token);
        var path = $"/api/collections/{collection}/import";
        async Task<JsonElement> CountsAsync()
        {
            using var preview = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"));
            var body = await preview.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("rows")[0].GetProperty("match").GetProperty("owned");
        }
        Task<HttpResponseMessage> SetAsync(object line) =>
            SendAsync(HttpMethod.Post, path, token, JsonContent.Create(new { lines = new[] { line } }));

        var scryfallId = ImportCatalog.Id(91);
        using var seed = await SetAsync(new { scryfallId, language = "en", finish = "nonfoil", quantity = 2 });
        seed.EnsureSuccessStatusCode();
        var initial = await CountsAsync();
        Assert.Equal(2, initial.GetProperty("nonfoil").GetInt32());
        using var legacy = await SetAsync(new { scryfallId, language = "en", finish = "nonfoil", quantity = 5 });
        legacy.EnsureSuccessStatusCode();
        var line = new { scryfallId, language = "en", finish = "nonfoil", quantity = 1, seen = initial };
        using var stale = await SetAsync(line);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Preview the file again.", await DetailAsync(stale));
        Assert.False(stale.Headers.Contains("X-Compleat-Undo"));
        var fresh = await CountsAsync();
        Assert.Equal(5, fresh.GetProperty("nonfoil").GetInt32());
        using var retry = await SetAsync(line with { seen = fresh });
        retry.EnsureSuccessStatusCode();
        Assert.Equal(1, await CardCountAsync(token));
    }

    // #1023: a program reads which request lines were refused, and why, from one answer.
    private async Task<JsonElement> RefusedAsync(params CollectionImportLine[] lines)
    {
        AddFinishFixtures();
        var token = await SignInAsync("refusals");
        var collection = await CreateCollectionAsync(token);
        using var response = await CommitAsync(token, collection, lines);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equal((0, 0, 0), await _api.WithDbAsync(async db =>
            (await db.CollectionCards.CountAsync(), await db.StorageLocations.CountAsync(), await db.CollectionUndos.CountAsync())));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Invalid request", body.RootElement.GetProperty("title").GetString());
        return body.RootElement.Clone();
    }

    [Fact]
    public async Task One_refused_line_keeps_the_sentence_and_lists_that_line()
    {
        var problem = await RefusedAsync(
            new(ImportCatalog.Bolt, "en", "foil", 4, Location: "Drawer"),
            new(SolRingPfdn.ToUpperInvariant(), "en", "nonfoil", 2));

        Assert.Equal("Sol Ring (PFDN 1) doesn't come in nonfoil.", problem.GetProperty("detail").GetString());
        Assert.Equal(1, problem.GetProperty("refusedLineCount").GetInt32());
        Assert.Equal(
            $$"""[{"index":1,"scryfallId":"{{SolRingPfdn}}","finish":"nonfoil","finishes":["foil"],"reason":"finish"}]""",
            problem.GetProperty("refusedLines").GetRawText());
    }

    [Fact]
    public async Task Every_refused_line_is_listed_in_request_order_and_the_detail_counts_them()
    {
        var problem = await RefusedAsync(
            new(WastesCmm, "en", "etched", 1),
            new(ImportCatalog.Bolt, "en", "foil", 4, Location: "Drawer"),
            new(SolRingPfdn, "en", "nonfoil", 2));

        Assert.Equal("2 lines can't be imported. First: Wastes (CMM 1056) doesn't come in etched.", problem.GetProperty("detail").GetString());
        Assert.Equal(2, problem.GetProperty("refusedLineCount").GetInt32());
        Assert.Equal(
            $$"""[{"index":0,"scryfallId":"{{WastesCmm}}","finish":"etched","finishes":["nonfoil"],"reason":"finish"},{"index":2,"scryfallId":"{{SolRingPfdn}}","finish":"nonfoil","finishes":["foil"],"reason":"finish"}]""",
            problem.GetProperty("refusedLines").GetRawText());
    }

    // #1070: a new finish starts from the row's tags, and a row can hold more than a finish takes.
    private const string BoltHasTooMany =
        "Lightning Bolt has 21 tags, and a new foil finish takes at most 20. Remove some with the Remove tag bulk action first.";

    // A row of 21 tags with one nonfoil copy: a language cleanup can leave one.
    private async Task<(string Token, Guid Collection)> OverTaggedBoltAsync()
    {
        AddFinishFixtures();
        var token = await SignInAsync("overtagged");
        var collection = await CreateCollectionAsync(token);
        var row = await SeedBoltAsync(collection, "binder");
        await _api.WithDbAsync(async db =>
        {
            var stored = await db.CollectionCards.SingleAsync(c => c.Id == row.Id);
            stored.TagsJson = JsonSerializer.Serialize(Enumerable.Range(0, 21).Select(i => $"tag{i:D2}"));
            return await db.SaveChangesAsync();
        });
        return (token, collection);
    }

    private async Task<JsonElement> RefusedForTagsAsync(params CollectionImportLine[] lines)
    {
        var (token, collection) = await OverTaggedBoltAsync();
        var before = await _api.WithDbAsync(db => db.CollectionCards.AsNoTracking().SingleAsync());
        using var response = await CommitAsync(token, collection, lines);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equivalent(before, await _api.WithDbAsync(db => db.CollectionCards.AsNoTracking().SingleAsync()), strict: true);
        Assert.False(await _api.WithDbAsync(db => db.CollectionUndos.AnyAsync()));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.Clone();
    }

    private static IEnumerable<string> Listed(JsonElement problem) => problem.GetProperty("refusedLines").EnumerateArray()
        .Select(l => $"{l.GetProperty("index").GetInt32()} {l.GetProperty("finish").GetString()} {l.GetProperty("reason").GetString()}");

    [Fact]
    public async Task A_new_finish_that_would_start_with_too_many_tags_lists_its_line()
    {
        var problem = await RefusedForTagsAsync(
            new(ImportCatalog.Bolt, "en", "nonfoil", 3),
            new(ImportCatalog.Bolt, "en", "foil", 1));

        Assert.Equal(BoltHasTooMany, problem.GetProperty("detail").GetString());
        Assert.Equal(1, problem.GetProperty("refusedLineCount").GetInt32());
        Assert.Equal(["1 foil tags"], Listed(problem));
        Assert.Equal(ImportCatalog.Bolt, problem.GetProperty("refusedLines")[0].GetProperty("scryfallId").GetString());
    }

    [Fact]
    public async Task Both_kinds_of_refused_line_come_in_one_answer_in_request_order()
    {
        var problem = await RefusedForTagsAsync(
            new(ImportCatalog.Bolt, "en", "foil", 1),
            new(SolRingPfdn, "en", "nonfoil", 2),
            new(ImportCatalog.Bolt, "en", "nonfoil", 3),
            new(ImportCatalog.Bolt, "en", "foil", 2));

        Assert.Equal($"3 lines can't be imported. First: {BoltHasTooMany}", problem.GetProperty("detail").GetString());
        Assert.Equal(3, problem.GetProperty("refusedLineCount").GetInt32());
        Assert.Equal(["0 foil tags", "1 nonfoil finish", "3 foil tags"], Listed(problem));
    }

    [Fact]
    public async Task The_500_listed_lines_are_the_first_of_both_kinds()
    {
        var problem = await RefusedForTagsAsync([.. Enumerable.Repeat(new CollectionImportLine(SolRingPfdn, "en", "nonfoil", 1), 500)
            .Prepend(new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 1))]);

        Assert.Equal(501, problem.GetProperty("refusedLineCount").GetInt32());
        var listed = Listed(problem).ToArray();
        Assert.Equal(500, listed.Length);
        Assert.Equal(("0 foil tags", "499 nonfoil finish"), (listed[0], listed[^1]));
    }

    [Fact]
    public async Task A_new_finish_whose_tags_the_file_states_on_a_later_line_is_saved()
    {
        var (token, collection) = await OverTaggedBoltAsync();

        using var response = await CommitAsync(token, collection,
            new(ImportCatalog.Bolt, "en", "foil", 1),
            new(ImportCatalog.Bolt, "en", "foil", 1, Tags: ["traded"]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await _api.WithDbAsync(db => db.CollectionCards.SingleAsync())).QuantityFoil);
    }

    // The tag check reads only the collection the import writes to.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Another_collections_over_tagged_row_does_not_refuse_the_import(bool otherOwner, bool heldHereToo)
    {
        var token = await SignInAsync("importer");
        var collection = await CreateCollectionAsync(token);
        var other = await CreateCollectionAsync(otherOwner ? await SignInAsync("neighbour") : token);
        CollectionCard Row(Guid id, int tags) => new(id, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 1)
        {
            TagsJson = JsonSerializer.Serialize(Enumerable.Range(0, tags).Select(i => $"tag{i:D2}")),
        };
        await _api.WithDbAsync(db =>
        {
            db.CollectionCards.Add(Row(other, 21));
            if (heldHereToo)
                db.CollectionCards.Add(Row(collection, 0));
            return db.SaveChangesAsync();
        });

        using var response = await CommitAsync(token, collection, new CollectionImportLine(ImportCatalog.Bolt, "en", "foil", 1));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await _api.WithDbAsync(db => db.CollectionCards.AsNoTracking().ToListAsync());
        Assert.Equal(1, rows.Single(r => r.CollectionId == collection).QuantityFoil);
        Assert.Equal(0, rows.Single(r => r.CollectionId == other).QuantityFoil);
    }

    // A tags line says what its printing comes in; a printing whose finishes are unknown says none.
    [Theory]
    [InlineData("nonfoil,foil", """["nonfoil","foil"]""")]
    [InlineData(null, "[]")]
    public async Task A_tags_line_lists_the_printings_finishes(string? finishes, string listed)
    {
        _catalog.Add("Opt", ImportCatalog.Oracle(90),
            new ImportCatalog.Printing(ImportCatalog.Id(901), "xln", "Ixalan", "65") { Finishes = finishes?.Split(',')! });
        var token = await SignInAsync("finishes");
        var collection = await CreateCollectionAsync(token);
        await _api.WithDbAsync(db =>
        {
            db.CollectionCards.Add(new CollectionCard(collection, ImportCatalog.Oracle(90), ImportCatalog.Id(901), quantity: 1)
            {
                TagsJson = JsonSerializer.Serialize(Enumerable.Range(0, 21).Select(i => $"tag{i:D2}")),
            });
            return db.SaveChangesAsync();
        });

        using var response = await CommitAsync(token, collection, new CollectionImportLine(ImportCatalog.Id(901), "en", "foil", 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var line = body.RootElement.GetProperty("refusedLines")[0];
        Assert.Equal("tags", line.GetProperty("reason").GetString());
        Assert.Equal(listed, line.GetProperty("finishes").GetRawText());
    }

    [Fact]
    public async Task The_same_printing_refused_twice_is_listed_once_per_line()
    {
        var problem = await RefusedAsync(
            new(SolRingPfdn, "en", "nonfoil", 2),
            new(SolRingPfdn, "en", "foil", 1),
            new(SolRingPfdn, "de", "etched", 1),
            new(SolRingPfdn, "en", "nonfoil", 3));

        Assert.Equal("3 lines can't be imported. First: Sol Ring (PFDN 1) doesn't come in nonfoil.", problem.GetProperty("detail").GetString());
        Assert.Equal(
            ["0 nonfoil", "2 etched", "3 nonfoil"],
            problem.GetProperty("refusedLines").EnumerateArray()
                .Select(l => $"{l.GetProperty("index").GetInt32()} {l.GetProperty("finish").GetString()}"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(501)]
    public async Task The_list_stops_at_500_lines_and_the_count_says_them_all(int refused)
    {
        var problem = await RefusedAsync([.. Enumerable.Repeat(new CollectionImportLine(SolRingPfdn, "en", "nonfoil", 1), refused)]);

        Assert.Equal($"{refused} lines can't be imported. First: Sol Ring (PFDN 1) doesn't come in nonfoil.", problem.GetProperty("detail").GetString());
        Assert.Equal(refused, problem.GetProperty("refusedLineCount").GetInt32());
        var listed = problem.GetProperty("refusedLines");
        Assert.Equal(500, listed.GetArrayLength());
        Assert.Equal(499, listed[499].GetProperty("index").GetInt32());
    }

    private async Task<int> CardCountAsync(string token)
    {
        var list = await SendAsync(HttpMethod.Get, "/api/collections", token);
        using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        return body.RootElement.EnumerateArray().Single().GetProperty("cardCount").GetInt32();
    }

    [Fact]
    public async Task A_preview_upload_reads_a_bom_prefixed_export_and_writes_nothing()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var response = await PreviewAsync(token, collection, Upload(ImportCatalog.Fixture("manabox.csv")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(("manabox", 6), (body.RootElement.GetProperty("source").GetString(), body.RootElement.GetProperty("matched").GetInt32()));
        Assert.Equal(0, await CardCountAsync(token));
    }

    private async Task<CollectionCard> SeedBoltAsync(Guid collection, string note)
    {
        var row = new CollectionCard(collection, ImportCatalog.Oracle(5), ImportCatalog.Bolt, quantity: 1, notes: note);
        await _api.WithDbAsync(db =>
        {
            db.CollectionCards.Add(row);
            return db.SaveChangesAsync();
        });
        return await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_import_note_changes_the_count_and_preserves_the_stored_note_verbatim(string notes)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        // A migrated note may already exceed the edit limit. A blank cell must leave it alone.
        var note = " " + new string('a', 4000) + "\nBinder 3 ";
        var row = await SeedBoltAsync(collection, note);
        var line = new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "nonfoil", quantity = 3, notes };
        var body = JsonContent.Create(new { lines = new[] { line } });
        var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await _api.WithDbAsync(db => db.CollectionCards.SingleAsync());
        Assert.Equal(row.Id, saved.Id);
        Assert.Equal(3, saved.Quantity);
        Assert.Equal(note, saved.Notes);
    }

    [Theory]
    [InlineData(false, "Sol Ring")]
    [InlineData(true, "Lightning Bolt")]
    public async Task Import_rejects_an_overflow_between_file_lines_or_with_a_stored_note_without_saving_any_line(bool stored, string name)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        var row = await SeedBoltAsync(collection, "binder");
        var first = new { scryfallId = ImportCatalog.Id(91), language = "en", finish = "nonfoil", quantity = 2, notes = "ring" };
        var addition = first with { scryfallId = stored ? ImportCatalog.Bolt : first.scryfallId, finish = "foil", notes = new string('x', 4000) };
        var body = JsonContent.Create(new { lines = new[] { first, addition } });

        var response = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"The joined note of {name} is longer than 4,000 characters. Shorten one of the two notes.", await DetailAsync(response));
        Assert.False(response.Headers.Contains("X-Compleat-Undo"));
        Assert.Equivalent(row, await _api.WithDbAsync(db => db.CollectionCards.SingleAsync()), strict: true);
        Assert.False(await _api.WithDbAsync(db => db.CollectionUndos.AnyAsync()));
        Assert.False(await _api.WithDbAsync(db => db.CollectionCardEvents.AnyAsync()));
    }

    [Fact]
    public async Task A_commit_offers_an_hour_of_undo_and_undo_empties_the_collection_again()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        using var preview = JsonDocument.Parse(await (await PreviewAsync(token, collection, Upload(ImportCatalog.Fixture("archidekt.csv")))).Content.ReadAsStringAsync());

        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Lines(preview.RootElement) }));

        Assert.Equal(HttpStatusCode.OK, commit.StatusCode);
        Assert.Equal("import", Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Kind")));
        Assert.Equal(collection.ToString(), Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Collections")));
        var expires = DateTime.Parse(Assert.Single(commit.Headers.GetValues("X-Compleat-Undo-Expires")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(_api.UndoClock.GetUtcNow().UtcDateTime.AddHours(1), expires);
        using var result = JsonDocument.Parse(await commit.Content.ReadAsStringAsync());
        Assert.Equal((5, 7), (result.RootElement.GetProperty("created").GetInt32(), result.RootElement.GetProperty("copies").GetInt32()));
        Assert.Equal(7, await CardCountAsync(token));

        var undo = await SendAsync(HttpMethod.Post, "/api/collections/undo/" + Assert.Single(commit.Headers.GetValues("X-Compleat-Undo")), token, JsonContent.Create(new { }));

        Assert.True(undo.IsSuccessStatusCode, undo.StatusCode.ToString());
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task Import_needs_a_signed_in_owner()
    {
        var owner = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(owner);
        var stranger = await SignInAsync("jace");

        Assert.Equal(HttpStatusCode.Unauthorized, (await PreviewAsync(null!, collection, Upload("Count,Name\n1,Sol Ring\n"))).StatusCode);
        var foreign = await PreviewAsync(stranger, collection, Upload("Count,Name\n1,Sol Ring\n"));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("Collection not found.", await DetailAsync(foreign));
        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", stranger, JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 } } }));
        Assert.Equal(HttpStatusCode.NotFound, commit.StatusCode);
    }

    [Fact]
    public async Task A_preview_without_a_file_or_with_an_unknown_source_is_a_400()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var empty = await PreviewAsync(token, collection, new MultipartFormDataContent { { new StringContent("x"), "note" } });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal("Choose a file to import.", await DetailAsync(empty));
        var source = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=deckbox");
        Assert.Equal(HttpStatusCode.BadRequest, source.StatusCode);
        var named = await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=tcgplayer");
        Assert.Equal(HttpStatusCode.BadRequest, named.StatusCode);
        Assert.Equal("This file has no Quantity column.", await DetailAsync(named));
        Assert.Equal(HttpStatusCode.OK, (await PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"), "?source=moxfield")).StatusCode);
    }

    [Theory]
    [InlineData("galaxy", 1, "en")]
    [InlineData("foil", 0, "en")]
    [InlineData("foil", 10000, "en")]
    [InlineData("foil", 1, "english-language")]
    public async Task A_commit_line_out_of_bounds_is_a_400_before_anything_is_written(string finish, int quantity, string language)
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);

        var commit = await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
            JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language, finish, quantity } } }));

        Assert.Equal(HttpStatusCode.BadRequest, commit.StatusCode);
        Assert.Equal(0, await CardCountAsync(token));
    }

    [Fact]
    public async Task A_commit_of_more_than_5000_lines_or_none_is_a_400()
    {
        var token = await SignInAsync("liliana");
        var collection = await CreateCollectionAsync(token);
        var line = new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 };

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Enumerable.Repeat(line, 5001) }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Array.Empty<object>() }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token, JsonContent.Create(new { lines = Enumerable.Repeat(line, 5000) }))).StatusCode);
    }

    [Fact]
    public async Task Preview_and_commit_share_the_import_rate_limit()
    {
        using var limited = new CollectionImportEndpointTests(("RateLimiting:Import:PermitLimit", "2"));
        var token = await limited.SignInAsync("liliana");
        var collection = await limited.CreateCollectionAsync(token);

        Assert.Equal(HttpStatusCode.OK, (await limited.PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await limited.SendAsync(HttpMethod.Post, $"/api/collections/{collection}/import", token,
            JsonContent.Create(new { lines = new[] { new { scryfallId = ImportCatalog.Bolt, language = "en", finish = "foil", quantity = 1 } } }))).StatusCode);
        var third = await limited.PreviewAsync(token, collection, Upload("Count,Name\n1,Sol Ring\n"));

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
    }
}

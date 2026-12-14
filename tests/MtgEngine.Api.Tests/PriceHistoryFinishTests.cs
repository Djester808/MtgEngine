using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Etched and EUR foil prices travel the whole price-history path (#118): a real Scryfall
/// printing in the bulk file, the daily snapshot worker, the database, and
/// <c>GET /api/cards/printings/{id}/price-history</c> through the real pipeline. The snapshot
/// stored both finishes, but the response dropped them, so an etched or Cardmarket foil
/// copy had no history to chart.
/// </summary>
public sealed class PriceHistoryFinishTests : IDisposable
{
    // Weather the Storm, Strixhaven Mystical Archive #58: nonfoil, foil and etched, priced in
    // every currency. The fixture is the printing exactly as Scryfall's default_cards bulk
    // file had it on 2026-12-13.
    private const string PrintingId = "02f960f2-1324-4d48-bab7-c46b836a8907";
    private const string OracleId = "3a091f7b-efc9-4aaa-9da8-157ef8099a36";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtg-price-finish", Guid.NewGuid().ToString("N"));
    private readonly ApiFactory _api;
    private readonly HttpClient _http;

    public PriceHistoryFinishTests()
    {
        Directory.CreateDirectory(_dir);
        _api = new ApiFactory(
            ("BulkData:Directory", _dir),
            ("ScryfallCache:Directory", Path.Combine(_dir, "cache")));
        _http = _api.Client();
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    private sealed record TokenBody(string Token);

    [Fact]
    public async Task HistoryCarriesEveryFinishAndCurrencyTheBulkFileListed()
    {
        var card = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "scryfall", "weather-the-storm-sta-58.json"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "oracle_cards.json"), card);
        await File.WriteAllTextAsync(Path.Combine(_dir, "default_cards.json"), card);
        await _api.Services.GetRequiredService<BulkDataService>().RebuildIndexesAsync();

        var user = await _api.AddUserAsync("Archivist");
        await _api.WithDbAsync(async db =>
        {
            var binder = new Collection(user.Id.ToString(), "Binder");
            db.Collections.Add(binder);
            db.CollectionCards.Add(new CollectionCard(binder.Id, OracleId, PrintingId));
            return await db.SaveChangesAsync();
        });
        var worker = ActivatorUtilities.CreateInstance<PriceSnapshotWorker>(_api.Services);
        Assert.Equal(1, await worker.SnapshotAsync(CancellationToken.None));

        var login = await _http.SendAsync(ApiFactory.Post("/api/auth/login", new { username = "Archivist", password = ApiFactory.Password }));
        var token = (await login.Content.ReadFromJsonAsync<TokenBody>())!.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/cards/printings/{PrintingId}/price-history?days=30");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var point = Assert.Single(body.RootElement.EnumerateArray());
        Assert.Equal(DateTime.UtcNow.Date, point.GetProperty("date").GetDateTime().ToUniversalTime().Date);
        Assert.Equal(1.27m, point.GetProperty("usd").GetDecimal());
        Assert.Equal(2.48m, point.GetProperty("usdFoil").GetDecimal());
        Assert.Equal(2.30m, point.GetProperty("eur").GetDecimal());
        Assert.Equal(2.43m, point.GetProperty("tix").GetDecimal());
        Assert.True(point.TryGetProperty("usdEtched", out var usdEtched), "the response has no usdEtched");
        Assert.Equal(2.72m, usdEtched.GetDecimal());
        Assert.True(point.TryGetProperty("eurFoil", out var eurFoil), "the response has no eurFoil");
        Assert.Equal(5.21m, eurFoil.GetDecimal());
    }

    public void Dispose()
    {
        _http.Dispose();
        _api.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

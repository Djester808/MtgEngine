using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Tests;

/// <summary>
/// A small local card catalogue for the CSV import tests (#116): the cards the sample exports in
/// <c>Fixtures/collection-import</c> name, each with the printings a match has to choose between.
/// </summary>
/// <remarks>
/// Scryfall ids that appear in a sample file's Scryfall ID column are the real ids from the public
/// sample exports the formats were taken from; the rest are made up. Only the local lookups exist:
/// the importer must never reach the live API, so every other member throws.
/// </remarks>
internal sealed class ImportCatalog : ICardLookup
{
    public sealed record Printing(string ScryfallId, string SetCode, string SetName, string CollectorNumber)
    {
        public int? MtgoId { get; init; }
        public string[] Finishes { get; init; } = CollectionFinishData.Finishes;
    }

    private readonly Dictionary<string, CardDefinition> _byOracle = [];
    private readonly Dictionary<string, (string Oracle, PrintingDto Printing)> _byPrinting = [];
    private readonly Dictionary<string, PrintingDto[]> _printings = [];

    public static Printing P(string scryfallId, string setCode, string setName, string collectorNumber) => new(scryfallId, setCode, setName, collectorNumber);

    public ImportCatalog Add(string name, string oracleId, params Printing[] printings) => Add(name, oracleId, null, printings);

    public ImportCatalog AddSplit(string name, string oracleId, params Printing[] printings) => Add(name, oracleId, "split", printings);

    private ImportCatalog Add(string name, string oracleId, string? layout, Printing[] printings)
    {
        _byOracle[oracleId] = new CardDefinition { OracleId = oracleId, Name = name, Layout = layout, Prices = new CardPrices { Usd = 1.5m, UsdFoil = 3m, UsdEtched = 4m } };
        _printings[oracleId] = [.. printings.Select(p => new PrintingDto
        {
            ScryfallId = p.ScryfallId,
            SetCode = p.SetCode,
            SetName = p.SetName,
            CollectorNumber = p.CollectorNumber,
            ImageUriSmall = "https://img.test/" + p.ScryfallId,
            Finishes = p.Finishes,
            // As ScryfallPrintingMapper does: a printing carries its prices in both shapes.
            DomainPrices = _byOracle[oracleId].Prices with { MtgoId = p.MtgoId },
            Prices = p.MtgoId is { } id ? new CardPricesDto { MtgoId = id } : null,
        })];
        foreach (var printing in _printings[oracleId])
            _byPrinting[printing.ScryfallId] = (oracleId, printing);
        return this;
    }

    /// <summary>The catalogue the four sample exports are written against.</summary>
    public static ImportCatalog Samples() => new ImportCatalog()
        .Add("Millicent, Restless Revenant", Oracle(1), P("2b86b538-0766-440d-a2cd-f5d5bfcfb010", "voc", "Crimson Vow Commander", "1"))
        .Add("Chatterfang, Squirrel General", Oracle(2), P("1785cf85-1ac0-4246-9b89-1a8221a8e1b2", "mh2", "Modern Horizons 2", "151"))
        .Add("Ambitious Farmhand // Seasoned Cathar", Oracle(3), P("54d4e7c3-294d-4900-8b70-faafda17cc33", "mid", "Innistrad: Midnight Hunt", "2"))
        .Add("Demonic Tutor", Oracle(4),
            P("89153e75-2333-42e8-bc28-1b3d1e4726dd", "cmm", "Commander Masters", "509"),
            P("77be13ed-5ef5-4452-a16f-ccd3599d8555", "plst", "The List", "DDC-49"),
            P(Id(41), "lea", "Limited Edition Alpha", "105"))
        .Add("Lightning Bolt", Oracle(5),
            P(Bolt, "clb", "Commander Legends: Battle for Baldur's Gate", "187"),
            P(Id(51), "clb", "Commander Legends: Battle for Baldur's Gate", "401"),
            P(Id(52), "m11", "Magic 2011", "149"))
        .Add("Abandon the Post", Oracle(6), P(Id(61), "mid", "Innistrad: Midnight Hunt", "127"))
        .Add("Abraded Bluffs", Oracle(7), P(Id(71), "otj", "Outlaws of Thunder Junction", "251"))
        .Add("Counterspell", Oracle(8), P(Id(81), "dmr", "Dominaria Remastered", "45"), P(Id(82), "lea", "Limited Edition Alpha", "54"))
        .Add("Sol Ring", Oracle(9), P(Id(91), "cmr", "Commander Legends", "472"))
        .Add("Tergrid, God of Fright // Tergrid's Lantern", Oracle(10), P(Id(101), "khm", "Kaldheim", "112"))
        .Add("Isperia, Supreme Judge", Oracle(11), P("ff875d47-b46e-481e-8fba-cc90870483e0", "gk2", "RNA Guild Kit", "1"))
        .Add("Abuelo's Awakening", Oracle(12), P(Id(121), "lci", "The Lost Caverns of Ixalan", "1"))
        .Add("Abzan Charm", Oracle(13), P(Id(131), "plst", "The List", "C16-177"), P(Id(132), "ktk", "Khans of Tarkir", "161"))
        .Add("Accursed Marauder", Oracle(14), P(Id(141), "mh3", "Modern Horizons 3", "405"), P(Id(142), "mh3", "Modern Horizons 3", "85"))
        .Add("Orcish Bowmasters", Oracle(15), P("de2de055-5246-408b-80fe-cd01688c145e", "ltr", "The Lord of the Rings: Tales of Middle-earth", "433"), P(Id(151), "ltr", "The Lord of the Rings: Tales of Middle-earth", "103"))
        .Add("Viscera Seer", Oracle(16), P("dba1cf83-e13d-401e-b76f-b12a51b307f9", "sld", "Secret Lair Drop", "VS"));

    public const string Bolt = "ae5f9fb1-5a55-4db3-98a1-2628e3598c18";

    public static string Oracle(int n) => $"0f000000-0000-4000-8000-{n:D12}";

    public static string Id(int n) => $"0e000000-0000-4000-8000-{n:D12}";

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "collection-import", name));

    // A cancelled token cancels a lookup, as the real catalogue's queries do.
    private static Task<T> Answer<T>(T value, CancellationToken ct) =>
        ct.IsCancellationRequested ? Task.FromCanceled<T>(ct) : Task.FromResult(value);

    public Task<CardDefinition?> GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct) =>
        Answer(_byPrinting.TryGetValue(scryfallId, out var hit)
            ? CardParser.WithPrinting(_byOracle[hit.Oracle], hit.Printing)
            : null, ct);

    public Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct) =>
        Answer(_byOracle.Values.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? _byOracle.Values.FirstOrDefault(c => c.Name.StartsWith(name + " // ", StringComparison.OrdinalIgnoreCase)), ct);

    public Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct) => Answer(_printings.GetValueOrDefault(oracleId, []), ct);

    public Task<PrintingDto?> GetLocalPrintingAsync(string scryfallId, CancellationToken ct) =>
        Answer(_byPrinting.TryGetValue(scryfallId, out var hit) ? hit.Printing : null, ct);

    public Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct) => throw new NotSupportedException("The importer must not reach the live API.");

    public Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct) => throw new NotSupportedException("The importer must not reach the live API.");

    public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct) => throw new NotSupportedException("The importer must not reach the live API.");

    public Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct) => throw new NotSupportedException();
}

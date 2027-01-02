using System.Collections.Concurrent;
using System.Text.Json;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// Looking up cards that are already identified, by id or by name.
/// </summary>
/// <remarks>
/// Split from <see cref="IScryfallService"/> because both providers can honour this much:
/// a single-card lookup is one API call, so the live-API provider answers it as well as
/// the bulk one. The operations that need a scan of the whole corpus are on
/// <see cref="IScryfallService"/> instead, which only the bulk provider implements.
/// Depend on this interface unless you genuinely need the corpus -- most callers only
/// resolve names to cards.
/// </remarks>
public interface ICardLookup
{
    long CatalogVersion => 0;
    /// <summary>Local display metadata for a known set code, including a digital printing already in a binder.</summary>
    (string? Name, DateOnly? ReleasedAt) GetLocalSet(string code) => default;

    Task<bool> WaitReadyAsync(CancellationToken ct) => Task.FromResult(true);
    /// <summary>Whether the local catalogue holds printings as well as cards.</summary>
    bool IsComplete => true;
    Task<CardDefinition?> GetLocalByOracleIdAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
    Task<CardDefinition?> GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);

    /// <summary>
    /// One printing by its Scryfall id, from the local catalogue only: never a network lookup.
    /// Digital printings are found here too, though no printing list offers them (#529).
    /// </summary>
    Task<PrintingDto?> GetLocalPrintingAsync(string scryfallId, CancellationToken ct = default) => Task.FromResult<PrintingDto?>(null);

    Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);
    /// <summary>Whether the letters and digits of a name fit two or more catalogue cards.</summary>
    bool NamesSeveralCards(string name) => false;
    Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default);
    Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default);
    /// <summary>
    /// <c>Failed</c>: the live lookup could not answer, which is not a miss; an old stored copy may still be the card.
    /// With <paramref name="storedOnly"/> nothing is asked live: what is not stored, or is old, counts as failed.
    /// </summary>
    async Task<(CardDefinition? Card, bool Failed)> LookUpNameAsync(string name, bool storedOnly, CancellationToken ct) =>
        storedOnly ? (null, true) : (await GetByNameAsync(name, ct).ConfigureAwait(false), false);
    Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default);
    /// <summary>Usual printing first, as in the bulk catalogue. A confirmed miss returns an empty array.</summary>
    /// <exception cref="PrintingLookupException">The live fallback could not answer.</exception>
    Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default);
    /// <summary>The loaded printings, or null when the catalogue holds none: never a wait or a network lookup.</summary>
    Task<PrintingDto[]?> GetLocalPrintingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<PrintingDto[]?>(null);
    Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default);
}

public static class CardLookupExtensions
{
    /// <summary>For per-card work that can continue. Null means unavailable, never a cacheable miss.</summary>
    internal static async Task<PrintingDto[]?> TryGetPrintingsAsync(this ICardLookup cards, string oracleId, CancellationToken ct)
    {
        try
        {
            return await cards.GetPrintingsAsync(oracleId, ct).ConfigureAwait(false);
        }
        catch (PrintingLookupException)
        {
            return null;
        }
    }

    /// <summary>
    /// The catalogue's own spelling rules first; else a potentially fuzzy live answer, where only an
    /// unambiguous whole name or face identifies a card. <c>Failed</c> is that of <see cref="ICardLookup.LookUpNameAsync"/>.
    /// </summary>
    public static async Task<(CardDefinition? Card, string? Suggestion, bool Failed)> ResolveNameAsync(
        this ICardLookup lookup, string name, CancellationToken ct, bool storedOnly = false)
    {
        var local = await lookup.GetLocalByNameAsync(name, ct);
        var (card, failed) = local is null ? await lookup.LookUpNameAsync(name, storedOnly, ct) : (local, false);
        if (card is null or { IsNonCard: true })
            return (null, null, failed);

        // Wasteland and Waste Land each have an exact catalogue entry. A third
        // spelling such as Waste-Land cannot choose between them, even on a live hit.
        if (local is not null
            || (!lookup.NamesSeveralCards(name) && CardQuery.MatchesWholeNameOrFace(card.Name, name)))
            return (card, null, failed);

        // Never offer a card with a printed blank to someone who did not type one.
        return (null, card.Name.Contains('_') && !name.Contains('_') ? null : card.Name, failed);
    }

    /// <summary>For callers that cannot ask the player to confirm a guess.</summary>
    public static async Task<CardDefinition?> GetMatchedByNameAsync(this ICardLookup lookup, string name, CancellationToken ct) =>
        (await lookup.ResolveNameAsync(name, ct)).Card;

    /// <summary>For a check that only the loaded catalogue can answer: 503 until it is loaded.</summary>
    public static async Task RequireReadyAsync(this ICardLookup lookup, CancellationToken ct)
    {
        if (!await lookup.WaitReadyAsync(ct).ConfigureAwait(false))
            throw new CardDataNotReadyException();
    }

    /// <summary>For work that chooses or checks printings: 503 until cards and printings are both loaded.</summary>
    public static async Task RequireCompleteAsync(this ICardLookup lookup, CancellationToken ct)
    {
        await lookup.RequireReadyAsync(ct).ConfigureAwait(false);
        if (!lookup.IsComplete)
            throw new CardDataNotReadyException();
    }

    /// <summary>
    /// Resolves the card definition a collection entry should render with: the pinned
    /// printing when the row carries one, else the oracle default.
    /// </summary>
    /// <remarks>
    /// Two call sites used to resolve by oracle id unconditionally, so a card pinned to
    /// a specific printing came back with the default printing's art from AddCard and
    /// GetCard but the pinned art from GetCollection. Falls back to the oracle default
    /// when the pinned id cannot be resolved rather than dropping the card details.
    /// </remarks>
    public static Task<CardDefinition?> ResolveForEntryAsync(this ICardLookup lookup, CollectionCard card, CancellationToken ct = default) =>
        lookup.ResolveSelectionAsync(card.OracleId, card.ScryfallId, ct: ct);

    /// <summary>One selected-printing policy for collection entries and authorized game views.</summary>
    public static async Task<CardDefinition?> ResolveSelectionAsync(
        this ICardLookup lookup, string oracleId, string? printingId, bool localOnly = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(printingId))
        {
            var pinned = await (localOnly ? lookup.GetLocalByScryfallIdAsync(printingId, ct) : lookup.GetByScryfallIdAsync(printingId, ct)).ConfigureAwait(false);
            if (pinned is not null && string.Equals(pinned.OracleId, oracleId, StringComparison.OrdinalIgnoreCase))
                return pinned;
        }
        return await (localOnly ? lookup.GetLocalByOracleIdAsync(oracleId, ct) : lookup.GetByOracleIdAsync(oracleId, ct)).ConfigureAwait(false);
    }
}

/// <summary>
/// Everything in <see cref="ICardLookup"/>, plus the queries that have to walk the whole
/// card corpus. Only the bulk-data provider can answer these.
/// </summary>
public interface IScryfallService : ICardLookup
{
    Task<CardDefinition[]> SearchAsync(string query, int limit = 20, int offset = 0, string sortBy = "name", string sortDir = "asc", bool matchCase = false, bool matchWord = false, bool useRegex = false, string? colorMode = null, bool literalName = false, CancellationToken ct = default);
    Task<SetSummaryDto[]> GetSetsAsync(string? filterQuery = null, string? colorMode = null, CancellationToken ct = default);
    Task<IReadOnlySet<string>> GetRecentSetCodesAsync(int monthsBack = 6, int? maxSets = null, CancellationToken ct = default);

    /// <summary>
    /// The same sets as <see cref="GetRecentSetCodesAsync"/>, but named and dated so the
    /// caller can tell the user which sets "latest" actually resolved to.
    /// </summary>
    Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null, CancellationToken ct = default);
    /// <param name="debutOnly">
    /// Keep only cards first printed in these sets. Commander products are mostly
    /// reprints, so without this a "new cards" list fills up with decades-old staples.
    /// </param>
    Task<string[]> GetRecentCardNamesAsync(IReadOnlySet<string> setCodes, IReadOnlySet<ManaColor> commanderColors, IReadOnlySet<string>? allowedRarities = null, bool debutOnly = false, CancellationToken ct = default);

    /// <summary>
    /// The full legal card pool for a commander, filtered by a free-text query, for the
    /// user to browse. No model involved -- this is what the AI picks are drawn from.
    /// </summary>
    /// <param name="commander">
    /// Used to rank the pool when there is no query, so it opens on cards that echo the
    /// commander rather than on whatever sorts first alphabetically.
    /// </param>
    Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
        IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
        IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
        CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
        int limit = 50, int offset = 0, CancellationToken ct = default);

    /// <summary>
    /// Every card that could legally go in this deck: Commander-legal, inside the
    /// colour identity, allowed at this bracket, and inside the price ceiling if one is
    /// given. Excludes basic lands and tokens. This does not rank or judge playability.
    /// Grouped by deck-building role, names sorted, so the result is deterministic.
    /// </summary>
    /// <param name="maxUsd">
    /// Ceiling on a card's cheapest printing, or null for no limit. A budget is enforced
    /// here rather than asked for in the prompt: prices are not among the facts the model
    /// is given, so a cap it cannot see is a cap it cannot keep.
    /// </param>
    Task<IReadOnlyDictionary<CardRole, string[]>> GetLegalCardsByRoleAsync(
        IReadOnlySet<ManaColor> commanderColors, int bracket, decimal? maxUsd = null, CancellationToken ct = default);

    /// <summary>
    /// Cards that can legally head a Commander deck, optionally filtered by name.
    /// Searches the whole card corpus, not just commanders that already have decks here.
    /// </summary>
    /// <param name="setCode">Optional set code, to list the commanders printed in one set.</param>
    Task<CardDefinition[]> SearchCommandersAsync(string? nameQuery, int limit = 100, string? setCode = null, CancellationToken ct = default);
}

/// <summary>
/// Fetches card data from the live Scryfall API with a two-layer cache
/// (in-memory + disk). Used as fallback when BulkDataService doesn't have a card.
/// </summary>
/// <remarks>
/// Implements <see cref="ICardLookup"/> only. It used to declare the whole of
/// <see cref="IScryfallService"/> and stub the corpus-wide half with empty results, which
/// meant anything resolving that interface to this class got silently empty sets and
/// commander lists rather than an error.
/// </remarks>
public sealed class ScryfallService : ICardLookup, IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger<ScryfallService> _logger;
    // Reports an unknown or missing finish on the printings this service fetches live (#633).
    private readonly PrintingFinishReader _finishes;

    private readonly ConcurrentDictionary<string, CachedDef> _byOracleId = new();
    private readonly ConcurrentDictionary<string, CachedDef> _byName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A cached lookup result (null = definite 404) plus when it was cached.</summary>
    private readonly record struct CachedDef(CardDefinition? Def, DateTime CachedAtUtc);

    // Card JSON carries the prices, and Scryfall refreshes those daily — so cached
    // fallback lookups expire on the same cadence the bulk data does. Without this,
    // a bulk-data miss served whatever prices the card had when first cached, forever.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

    private readonly string _cacheDir;

    /// <summary>
    /// Most names the by-name cache holds, in memory and on disk (#28). Names are free text:
    /// every distinct junk name used to add an entry for the life of the process, and every
    /// fuzzy match a file for good. A full cache is emptied and starts again, so the names
    /// still in use come back on their next lookup. Ids need no bound: only Scryfall mints them.
    /// </summary>
    private readonly int _maxNameEntries;

    /// <summary>
    /// Files in the by-name folder: counted once at start, then kept by each lookup that adds
    /// one, and set to what is left after each trim. A count may run high (a file another
    /// process removed), which only empties the folder early. It may run low by a few: when a
    /// lookup refreshes a stored file older than <see cref="CacheTtl"/> while another lookup's
    /// trim deletes that file, the file is saved again but not counted. The next trim corrects
    /// it, and the cost until then is a few small files past the bound.
    /// </summary>
    private int _nameFiles;

    /// <summary>Deletes one cache file. A test replaces it to hold a file the way a lock would.</summary>
    internal Action<string> DeleteFile { get; init; } = File.Delete;

    private readonly SemaphoreSlim _rateLimiter = new(1, 1);
    private DateTime _lastRequest = DateTime.MinValue;
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(110);

    private static readonly JsonSerializerOptions _jsonOpts = new() { WriteIndented = false };

    public ScryfallService(IHttpClientFactory httpClientFactory, ILogger<ScryfallService> logger, IConfiguration config)
    {
        _http = httpClientFactory.CreateClient("ScryfallApi");
        _logger = logger;
        _finishes = new PrintingFinishReader(logger);
        _cacheDir = config["ScryfallCache:Directory"]
                     ?? Path.Combine(AppContext.BaseDirectory, "card-cache");
        _maxNameEntries = config.GetValue("ScryfallCache:MaxNameEntries", 5_000);
        if (_maxNameEntries <= 0)
            throw new ConfigurationException("ScryfallCache:MaxNameEntries must be above zero.");

        Directory.CreateDirectory(Path.Combine(_cacheDir, "by-oracle"));
        Directory.CreateDirectory(Path.Combine(_cacheDir, "by-name"));
        Directory.CreateDirectory(Path.Combine(_cacheDir, "by-scryfall"));
        _nameFiles = Directory.EnumerateFiles(Path.Combine(_cacheDir, "by-name")).Take(_maxNameEntries).Count();
    }

    // ---- IScryfallService ----------------------------------------


    public async Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default)
    {
        // Not a Guid is not a card — and must never name a cache file (#30).
        if (!CardId.TryParse(oracleId, out var id))
            return null;
        var key = CardId.Canonical(id);
        if (TryGetFresh(_byOracleId, key, out var mem))
            return mem;

        var search = Uri.EscapeDataString($"oracleid:{key}");
        var (def, transient) = await LoadCardAsync(OraclePath(id), $"cards/search?q={search}", key, null, ct);
        if (!transient)
            _byOracleId[key] = new CachedDef(def, DateTime.UtcNow); // a real card, or a definite 404
        return def; // on transient this may be a stale disk copy — served, but retried next call
    }


    public async Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default) =>
        (await LookUpNameAsync(name, false, ct)).Card;

    public async Task<(CardDefinition? Card, bool Failed)> LookUpNameAsync(string name, bool storedOnly, CancellationToken ct)
    {
        if (TryGetFresh(_byName, name, out var mem))
            return (mem, false);

        var encoded = Uri.EscapeDataString(name);
        if (!storedOnly)
            MakeRoomForName();
        var path = NamePath(name);
        var hadFile = File.Exists(path);
        var (def, transient) = await LoadCardAsync(path, $"cards/named?fuzzy={encoded}", null, null, ct, storedOnly);
        if (!hadFile && File.Exists(path))
            Interlocked.Increment(ref _nameFiles);

        if (!transient)
        {
            if (_byName.Count >= _maxNameEntries)
                _byName.Clear();
            _byName[name] = new CachedDef(def, DateTime.UtcNow);
        }
        return (def, transient);
    }


    public async Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default)
    {
        if (!CardId.TryParse(scryfallId, out var id))
            return null;
        var (def, _) = await LoadCardAsync(ScryfallPath(id), $"cards/{CardId.Canonical(id)}", null, id, ct);
        return def;
    }

    /// <summary>
    /// The card in one Scryfall card object, or null when the object has the wrong shape. A missing
    /// optional field is fine; a malformed list or price would silently parse as empty.
    /// </summary>
    internal static CardDefinition? ParseAnswer(JsonElement card, Guid? printingId, PrintingFinishReader? finishes)
    {
        static bool OptionalList(JsonElement card, string key) =>
            !card.TryGetProperty(key, out var list) || (list.ValueKind == JsonValueKind.Array
                && list.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String));

        if (card.ValueKind != JsonValueKind.Object
            || !OptionalList(card, "colors") || !OptionalList(card, "color_identity")
            || !OptionalList(card, "keywords") || !OptionalList(card, "finishes")
            || !OptionalList(card, "produced_mana")
            || (card.TryGetProperty("prices", out var prices) && (prices.ValueKind != JsonValueKind.Object
                || prices.EnumerateObject().Any(p => p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))))
            || (card.TryGetProperty("card_faces", out var faces) && (faces.ValueKind != JsonValueKind.Array
                || faces.EnumerateArray().Any(f => f.ValueKind != JsonValueKind.Object || !OptionalList(f, "colors")))))
            return null;
        if (card.TryGetProperty("id", out var id) && (id.ValueKind != JsonValueKind.String
            || !CardId.TryParse(id.GetString(), out var printing) || (printingId is not null && printing != printingId)))
            return null;
        return CardParser.Parse(card, finishes);
    }

    /// <summary>
    /// Validates the live answer and any disk copy before either can be cached. Only an oracle
    /// search returns a list. All three folders store one card. A name or printing hit also
    /// files the card under its oracle id, only after that upstream id parses as a Guid.
    /// </summary>
    private async Task<(CardDefinition? Card, bool Transient)> LoadCardAsync(
        string path, string apiPath, string? expectedOracle, Guid? expectedPrinting, CancellationToken ct, bool storedOnly = false)
    {
        CardDefinition? def = null;
        Guid oracleId = default;
        JsonElement? SelectCard(JsonElement card)
        {
            var parsed = ParseAnswer(card, expectedPrinting, _finishes);
            if (parsed is null || !CardId.TryParse(parsed.OracleId, out oracleId) || oracleId == Guid.Empty
                || (expectedOracle is not null && parsed.OracleId != expectedOracle))
                return null;
            def = parsed;
            return card;
        }

        JsonElement? FirstCard(JsonElement result) =>
            result.ValueKind == JsonValueKind.Object && result.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0
                ? SelectCard(data[0]) : null;

        var (json, transient) = await LoadOrFetchAsync(path, apiPath, expectedOracle is null ? SelectCard : FirstCard, SelectCard, ct, storedOnly);
        // A reversible variant never becomes the card's default: an oracle-id lookup asks for that itself.
        if (expectedOracle is null && !transient && json.HasValue && def is { } accepted
            && !CardParser.IsReversible(json.Value))
        {
            await SaveDiskAsync(OraclePath(oracleId), json.Value, ct);
            var entry = new CachedDef(accepted, DateTime.UtcNow);
            if (expectedPrinting is null)
                _byOracleId[accepted.OracleId] = entry;
            else
                _byOracleId.TryAdd(accepted.OracleId, entry);
        }
        return (def, transient);
    }

    private static bool TryGetFresh(
        ConcurrentDictionary<string, CachedDef> cache, string key, out CardDefinition? def)
    {
        if (cache.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.CachedAtUtc < CacheTtl)
        {
            def = entry.Def;
            return true;
        }
        def = null;
        return false;
    }


    public async Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default)
    {
        // A non-Guid would otherwise become part of a Scryfall search expression.
        if (!CardId.TryParse(oracleId, out var id))
            return [];
        var encoded = Uri.EscapeDataString($"oracleid:{CardId.Canonical(id)}");
        // Ask for recent printings first, then rank the returned page as in the catalogue.
        var (outcome, json) = await FetchResultAsync($"cards/search?q={encoded}&unique=prints&order=released&dir=desc", ct);
        if (outcome == FetchOutcome.NotFound)
            return [];
        if (json is not { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new PrintingLookupException();

        // Shared mapping with the bulk-data index — the same oracle id must come back
        // identical (back-face image, combined DFC text) whichever source answered.
        var printings = new List<PrintingDto>();
        foreach (var card in data.EnumerateArray())
        {
            if (ScryfallPrintingMapper.Parse(card, _finishes) is { } parsed)
                printings.Add(parsed.Dto);
        }
        return UsualPrinting.Order([.. printings]);
    }

    private readonly ConcurrentDictionary<string, (RulingDto[] Rulings, DateTime CachedAt)> _rulingsByOracleId = new();

    // Scryfall's rulings endpoint requires a printing-specific Scryfall ID, not an oracle ID.
    // GetRulingsAsync resolves an oracleId → scryfallId via printings, then delegates here.
    internal async Task<RulingDto[]> GetRulingsByScryfallIdAsync(string scryfallId, CancellationToken ct = default)
    {
        if (!CardId.TryParse(scryfallId, out var id))
            return [];
        scryfallId = CardId.Canonical(id);
        if (_rulingsByOracleId.TryGetValue(scryfallId, out var mem) && DateTime.UtcNow - mem.CachedAt < CacheTtl)
            return mem.Rulings;

        Directory.CreateDirectory(Path.Combine(_cacheDir, "rulings"));
        var cachePath = Path.Combine(_cacheDir, "rulings", $"{scryfallId}.json");

        // Missing or null text is allowed below. Other types would throw after the file was written.
        static bool OptionalText(JsonElement item, string field) =>
            !item.TryGetProperty(field, out var value) || value.ValueKind is JsonValueKind.String or JsonValueKind.Null;

        static JsonElement? SelectRulings(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
                return null;
            return data.EnumerateArray().All(r => r.ValueKind == JsonValueKind.Object
                && OptionalText(r, "source") && OptionalText(r, "published_at") && OptionalText(r, "comment")) ? result : null;
        }

        // The disk copy is checked too: one written before this check must not be served.
        var (json, transient) = await LoadOrFetchAsync(cachePath, $"cards/{scryfallId}/rulings", SelectRulings, SelectRulings, ct);
        if (transient && json is null)
            throw new RulingsLookupException(); // nothing cached either — retried on the next call

        if (json is null)
        {
            _rulingsByOracleId[scryfallId] = ([], DateTime.UtcNow);
            return [];
        }

        var rulings = json.Value.GetProperty("data").EnumerateArray()
            .Select(r => new RulingDto(
                r.TryGetProperty("source", out var src) ? src.GetString() ?? "" : "",
                r.TryGetProperty("published_at", out var pub) ? pub.GetString() ?? "" : "",
                r.TryGetProperty("comment", out var cmt) ? cmt.GetString() ?? "" : ""))
            .Where(r => r.Comment.Length > 0)
            .ToArray();

        if (!transient)
            _rulingsByOracleId[scryfallId] = (rulings, DateTime.UtcNow);
        return rulings;
    }


    public async Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default)
    {
        // Resolve oracle ID → any printing's Scryfall ID, then fetch rulings by that ID.
        PrintingDto[] printings;
        try
        {
            printings = await GetPrintingsAsync(oracleId, ct);
        }
        catch (PrintingLookupException)
        {
            // The reader asked for rulings, so the failure is worded as theirs.
            throw new RulingsLookupException();
        }
        if (printings.Length == 0)
            return [];
        return await GetRulingsByScryfallIdAsync(printings[0].ScryfallId, ct);
    }

    /// <summary>
    /// Empties the by-name folder when it is full, before a lookup may add a file to it. Reads
    /// the running count, so a miss lists the folder only when the folder is actually full.
    /// </summary>
    private void MakeRoomForName()
    {
        if (Volatile.Read(ref _nameFiles) < _maxNameEntries)
            return;
        var folder = Path.Combine(_cacheDir, "by-name");
        Exception? failure = null;
        try
        {
            foreach (var file in Directory.GetFiles(folder))
            {
                try
                {
                    DeleteFile(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failure = ex; // one locked file must not keep the others
                }
            }

            // Count what is left rather than assume nothing is. A lookup that counted its own
            // file since the read below keeps its count: the swap then does nothing, and a
            // count that is still full only means another trim on the next miss.
            var counted = Volatile.Read(ref _nameFiles);
            Interlocked.CompareExchange(ref _nameFiles, Directory.EnumerateFiles(folder).Count(), counted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex; // the folder could not be listed, so the count stays as it was
        }

        // A cache that cannot be trimmed is still a cache, so the lookup goes on.
        if (failure is not null)
            _logger.LogWarning(failure, "Could not trim the by-name cache: {Folder}", folder);
    }

    // ---- Disk helpers --------------------------------------------

    // Guid-typed so only a parsed id can name a cache file: its canonical form has no
    // separators or dots, which keeps every path inside its folder (#30).
    private string OraclePath(Guid id) => Path.Combine(_cacheDir, "by-oracle", $"{CardId.Canonical(id)}.json");
    private string NamePath(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(_cacheDir, "by-name", $"{safe}.json");
    }
    private string ScryfallPath(Guid id) => Path.Combine(_cacheDir, "by-scryfall", $"{CardId.Canonical(id)}.json");

    private async Task<JsonElement?> LoadDiskAsync(string path, Func<JsonElement, JsonElement?> select, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var json = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct);
            return select(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Disk cache read failed: {Path}", path);
            return null;
        }
    }

    private async Task SaveDiskAsync(string path, JsonElement json, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, json, _jsonOpts, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Disk cache write failed: {Path}", path);
        }
        finally
        {
            try
            { File.Delete(temporary); }
            catch (IOException ex) { _logger.LogDebug(ex, "Could not remove temporary cache file"); }
        }
    }

    /// <summary>
    /// Disk cache first (while younger than <see cref="CacheTtl"/>), else the live API
    /// (saving to disk on success). `Transient` is true for rate limits, 5xx, network
    /// faults, unparseable bodies and bodies the caller's check refuses — outcomes the
    /// caller must NOT cache; on those the
    /// expired disk copy is still returned when one exists, so an outage degrades to
    /// yesterday's prices rather than "card not found". Only a definite 404 comes back
    /// as a cacheable null.
    /// </summary>
    /// <remarks>
    /// Previously any failure returned a bare null that the lookups cached forever, so
    /// one 429 during a busy moment made a real card resolve as "does not exist" for
    /// the rest of the process lifetime — which the AI builder then rejected as
    /// unknown-card and the importer listed as unresolved. The disk cache also had no
    /// expiry, which pinned first-fetch prices for the life of the file.
    /// </remarks>
    private async Task<(JsonElement? Json, bool Transient)> LoadOrFetchAsync(
        string cachePath,
        string apiPath,
        Func<JsonElement, JsonElement?> select,
        Func<JsonElement, JsonElement?> selectDisk,
        CancellationToken ct,
        bool storedOnly = false)
    {
        // A refusal is logged once per lookup, by path only: never the refused body.
        var copyRefused = false;
        JsonElement? CheckDisk(JsonElement stored)
        {
            var usable = selectDisk(stored);
            copyRefused |= usable is null;
            return usable;
        }

        var age = CacheFileAge(cachePath);
        if (age is not null && age < CacheTtl)
        {
            var disk = await LoadDiskAsync(cachePath, CheckDisk, ct);
            if (disk is not null)
                return (disk, false);
        }

        // Stored only is an outage without the call.
        var (outcome, json) = storedOnly ? (FetchOutcome.Transient, null) : await FetchResultAsync(apiPath, ct);
        var answerRefused = false;
        if (outcome == FetchOutcome.Ok)
        {
            json = select(json!.Value);
            answerRefused = json is null;
        }
        var stale = json.HasValue || outcome == FetchOutcome.NotFound || age is null
            ? null
            : await LoadDiskAsync(cachePath, CheckDisk, ct);
        if (answerRefused || copyRefused)
            _logger.LogWarning("Scryfall {Path}: wrong shape (answer refused: {Answer}, stored copy refused: {Copy})",
                apiPath, answerRefused, copyRefused);

        if (json.HasValue)
        {
            await SaveDiskAsync(cachePath, json.Value, ct);
            return (json, false);
        }
        return (stale, outcome != FetchOutcome.NotFound);
    }

    private static TimeSpan? CacheFileAge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? DateTime.UtcNow - info.LastWriteTimeUtc : null;
        }
        catch
        {
            return null;
        }
    }

    // ---- HTTP + rate limit ----------------------------------------

    private enum FetchOutcome { Ok, NotFound, Transient }

    private async Task<(FetchOutcome Outcome, JsonElement? Json)> FetchResultAsync(string path, CancellationToken ct)
    {
        await _rateLimiter.WaitAsync(ct);
        try
        {
            var elapsed = DateTime.UtcNow - _lastRequest;
            if (elapsed < MinInterval)
                await Task.Delay(MinInterval - elapsed, ct);
            _lastRequest = DateTime.UtcNow;

            using var response = await _http.GetAsync(path, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (FetchOutcome.NotFound, null);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Scryfall {Path} → {Status}", path, (int)response.StatusCode);
                return (FetchOutcome.Transient, null);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return (FetchOutcome.Ok, await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Scryfall request failed: {Path}", path);
            return (FetchOutcome.Transient, null);
        }
        finally
        {
            _rateLimiter.Release();
        }
    }

    public void Dispose() => _rateLimiter.Dispose();
}

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

// The query language moved to CardQuery; imported statically so the filter pipelines
// below still read as ParseTypes(q) rather than CardQuery.ParseTypes(q).
using static MtgEngine.Api.Services.CardQuery;

namespace MtgEngine.Api.Services;

/// <summary>
/// Primary IScryfallService implementation backed by Scryfall bulk-data files.
/// Loads two bulk files on startup:
///   oracle_cards   – one card per oracle ID, used for all card lookups by name/oracle.
///   default_cards  – all English printings, used for the set-selector and scryfall-id lookups.
///
/// Falls back to ScryfallService (live API + disk cache) for any miss.
/// </summary>
public sealed class BulkDataService : IScryfallService, IDisposable
{
    private readonly ScryfallService _api;
    private readonly HttpClient _metaClient;      // ScryfallApi — small JSON, proven working
    private readonly HttpClient _downloadClient;  // ScryfallBulk — large files, long timeout
    private readonly ILogger<BulkDataService> _logger;
    private readonly TimeProvider _clock;
    private readonly string _bulkDir;

    private CatalogSnapshot _catalog = new();
    private long _catalogVersion;
    public long CatalogVersion => Interlocked.Read(ref _catalogVersion);

    private sealed class CatalogSnapshot
    {
        // oracle_id → CardDefinition (from oracle_cards file)
        public Dictionary<string, CardDefinition> _byOracleId = new(32_000);
        // lower-case name → oracle_id
        public Dictionary<string, string> _byName = new(32_000, StringComparer.OrdinalIgnoreCase);
        // Whole names and faces under the local lookup's spelling rules → oracle_id
        public Dictionary<string, string> _byAlias = new(NameComparer);
        // Letters-and-digits keys that fit two or more cards, by whole name or else by face
        public HashSet<string> _sharedLetterKeys = new(NameComparer);
        // oracle_id → ordered array of all printings
        public Dictionary<string, PrintingDto[]> _printingsByOracleId = new(32_000);
        // oracle_id → the MTGO catalog id of its first paper printing that has one, else of its newest digital one
        public Dictionary<string, int> _mtgoIdByOracleId = [];
        // (oracle_id, MTGO catalog id) of every digital printing on MTGO
        public HashSet<(string OracleId, int MtgoId)> _digitalMtgoIds = [];
        // scryfall_id → printed name, for reversible printings: preserve their aliases
        public Dictionary<string, string> _reversibleNames = [];
        // oracle_id → cheapest positive USD price across playable printings
        public Dictionary<string, decimal> _minUsdByOracleId = new(32_000);
        // scryfall_id → (oracleId, printing) for every English printing, digital ones
        // included: a collection can hold a digital printing, so it has to resolve by id (#529)
        public Dictionary<string, PrintingEntry> _byScryfallId = new(250_000);
        // oracle_id → a card with no English paper printing (Alchemy and other digital-only cards).
        // Found by id only: names, printing lists and sets stay paper (#529)
        public Dictionary<string, CardDefinition> _digitalOnlyByOracleId = [];
        // Paper cards the oracle file names by a digital printing. Lookups keep them on their newest
        // paper printing, which rows without a pin are shown and valued on (#1174).
        public HashSet<string> _namedByDigital = [];
        // set code → oracle IDs that have a printing in that set
        public Dictionary<string, List<string>> _bySetCode = new(StringComparer.OrdinalIgnoreCase);
        // set code → human-readable set name
        public Dictionary<string, string> _setNames = new(StringComparer.OrdinalIgnoreCase);
        // set code → release date (from released_at on card printings)
        public Dictionary<string, DateOnly> _setReleaseDates = new(StringComparer.OrdinalIgnoreCase);
        // A binder can hold these by id, but the searchable set list stays paper-only (#529).
        public Dictionary<string, (string? Name, DateOnly? ReleasedAt)> _digitalSets = new(StringComparer.OrdinalIgnoreCase);
        // set code → Scryfall set_type (expansion, commander, promo, alchemy, token, ...)
        public Dictionary<string, string> _setTypes = new(StringComparer.OrdinalIgnoreCase);
        // Oracle id → set → preferred printing of each rarity, in usual order.
        public Dictionary<string, Dictionary<string, PrintingDto[]>> _byOracleAndSet = [];

        public CardDefinition[]? Commanders;
        public CommanderPairPolicy.PartnerIndex Partners = new([]);
        public HashSet<string>? Subtypes;

        public int CardCount => _byOracleId.Count + _digitalOnlyByOracleId.Count;

        /// <summary>The card with this oracle id, a digital-only one included.</summary>
        // mutation-gate equivalent `_digitalOnlyByOracleId.GetValueOrDefault(oracleId)?? _byOracleId.GetValueOrDefault(oracleId)`: SettleDigitalCards puts an oracle id in exactly one of the two, so the order of the lookups changes nothing.
        public CardDefinition? Card(string oracleId) =>
            _byOracleId.GetValueOrDefault(oracleId) ?? _digitalOnlyByOracleId.GetValueOrDefault(oracleId);
    }

    /// <summary>
    /// A new catalogue with fewer cards than this share of the loaded one is not taken. Scryfall's
    /// cards only grow: 34,835 in its file of October 2026 and 35,124 in December, with no row
    /// rejected in either, so 5% fewer (about 1,700 cards) is rows we could not read. Printings are
    /// held to the same share; for them that threshold is an assumption, not measured.
    /// </summary>
    private const int MinCardsKeptPercent = 95;

    private const string OracleFile = "oracle_cards.json";
    private const string DefaultFile = "default_cards.json";
    private const string LastRefreshFile = "last-refresh";

    /// <summary>
    /// Downloads over a file already in place, by file name, with their version. Each waits in its
    /// <c>.tmp</c> file until a load has read it and counted it (#1039). One left there by a crash is
    /// not listed here, so it is never read.
    /// </summary>
    private readonly Dictionary<string, string> _pending = [];

    /// <summary>Versions not to fetch again in this run, for when the record on disk could not be written.</summary>
    private readonly Dictionary<string, string> _leftAlone = [];

    /// <summary>Versions fetched while their file in place gave nothing: a refused one is tried only once more.</summary>
    private readonly Dictionary<string, string> _fetchedForNothing = [];

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private volatile bool _ready = false;
    private volatile bool _complete;
    private volatile bool _loadedCleanly;
    private volatile bool _cardsClean;
    private volatile bool _printingsClean;
    /// <summary>Files whose download arrived cut, or whose download file was held, and has another attempt coming.</summary>
    private readonly HashSet<string> _cutDownloads = [];
    /// <summary>The two bulk files as the last load that ran to its end saw them.</summary>
    private string? _loadedFiles;

    /// <summary>Completed once, when the first index build ends, whatever it managed to read.</summary>
    private readonly TaskCompletionSource _firstLoad =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>UTC ticks of the last successful refresh, or zero.</summary>
    private long _lastRefresh;

    private record PrintingEntry(string OracleId, PrintingDto Printing);

    public BulkDataService(
        ScryfallService api,
        IHttpClientFactory httpClientFactory,
        ILogger<BulkDataService> logger,
        IConfiguration config,
        TimeProvider? clock = null)
    {
        _api = api;
        _metaClient = httpClientFactory.CreateClient("ScryfallApi");
        _downloadClient = httpClientFactory.CreateClient("ScryfallBulk");
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _bulkDir = DataLocations.BulkData(config);
        Directory.CreateDirectory(_bulkDir);
        _lastRefresh = ReadLastRefresh();
    }

    // ---- IScryfallService ------------------------------------------------

    // The index dictionaries are plain (non-concurrent) and are only ever written by
    // the rebuild path, which swaps fully-built replacements in. Request paths must
    // never mutate them: a concurrent write during a resize can corrupt the table.
    // API-fallback results are cached inside ScryfallService, so misses stay fast
    // without back-filling here.

    /// <summary>Optional display metadata, never a network lookup or a startup wait.</summary>
    public Task<CardDefinition?> GetLocalByOracleIdAsync(string oracleId, CancellationToken ct = default) =>
        ct.IsCancellationRequested
            ? Task.FromCanceled<CardDefinition?>(ct)
            : Task.FromResult(Volatile.Read(ref _catalog).Card(CardId.Normalize(oracleId)));

    public async Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default)
    {
        // The catalog is keyed by Scryfall's spelling; any Guid form finds the same card.
        oracleId = CardId.Normalize(oracleId);
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        if (catalog.Card(oracleId) is { } def)
            return def;
        _logger.LogDebug("Oracle miss, falling back to API: {Id}", oracleId);
        return await _api.GetByOracleIdAsync(oracleId, ct);
    }

    public async Task<CardDefinition?> GetLocalByNameAsync(string name, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        ct.ThrowIfCancellationRequested();
        var catalog = Volatile.Read(ref _catalog);
        if (catalog._byName.TryGetValue(name, out var oracleId) && catalog._byOracleId.TryGetValue(oracleId, out var exact))
            return exact;
        if (!HasLetterOrDigit(name))
            return null;
        // One hash probe, hit or miss: a collection import asks once per distinct name, and a
        // scan of every name per miss cost 22 s for a file of 5,000 unknown names (#116).
        return catalog._byAlias.TryGetValue(NameKey(name), out var id) ? catalog._byOracleId[id] : null;
    }

    /// <summary>
    /// Whole names take priority, then every leading run of faces ("Who", "Who // What"),
    /// then each later face. A run or face that two cards print names none of them:
    /// "Start" leads two cards, and "Soul Tether" is on the back of three.
    /// </summary>
    private static Dictionary<string, string> BuildAliasIndex(Dictionary<string, string> byName)
    {
        var index = new Dictionary<string, string>(byName.Count, NameComparer);
        var split = new List<(string[] Faces, string OracleId)>();
        foreach (var (name, oracleId) in byName)
        {
            index.TryAdd(NameKey(name), oracleId);
            if (name.Contains(" // ", StringComparison.Ordinal))
                split.Add((FaceKeys(name), oracleId));
        }
        var leading = split.SelectMany(card => Enumerable.Range(1, card.Faces.Length - 1),
                (card, count) => (Key: string.Join(" // ", card.Faces[..count]), card.OracleId))
            .ToLookup(run => run.Key, run => run.OracleId, NameComparer);
        var later = split.SelectMany(card => card.Faces.Skip(1), (card, face) => (Key: face, card.OracleId))
            .ToLookup(face => face.Key, face => face.OracleId, NameComparer);
        foreach (var owners in leading.Concat(later.Where(face => !leading.Contains(face.Key))))
            if (owners.Distinct().Count() == 1)
                index.TryAdd(owners.Key, owners.First());
        return index;
    }

    public bool NamesSeveralCards(string name) => Volatile.Read(ref _catalog)._sharedLetterKeys.Contains(LetterKey(name));

    private static HashSet<string> BuildSharedLetterKeys(Dictionary<string, string> byName)
    {
        var wholes = byName.ToLookup(card => LetterKey(card.Key), card => card.Value, NameComparer);
        var faces = byName.Where(card => card.Key.Contains(" // ", StringComparison.Ordinal))
            .SelectMany(card => card.Key.Split(" // "), (card, face) => (Key: LetterKey(face), OracleId: card.Value))
            .Where(face => !wholes.Contains(face.Key))
            .ToLookup(face => face.Key, face => face.OracleId, NameComparer);
        return wholes.Concat(faces).Where(owners => owners.Distinct().Count() > 1)
            .Select(owners => owners.Key).ToHashSet(NameComparer);
    }

    public async Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        if (catalog._byName.TryGetValue(name, out var oracleId) && catalog._byOracleId.TryGetValue(oracleId, out var def))
            return def;
        _logger.LogDebug("Name miss, falling back to API: {Name}", name);
        return await _api.GetByNameAsync(name, ct);
    }

    public async Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        if (await GetLocalByScryfallIdAsync(scryfallId, ct).ConfigureAwait(false) is { } printed)
            return printed;
        _logger.LogDebug("ScryfallId miss, falling back to API: {Id}", scryfallId);
        return await _api.GetByScryfallIdAsync(scryfallId, ct);
    }

    public Task<CardDefinition?> GetLocalByScryfallIdAsync(string scryfallId, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<CardDefinition?>(ct);
        scryfallId = CardId.Normalize(scryfallId);
        var catalog = Volatile.Read(ref _catalog);
        if (catalog._byScryfallId.TryGetValue(scryfallId, out var entry) && catalog.Card(entry.OracleId) is { } oracle)
            return Task.FromResult<CardDefinition?>(CardParser.WithPrinting(oracle, entry.Printing));
        return Task.FromResult<CardDefinition?>(null);
    }

    /// <summary>
    /// A card as a partner or pool page, or a lookup by name, shows it: one with no picture, or one the
    /// oracle file names by a digital printing, is shown on its usual printing.
    /// </summary>
    private static CardDefinition Shown(CatalogSnapshot catalog, CardDefinition card) =>
        (card.ImageUriSmall is null || catalog._namedByDigital.Contains(card.OracleId))
        && catalog._printingsByOracleId.TryGetValue(card.OracleId, out var printings)
            ? CardParser.WithPrinting(card, printings[0])
            : card;

    public Task<PrintingDto?> GetLocalPrintingAsync(string scryfallId, CancellationToken ct = default) =>
        ct.IsCancellationRequested
            ? Task.FromCanceled<PrintingDto?>(ct)
            : Task.FromResult(Volatile.Read(ref _catalog)._byScryfallId.GetValueOrDefault(CardId.Normalize(scryfallId))?.Printing);

    public int? GetLocalMtgoId(string oracleId) =>
        Volatile.Read(ref _catalog)._mtgoIdByOracleId.TryGetValue(CardId.Normalize(oracleId), out var id) ? id : null;

    public bool IsDigitalMtgoId(string oracleId, int mtgoId) =>
        Volatile.Read(ref _catalog)._digitalMtgoIds.Contains((CardId.Normalize(oracleId), mtgoId));

    public async Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default)
    {
        oracleId = CardId.Normalize(oracleId);
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        if (catalog._printingsByOracleId.TryGetValue(oracleId, out var printings))
            return printings;
        _logger.LogDebug("Printings miss, falling back to API: {Id}", oracleId);
        return await _api.GetPrintingsAsync(oracleId, ct);
    }

    public async Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default)
    {
        oracleId = CardId.Normalize(oracleId);
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        // Use the first known Scryfall ID for this oracle entry so we call the right rulings endpoint.
        if (catalog._printingsByOracleId.TryGetValue(oracleId, out var prints) && prints.Length > 0)
            return await _api.GetRulingsByScryfallIdAsync(prints[0].ScryfallId, ct);
        return await _api.GetRulingsAsync(oracleId, ct); // fallback: let ScryfallService resolve it
    }

    public (string? Name, DateOnly? ReleasedAt) GetLocalSet(string code)
    {
        var catalog = Volatile.Read(ref _catalog);
        if (!catalog._bySetCode.ContainsKey(code))
            return catalog._digitalSets.GetValueOrDefault(code);
        return (catalog._setNames.GetValueOrDefault(code), catalog._setReleaseDates.TryGetValue(code, out var date) ? date : null);
    }

    public async Task<SetSummaryDto[]> GetSetsAsync(string? filterQuery = null, string? colorMode = null, bool matchCase = false, bool matchWord = false, bool useRegex = false, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);

        IEnumerable<KeyValuePair<string, List<string>>> source = catalog._bySetCode;
        Dictionary<string, int>? matchingCounts = null;

        if (!string.IsNullOrWhiteSpace(filterQuery))
        {
            var q = PrepareQuery(filterQuery.Trim(), useRegex);
            var nameFilter = ParseName(q, useRegex);
            var oracleFilter = ParseOracleText(q);
            var either = EitherText(q);
            var formats = ParseFormats(q);
            var search = useRegex ? new RegexSearch(_clock, ct) : null;
            var (types, exclusions, rarity) = ReadTypesAndExclusions(catalog, q, colorMode, sets: true, matchCase, matchWord, search);
            // A rarity count promises what a search of the set keeps, so text is read as search reads it:
            // by subtype too, which a set list without counts leaves out.
            if (rarity.Active)
            {
                matchingCounts = new(StringComparer.OrdinalIgnoreCase);
                (types, exclusions, rarity) = ReadTypesAndExclusions(catalog, q, colorMode, sets: false, matchCase, matchWord, search);
            }
            var nameRegex = nameFilter is null ? null : search?.CompileForCardSearch(nameFilter, matchCase);
            var subtype = rarity.Active && !useRegex && !matchWord ? ResolveSubtype(catalog, nameFilter) : null;
            var (cmcOp, cmcVal) = ParseCmc(q);
            var (colorFilter, multicolor, colorless, colorSet) = ParseColors(q);

            // A bare word is far more likely to name the set than a card inside it.
            // Matching only card text meant "hobbit" listed the Lord of the Rings sets
            // (they contain cards with Hobbit in the name) and not The Hobbit itself.
            // With a format, subtype, rarity or exclusion even a named set needs an eligible printing.
            // Under a rarity filter it stays listed when its count is zero: the word names the set.
            var requirePrinting = formats.Length != 0 || types.NamesSubtype || types.HasExclusion || exclusions.Length != 0 || rarity.Active;
            var namedSets = nameFilter == "" ? [] : MatchSetCodes(catalog, nameFilter ?? q).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var relevantSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!requirePrinting)
                relevantSets.UnionWith(namedSets);

            // Text before exclusions, as search reads them: a pattern has one time budget, and the
            // picker must not spend it on cards the name already drops. The scan is lazy, so
            // matchesText always belongs to the card the loop below holds.
            // mutation-gate equivalent `true`: every card sets it before the loop reads it.
            var matchesText = false;
            var matchingCards = catalog._byOracleId.Values
                .Where(d =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!MatchesFormats(d, formats))
                        return false;
                    matchesText = MatchesText(
                        nameFilter is null ? null : NameHit(d, nameFilter, subtype, matchCase, matchWord, useRegex, nameRegex),
                        oracleFilter is null ? null : MatchesOracleText(d, oracleFilter, matchCase),
                        either);
                    return matchesText || requirePrinting && namedSets.Count != 0;
                })
                .WhereTypes(types)
                .Without(exclusions)
                .Where(d => cmcOp is null || MatchesCmc(d, cmcOp, cmcVal))
                .Where(d => !colorFilter || MatchesColor(d, multicolor, colorless, colorSet, colorMode));
            foreach (var card in matchingCards)
            {
                if (!catalog._byOracleAndSet.TryGetValue(card.OracleId, out var bySet))
                    continue;
                // Each picker entry answers the search for that set alone.
                foreach (var (code, variants) in bySet)
                {
                    if (!matchesText && !namedSets.Contains(code))
                        continue;
                    if (matchingCounts is not null)
                    {
                        if (rarity.Pick(card, variants) is null)
                            continue;
                        // A card in a named set that misses the text lists the set and is not counted.
                        matchingCounts[code] = matchingCounts.GetValueOrDefault(code) + (matchesText ? 1 : 0);
                    }
                    relevantSets.Add(code);
                }
            }

            source = catalog._bySetCode.Where(kv => relevantSets.Contains(kv.Key));
        }

        // Newest first: a set picker is nearly always used to reach a recent set, and
        // alphabetical order buries this month's release somewhere in the middle.
        // Undated sets sort last rather than jumping to the top as DateOnly.MinValue.
        return source
            .Select(kv => new SetSummaryDto(
                kv.Key.ToUpperInvariant(),
                catalog._setNames.TryGetValue(kv.Key, out var name) ? name : kv.Key.ToUpperInvariant(),
                matchingCounts?[kv.Key] ?? kv.Value.Count,
                catalog._setReleaseDates.TryGetValue(kv.Key, out var d) ? d : null))
            .OrderByDescending(s => s.ReleasedAt.HasValue)
            .ThenByDescending(s => s.ReleasedAt)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Set types that represent a genuine new-card release players can build with.
    /// </summary>
    /// <remarks>
    /// Excludes promo, token, memorabilia, art series, minigame, Alchemy (digital-only,
    /// not legal in paper Commander), and reprint-only products such as masters sets.
    /// Without this filter "recent" is dominated by Secret Lairs and promo drops, which
    /// is why the latest-set suggestions were full of cards from nowhere in particular.
    /// </remarks>
    /// <remarks>
    /// "eternal" covers the Universes Beyond bonus sheets (Transformers, Jurassic World,
    /// The Hobbit Eternal). They are Commander-legal releases of new cards, so leaving
    /// them out hid half of a set's launch.
    /// </remarks>
    private static readonly HashSet<string> ReleaseSetTypes = new(StringComparer.OrdinalIgnoreCase)
        { "expansion", "core", "commander", "draft_innovation", "eternal" };

    /// <summary>
    /// How many Commander-legal cards a set needs before it counts as released here.
    /// </summary>
    /// <remarks>
    /// Scryfall carries partially-spoiled sets weeks before release, sometimes with a
    /// single card. Such a set is "the newest" by date but has nothing to suggest from,
    /// so treating it as the latest release silently starves the category.
    /// </remarks>
    private const int MinLegalCardsForRelease = 50;


    /// <summary>
    /// Number of Commander-legal cards in a set.
    /// </summary>
    /// <remarks>
    /// Some sets carry a release set_type yet are entirely outside the format -- the
    /// Marvel sets are standalone products where every card is not_legal. Treating one
    /// as "the latest set" made the suggestions panel offer cards that cannot be played.
    /// </remarks>
    private int CountCommanderLegalCards(CatalogSnapshot catalog, string setCode) =>
        catalog._bySetCode.TryGetValue(setCode, out var oracleIds)
            ? oracleIds.Count(oid => catalog._byOracleId.TryGetValue(oid, out var d) && CommanderRules.IsLegalInCommander(d))
            : 0;

    /// <summary>
    /// The most recently released real sets, newest first.
    /// </summary>
    /// <param name="monthsBack">
    /// Ignored when <paramref name="maxSets"/> is supplied; kept for callers that still
    /// think in time windows.
    /// </param>
    /// <param name="maxSets">
    /// Take this many most-recent sets instead of everything inside a date window. A
    /// window is a poor proxy: Magic ships many products a month, so six months can mean
    /// twenty-plus sets, and the genuinely new cards get lost among them.
    /// </param>
    public async Task<IReadOnlySet<string>> GetRecentSetCodesAsync(int monthsBack = 6, int? maxSets = null, CancellationToken ct = default)
    {
        var sets = await GetRecentSetsAsync(monthsBack, maxSets, ct);
        return new HashSet<string>(sets.Select(s => s.Code), StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);

        // Walk newest-first and record why each set was passed over. When the answer is
        // a set from months ago, the log has to explain what happened to everything
        // newer -- otherwise it just looks like the date sort is broken.
        var skipped = new List<string>();
        var accepted = new List<RecentSetDto>();

        foreach (var kv in catalog._setReleaseDates
                     .OrderByDescending(kv => kv.Value)
                     .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var (code, date) = (kv.Key, kv.Value);
            catalog._setTypes.TryGetValue(code, out var setType);

            // No cutoff on the release date. Scryfall carries sets months ahead, but a
            // set only reaches the card-count threshold below once it is substantially
            // spoiled, and by then players are already building with it.
            string? skipReason =
                setType is null || !ReleaseSetTypes.Contains(setType) ? $"set_type={setType ?? "?"}"
                : null;

            int legal = 0;
            if (skipReason is null)
            {
                legal = CountCommanderLegalCards(catalog, code);
                if (legal == 0)
                    skipReason = "no Commander-legal cards";
                else if (legal < MinLegalCardsForRelease)
                    skipReason = $"only {legal} legal cards — looks partially spoiled";
            }

            if (skipReason is not null)
            {
                // Only the sets ahead of the ones we chose matter; older skips are noise.
                if (skipped.Count < 8 && accepted.Count == 0)
                    skipped.Add($"{code} ({skipReason})");
                continue;
            }

            accepted.Add(new RecentSetDto(
                code, catalog._setNames.TryGetValue(code, out var n) ? n : code.ToUpperInvariant(), date, legal));

            if (maxSets is > 0 && accepted.Count >= maxSets.Value)
                break;
        }

        if (maxSets is not > 0)
        {
            var cutoff = DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-monthsBack));
            accepted = [.. accepted.Where(s => s.ReleasedAt >= cutoff)];
        }

        _logger.LogInformation(
            "Recent sets ({Mode}): {Chosen}. Skipped newer: {Skipped}",
            maxSets is > 0 ? $"latest {maxSets}" : $"{monthsBack}mo",
            accepted.Count == 0
                ? "(none)"
                : string.Join(", ", accepted.Select(s => $"{s.Code} {s.ReleasedAt:yyyy-MM-dd} [{s.LegalCardCount} legal]")),
            skipped.Count == 0 ? "(none)" : string.Join("; ", skipped));

        return accepted;
    }

    /// <summary>Cached list of every Commander-legal commander, built once on first use.</summary>

    public async Task<CardDefinition[]> SearchCommandersAsync(
        string? nameQuery, int limit = 100, string? setCode = null, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);

        catalog.Commanders ??= catalog._byOracleId.Values
            .Where(card => CommanderRules.IsCommanderEligible(card))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var pool = catalog.Commanders;

        // Restrict to one set when asked. Uses the set index rather than the card's
        // canonical SetCode, so a commander reprinted into the set still counts.
        if (!string.IsNullOrWhiteSpace(setCode))
        {
            var inSet = catalog._bySetCode.TryGetValue(setCode.Trim(), out var oracleIds)
                ? new HashSet<string>(oracleIds, StringComparer.OrdinalIgnoreCase)
                : [];
            pool = [.. pool.Where(d => inSet.Contains(d.OracleId))];
        }

        var q = nameQuery?.Trim();
        if (string.IsNullOrEmpty(q))
            return [.. pool.Take(limit)];

        // A query is as likely to name a set as a card. Searching only card names meant
        // "hobbit" returned the five cards with Hobbit in the title and none of the
        // commanders from The Hobbit, which is what someone typing it actually wants.
        var matchedSets = MatchSetCodes(catalog, q);
        var inMatchedSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in matchedSets)
            if (catalog._bySetCode.TryGetValue(code, out var ids))
                inMatchedSets.UnionWith(ids);

        // Someone searching "wolf" wants Wolf commanders, not the six cards with Wolf in
        // the name. Plurals count too -- "wolves" is the natural way to ask.
        var subtype = ResolveSubtype(catalog, q);

        // Prefix matches first -- typing "kro" should surface Krosan before Sakashima
        // of a Thousand Faces just because the latter contains the letters later on.
        // Type and set members come last: an exact name match is the stronger signal.
        var prefix = new List<CardDefinition>();
        var contains = new List<CardDefinition>();
        var byType = new List<CardDefinition>();
        var bySet = new List<CardDefinition>();
        foreach (var d in pool)
        {
            if (d.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                prefix.Add(d);
            else if (d.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                contains.Add(d);
            else if (subtype is not null && d.Subtypes.Contains(subtype, StringComparer.OrdinalIgnoreCase))
                byType.Add(d);
            else if (inMatchedSets.Contains(d.OracleId))
                bySet.Add(d);
        }

        if (matchedSets.Count > 0 || subtype is not null)
            _logger.LogInformation(
                "Commander search '{Query}': {ByName} by name, {ByType} by type {Subtype}, {BySet} by set {Sets}",
                q, prefix.Count + contains.Count, byType.Count, subtype ?? "-",
                bySet.Count, matchedSets.Count == 0 ? "-" : string.Join(",", matchedSets));

        return [.. prefix.Concat(contains).Concat(byType).Concat(bySet).Take(limit)];
    }

    /// <summary>
    /// Set codes whose code or name matches the query. An exact code match ("hob") wins
    /// outright; otherwise any set whose name contains the query counts.
    /// </summary>
    private List<string> MatchSetCodes(CatalogSnapshot catalog, string q)
    {
        if (catalog._setNames.ContainsKey(q))
            return [q];

        var matches = new List<string>();
        foreach (var (code, name) in catalog._setNames)
        {
            // Tokens, art series and the like share their parent's name; they hold no
            // commanders, and including them only widens the scan.
            if (catalog._setTypes.TryGetValue(code, out var t)
                && (t is "token" or "memorabilia" or "art_series" or "minigame"))
                continue;
            if (name.Contains(q, StringComparison.OrdinalIgnoreCase))
                matches.Add(code);
        }
        return matches;
    }

    /// <summary>Every subtype in the corpus, built once. Used to tell a creature type from a word.</summary>
    /// <summary>
    /// The creature type a query names, or null when it names no type at all.
    /// </summary>
    private string? ResolveSubtype(CatalogSnapshot catalog, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;
        return Array.Find(SingularCandidates(query), (catalog.Subtypes ??= new HashSet<string>(catalog._byOracleId.Values.SelectMany(d => d.Subtypes), StringComparer.OrdinalIgnoreCase)).Contains);
    }

    /// <summary>Local only. Resolve the leader and its available partners in the same snapshot.</summary>
    internal async Task<CommanderPartnersDto> SearchPartnersAsync(
        Guid oracleId, bool brawl, string? query, int limit, int offset, CancellationToken ct)
    {
        if (!await WaitReadyAsync(ct))
            throw new CardDataNotReadyException();
        ct.ThrowIfCancellationRequested();
        var catalog = Volatile.Read(ref _catalog);
        var first = catalog.Card(oracleId.ToString()) ?? throw new ResourceNotFoundException("Card not found.");
        var name = query?.Trim();
        var cards = new List<CardDto>();
        var canPair = false;
        var total = 0;
        foreach (var partner in catalog.Partners.Matches(first, brawl))
        {
            ct.ThrowIfCancellationRequested();
            canPair = true;
            if (!string.IsNullOrEmpty(name)
                && !CardQuery.MatchesName(partner.Name, name, matchCase: false, matchWord: false, useRegex: false, compiled: null))
                continue;
            if (total >= offset && cards.Count < limit)
                cards.Add(DomainMapper.ToDto(Shown(catalog, partner)));
            total++;
        }
        return new(canPair, total, [.. cards]);
    }

    public async Task<IReadOnlyDictionary<CardRole, string[]>> GetLegalCardsByRoleAsync(
        IReadOnlySet<ManaColor> commanderColors, int bracket, decimal? maxUsd = null, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);

        var legal = catalog._byOracleId.Values
            .Where(d =>
                // Legality only. No popularity or playability judgement -- a card the
                // model could reasonably want must not be filtered out here.
                d.Legalities.TryGetValue("commander", out var leg) && leg == "legal"
                && !d.CardTypes.HasFlag(Domain.Enums.CardType.Token)
                && !d.Supertypes.Contains("Basic")
                && (commanderColors.Count == 0
                    || d.ColorIdentity.All(c => c == ManaColor.Colorless || commanderColors.Contains(c)))
                && !(d.GameChanger && bracket < 4)
                && WithinBudget(catalog, d, maxUsd))
            .ToArray();

        // Enum order for sections, alphabetical within them: the prompt prefix must be
        // byte-identical across builds for the same colours and bracket, or the
        // prompt cache never hits.
        var byRole = legal
            .GroupBy(CardRoleClassifier.Classify)
            .OrderBy(g => g.Key)
            .ToDictionary(
                g => g.Key,
                g => g.Select(d => d.Name)
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                      .ToArray());

        _logger.LogInformation(
            "Legal pool: {Count} cards for colours [{Colors}] at bracket {Bracket}, "
            + "price ceiling {Ceiling} -- {Breakdown}",
            byRole.Sum(kv => kv.Value.Length), string.Join(",", commanderColors), bracket,
            maxUsd is null ? "none" : $"${maxUsd}",
            string.Join(", ", byRole.Select(kv => $"{kv.Key}={kv.Value.Length}")));

        return byRole;
    }

    /// <summary>
    /// Whether a card's cheapest playable printing is inside the ceiling, if there is one.
    /// </summary>
    /// <remarks>
    /// A price cap has to be a filter, not a request. Asking the model to keep cards under
    /// three dollars while sending it a pool that contains everything, and never telling it
    /// a single price, asks it to recall a market it cannot see — which the doctrine warns
    /// against directly (§0.3: a name is a lookup, not a reason). Measured on a budget
    /// build before this existed: 13 of 99 cards over the ceiling, five of them between
    /// thirteen and sixteen dollars.
    /// <para>
    /// A card with no price on a playable printing is kept. Missing market data is not evidence of
    /// expense, and dropping those would quietly remove everything too new or too obscure
    /// to be priced.
    /// </para>
    /// </remarks>
    private bool WithinBudget(CatalogSnapshot catalog, CardDefinition card, decimal? maxUsd) =>
        maxUsd is not { } ceiling
        // Playable copies sort first, so an unplayable first one means there is no playable copy.
        || (!(catalog._printingsByOracleId.TryGetValue(card.OracleId, out var printings) && printings[0].Unplayable)
            && (!catalog._minUsdByOracleId.TryGetValue(card.OracleId, out var usd) || usd <= ceiling));

    /// <summary>
    /// Every card that could legally go in this commander's deck, narrowed by a free-text
    /// query, for the user to browse and pick from directly.
    /// </summary>
    /// <remarks>
    /// Deliberately has no model in the loop and no ranking beyond match quality. The
    /// suggestion lists are short on purpose now, so this is the escape hatch: when the
    /// judge cuts a card the player wanted, they can still go and find it.
    /// </remarks>
    /// <summary>
    /// Terms that say a card is about what this commander is about: its own creature
    /// types, and the ability words and keywords its rules text turns on.
    /// </summary>
    /// <remarks>
    /// Deliberately drawn from the commander itself rather than a hand-written list, so
    /// it works for any commander without anyone maintaining a table of archetypes.
    /// </remarks>
    private static string[] CommanderSignals(CardDefinition? commander)
    {
        if (commander is null)
            return [];

        var signals = new List<string>(commander.Subtypes);

        // Ability words and keywords are the capitalised terms in the rules text --
        // Ferocious, Menace, Landfall. Skipping the first word of each sentence avoids
        // picking up ordinary sentence starts.
        var text = commander.OracleText ?? string.Empty;
        bool sentenceStart = true;
        foreach (var raw in text.Split([' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = raw.Trim('(', ')', ',', '.', ':', ';', '—', '-', '"');
            bool endsSentence = raw.EndsWith('.') || raw.EndsWith(':') || raw.Contains('\n');

            if (!sentenceStart && word.Length > 3 && char.IsUpper(word[0])
                && word.All(char.IsLetter) && !signals.Contains(word, StringComparer.OrdinalIgnoreCase))
                signals.Add(word);

            sentenceStart = endsSentence;
        }

        return [.. signals];
    }

    /// <summary>
    /// The card types the commander's own rules text rewards, as a flag mask, read from the
    /// text rather than from any hard-coded card or archetype list. A "noncreature spell"
    /// commander rewards every spell type; an artifact- or enchantment-matters commander
    /// rewards that type. This is what lets a spell-matters commander pull instants and
    /// sorceries into the relevance ranking instead of only on-type creatures. Empty when the
    /// text names no card type it cares about.
    /// </summary>
    private static CardType CommanderTypeAxes(CardDefinition? commander)
    {
        var text = commander?.OracleText;
        if (string.IsNullOrEmpty(text))
            return CardType.None;

        var t = text.ToLowerInvariant();
        var axes = CardType.None;

        // "noncreature spell" rewards every spell type (lands are not spells).
        if (t.Contains("noncreature spell"))
            axes |= CardType.Instant | CardType.Sorcery | CardType.Enchantment
                  | CardType.Artifact | CardType.Planeswalker;

        if (t.Contains("instant or sorcery") || t.Contains("instant and sorcery")
            || t.Contains("instants and sorceries") || t.Contains("instants or sorceries"))
            axes |= CardType.Instant | CardType.Sorcery;

        // A commander that cares about a permanent type by name rewards that type.
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"\bartifacts?\b"))
            axes |= CardType.Artifact;
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"\benchantments?\b"))
            axes |= CardType.Enchantment;

        return axes;
    }

    /// <summary>
    /// Reorders a relevance-ranked sequence so each card-type bucket is spread evenly through
    /// the result in proportion to its size, preserving relevance order within a bucket. A card
    /// at position i of a bucket of n lands at fraction (i + 0.5) / n; sorting every card by
    /// that fraction interleaves the buckets proportionally. The top slice — the window that
    /// gets synergy-scored — therefore mirrors the pool's real card-type mix instead of being
    /// dominated by the most common type. Deterministic and type-agnostic: a single-type input
    /// comes back in relevance order, and no card or type is named.
    /// </summary>
    internal static IEnumerable<CardDefinition> InterleaveByType(IEnumerable<CardDefinition> ranked)
    {
        var list = ranked as IReadOnlyList<CardDefinition> ?? ranked.ToList();

        var sizes = new Dictionary<CardType, int>();
        foreach (var d in list)
        {
            var b = PrimaryTypeBucket(d);
            sizes[b] = sizes.TryGetValue(b, out var n) ? n + 1 : 1;
        }

        var seen = new Dictionary<CardType, int>();
        return list
            .Select(d =>
            {
                var b = PrimaryTypeBucket(d);
                int i = seen.TryGetValue(b, out var v) ? v : 0;
                seen[b] = i + 1;
                return (Card: d, Frac: (i + 0.5) / sizes[b]);
            })
            .OrderBy(x => x.Frac) // stable: equal fractions keep relevance order
            .Select(x => x.Card);
    }

    /// <summary>One representative card-type bucket for a card. Creatures bucket as creatures
    /// even when they carry another type (Artifact Creature); everything else buckets by its
    /// most prominent non-creature type.</summary>
    private static CardType PrimaryTypeBucket(CardDefinition d)
    {
        foreach (var t in new[]
                 {
                     CardType.Creature, CardType.Land, CardType.Planeswalker, CardType.Battle,
                     CardType.Artifact, CardType.Enchantment, CardType.Instant, CardType.Sorcery,
                 })
        {
            if ((d.CardTypes & t) != CardType.None)
                return t;
        }
        return CardType.None;
    }

    public async Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
        IReadOnlySet<ManaColor> commanderColors,
        CardDefinition? commander = null,
        string? query = null,
        IReadOnlySet<string>? setCodes = null,
        bool gameChangersOnly = false,
        Domain.Enums.CardType types = Domain.Enums.CardType.None,
        int? cmcMin = null,
        int? cmcMax = null,
        int limit = 50,
        int offset = 0,
        CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);

        IEnumerable<CardDefinition> pool;
        if (setCodes is { Count: > 0 })
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var code in setCodes)
                if (catalog._bySetCode.TryGetValue(code, out var setIds))
                    ids.UnionWith(setIds);
            pool = ids.Select(id => catalog._byOracleId.TryGetValue(id, out var d) ? d : null)
                      .Where(d => d is not null)!;
        }
        else
        {
            pool = catalog._byOracleId.Values;
        }

        pool = pool.Where(d =>
            CommanderRules.IsLegalInCommander(d)
            // The commander is already in the deck; offering it back is noise, and it
            // ranks first now that ordering rewards matching the commander.
            && !string.Equals(d.OracleId, commander?.OracleId, StringComparison.OrdinalIgnoreCase)
            && !d.CardTypes.HasFlag(Domain.Enums.CardType.Token)
            && !d.Supertypes.Contains("Basic")
            && (!gameChangersOnly || d.GameChanger)
            // Types are alternatives: ticking Creature and Artifact means either.
            && (types == Domain.Enums.CardType.None || (d.CardTypes & types) != Domain.Enums.CardType.None)
            && (cmcMin is null || d.Cmc >= cmcMin)
            && (cmcMax is null || d.Cmc <= cmcMax)
            && (commanderColors.Count == 0
                || d.ColorIdentity.All(c => c == ManaColor.Colorless || commanderColors.Contains(c))));

        // Every term must match somewhere on the card. Typing "destroy target creature"
        // should narrow, not return ten thousand cards containing any of those words;
        // and read as a focus, "wolf token" means wolf-token cards, not wolves plus
        // everything that makes a token.
        var terms = (query ?? string.Empty)
            .Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (terms.Length > 0)
        {
            var subtypes = terms.Select(term => ResolveSubtype(catalog, term)).ToArray();

            // Rank by how directly the card answers the query. When a term names a real
            // creature type, being that type outranks having the word in the title:
            // searching "wolf" should lead with Wolves, not Wolf Strike and Wolf's Quarry.
            static int TermTier(CardDefinition d, string term, string? subtype)
            {
                bool isType = subtype is not null
                    && d.Subtypes.Contains(subtype, StringComparer.OrdinalIgnoreCase);
                bool namePrefix = d.Name.StartsWith(term, StringComparison.OrdinalIgnoreCase);

                if (isType)
                    return namePrefix ? 0 : 1;
                if (namePrefix)
                    return 2;
                if (d.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return 3;
                return (d.OracleText?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                    ? 4 : int.MaxValue;
            }

            // A card is out if any term misses; among survivors, rank by the strongest
            // match, so a Wolf that also says "token" leads over one that only says both
            // in its rules text.
            int MatchTier(CardDefinition d)
            {
                int best = int.MaxValue;
                for (int i = 0; i < terms.Length; i++)
                {
                    int tier = TermTier(d, terms[i], subtypes[i]);
                    if (tier == int.MaxValue)
                        return int.MaxValue;
                    best = Math.Min(best, tier);
                }
                return best;
            }

            pool = pool
                .Select(d => (Card: d, Tier: MatchTier(d)))
                .Where(x => x.Tier != int.MaxValue)
                .OrderBy(x => x.Tier)
                .ThenBy(x => x.Card.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Card);
        }
        else
        {
            // With no query this used to fall back to alphabetical, so every category's
            // browse list opened on whatever sorted first -- a Marvel card called
            // Abomination, for a Wolf commander. Rank by how much a card echoes the
            // commander instead: shares a creature type, or names an ability word its
            // rules text turns on. Nothing is filtered out, only ordered.
            // Three layers keep this honest across archetypes, none of them naming a card or
            // a specific type:
            //   (1) relevance rewards not only on-type creatures but also the card TYPES the
            //       commander's own text rewards (a "noncreature spell" commander pulls in
            //       instants/sorceries), read from the commander — see CommanderTypeAxes;
            //   (2) the on-type-creature bonus is capped so a common creature type can't run
            //       away with the ranking;
            //   (3) the ranked list is interleaved across card-type buckets in proportion to
            //       the pool itself, so the slice that gets scored mirrors the pool's real type
            //       mix instead of being flooded by whichever type is most common — see
            //       InterleaveByType. A genuinely single-type pool stays single-type.
            var signals = CommanderSignals(commander);
            var typeAxes = CommanderTypeAxes(commander);

            if (signals.Length == 0 && typeAxes == CardType.None)
            {
                pool = pool.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                int Relevance(CardDefinition d)
                {
                    int subtypeScore = 0, textScore = 0;
                    foreach (var s in signals)
                    {
                        if (d.Subtypes.Contains(s, StringComparer.OrdinalIgnoreCase))
                            subtypeScore += 3;
                        else if (d.OracleText?.Contains(s, StringComparison.OrdinalIgnoreCase) == true)
                            textScore += 2;
                    }
                    // (1) on-axis by card type even with no shared creature type; (2) cap the
                    // subtype contribution so many common types can't dwarf a real payoff.
                    int axisScore = (d.CardTypes & typeAxes) != CardType.None ? 3 : 0;
                    return Math.Min(subtypeScore, 6) + textScore + axisScore;
                }

                var ranked = pool
                    .Select(d => (Card: d, Rank: Relevance(d)))
                    .OrderByDescending(x => x.Rank)
                    .ThenBy(x => x.Card.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.Card);

                pool = InterleaveByType(ranked); // (3)
            }
        }

        var all = pool.ToArray();
        var page = all.Skip(offset).Take(limit).Select(d => Shown(catalog, d)).ToArray();

        return (page, all.Length);
    }

    /// <summary>
    /// True when the card debuted in one of these sets rather than being reprinted into
    /// them.
    /// </summary>
    /// <remarks>
    /// Modern Commander products are largely reprints, so "new from the latest sets"
    /// was offering cards like Thran Dynamo, first printed in 1998. Filtering on the
    /// debut printing is what makes the heading true.
    /// </remarks>
    private bool DebutedIn(CatalogSnapshot catalog, string oracleId, IReadOnlySet<string> setCodes)
    {
        if (!catalog._printingsByOracleId.TryGetValue(oracleId, out var prints) || prints.Length == 0)
            return false;

        DateOnly? earliest = null;
        foreach (var p in prints)
        {
            if (p.SetCode is not null
                && catalog._setReleaseDates.TryGetValue(p.SetCode, out var d)
                && (earliest is null || d < earliest))
                earliest = d;
        }

        DateOnly? target = null;
        foreach (var code in setCodes)
            if (catalog._setReleaseDates.TryGetValue(code, out var d) && (target is null || d < target))
                target = d;

        if (earliest is null || target is null)
            return false;

        // Prerelease promos and Secret Lair tie-ins ship days before the set proper, so
        // an exact date match would wrongly disqualify genuinely new cards.
        return earliest >= target.Value.AddDays(-14);
    }

    public async Task<string[]> GetRecentCardNamesAsync(
        IReadOnlySet<string> setCodes,
        IReadOnlySet<ManaColor> commanderColors,
        IReadOnlySet<string>? allowedRarities = null,
        bool debutOnly = false,
        CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(256);
        var rarity = allowedRarities is { Count: > 0 } ? new RarityFilter(allowedRarities) : null;

        // Iterate set codes in a fixed order: HashSet enumeration order is not part of
        // its contract, and callers depend on this list being stable to build a
        // reproducible, cacheable prompt.
        foreach (var setCode in setCodes.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            if (!catalog._bySetCode.TryGetValue(setCode, out var oracleIds))
                continue;
            foreach (var oid in oracleIds)
            {
                ct.ThrowIfCancellationRequested();
                if (!catalog._byOracleId.TryGetValue(oid, out var def))
                    continue;
                // A later named set may have the requested rarity even when this one doesn't.
                if (rarity is not null && rarity.Pick(def, catalog._byOracleAndSet[oid][setCode]) is null)
                    continue;
                if (!seen.Add(oid))
                    continue;
                // Not-legal cards (Un-sets, Alchemy, standalone Universes Beyond
                // products) must never be spotlighted -- they cannot go in the deck.
                if (!CommanderRules.IsLegalInCommander(def))
                    continue;
                if (debutOnly && !DebutedIn(catalog, oid, setCodes))
                    continue;
                // Skip tokens, basic lands, and commander-illegal card types
                if (def.Supertypes.Contains("Basic"))
                    continue;
                if (def.CardTypes.HasFlag(Domain.Enums.CardType.Token))
                    continue;
                // Color identity check
                if (commanderColors.Count > 0 &&
                    !def.ColorIdentity.All(c => c == ManaColor.Colorless || commanderColors.Contains(c)))
                    continue;
                names.Add(def.Name);
            }
        }

        // Returns the full candidate set in a deterministic order. Truncating here
        // would bias the result (alphabetically, or by whichever set sorted first),
        // and shuffling here would make every caller's prompt unreproducible and
        // uncacheable. Callers pick their own subset via DeterministicSample.
        return [.. names];
    }

    private sealed class RarityFilter(IReadOnlySet<string> included)
    {
        public HashSet<string> Excluded { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Active => included.Count > 0 || Excluded.Count > 0;

        private bool Includes(string rarity) => included.Count == 0 || included.Contains(rarity);

        public bool Matches(string rarity) => Includes(rarity) && !Excluded.Contains(rarity);

        // A minus rejects the card if ANY eligible printing matches it, even after
        // finding a positive match. Missing rarity follows CardParser.WithPrinting.
        public PrintingDto? Pick(CardDefinition card, IEnumerable<PrintingDto> choices)
        {
            PrintingDto? match = null;
            foreach (var printing in choices)
            {
                var rarity = printing.Rarity ?? card.Rarity ?? string.Empty;
                if (Excluded.Contains(rarity))
                    return null;
                if (match is null && Includes(rarity))
                {
                    match = printing;
                    if (Excluded.Count == 0)
                        break;
                }
            }
            return match;
        }
    }

    private (TypeFilter Types, Func<CardDefinition, bool>[] Exclusions, RarityFilter Rarity) ReadTypesAndExclusions(
        CatalogSnapshot catalog,
        string q,
        string? colorMode,
        bool sets = false,
        bool matchCase = false,
        bool matchWord = false,
        RegexSearch? search = null)
    {
        var useRegex = search is not null;
        var rarity = new RarityFilter(ParseRarities(q));
        if (useRegex && IsRawPattern(q))
            return (ParseTypes(q), [], rarity);
        RefuseGluedFilters(q);
        if (!q.Contains('-'))
            return (ParseTypes(q), [], rarity);

        var terms = new List<string>();
        var types = ParseTypes(q, terms);
        var exclusions = new List<Func<CardDefinition, bool>>(terms.Count);
        foreach (var term in terms)
        {
            if (ParseRarities(term) is { Count: > 0 } rarities)
                rarity.Excluded.UnionWith(rarities);
            else
                exclusions.Add(Positive(term));
        }
        return (types, [.. exclusions], rarity);

        // Compile each positive predicate once, against the same snapshot as the
        // rest of the query. A card in several sets is excluded by any one of them.
        Func<CardDefinition, bool> Positive(string term)
        {
            if (ParseSet(term) is { } code)
            {
                var ids = catalog._bySetCode.GetValueOrDefault(code)?.ToHashSet();
                return card => ids?.Contains(card.OracleId) == true;
            }
            if (ParseCmc(term) is ({ } op, var value))
                return card => MatchesCmc(card, op, value);
            if (ParseColors(term) is (true, var multi, var colorless, var colors))
                return card => MatchesColor(card, multi, colorless, colors, colorMode);
            if (ParseFormats(term) is [var pool])
                return card => pool.InCardPool(card);
            if (ParseOracleText(term) is { Length: > 0 } text)
                return card => MatchesOracleText(card, text, matchCase);
            if (EitherText(term) && ParseName(term, useRegex) is { Length: > 0 } name)
            {
                var regex = search?.CompileForCardSearch(name, matchCase);
                var subtype = sets || useRegex || matchWord ? null : ResolveSubtype(catalog, name);
                return card => MatchesName(useRegex ? card.Name : LiteralText(card.Name, name), name, matchCase, matchWord, useRegex, regex)
                    || (subtype is not null && card.Subtypes.Contains(subtype, StringComparer.OrdinalIgnoreCase));
            }
            throw new InvalidRequestException(UnsupportedMinus);
        }
    }

    // The name half of the text filter, one reading for search and the set picker's counts.
    // A quote in the text matches either spelling in a stored name. A pattern sees the original.
    private static bool NameHit(CardDefinition card, string filter, string? subtype, bool matchCase, bool matchWord, bool useRegex, Func<string, bool>? compiled) =>
        MatchesName(!useRegex && filter.Contains('"') ? FoldQuotes(card.Name) : card.Name, filter, matchCase, matchWord, useRegex, compiled)
        || (subtype is not null && card.Subtypes.Contains(subtype, StringComparer.OrdinalIgnoreCase));

    public async Task<CardDefinition[]> SearchAsync(string query, int limit = 20, int offset = 0, string sortBy = "name", string sortDir = "asc", bool matchCase = false, bool matchWord = false, bool useRegex = false, string? colorMode = null, bool literalName = false, CancellationToken ct = default)
    {
        await WaitReadyAsync(ct);
        var catalog = Volatile.Read(ref _catalog);
        query = query.Trim();

        var q = literalName ? "" : PrepareQuery(query, useRegex);
        var nameFilter = literalName ? query : ParseName(q, useRegex);
        var oracleFilter = ParseOracleText(q);
        var either = EitherText(q);
        var formats = ParseFormats(q);
        var search = useRegex ? new RegexSearch(_clock, ct) : null;
        var (types, exclusions, rarity) = ReadTypesAndExclusions(catalog, q, colorMode, matchCase: matchCase, matchWord: matchWord, search: search);
        // As in latest-set browse, prefer the newest matching set, then its usual variant.
        var sets = ParseSets(q).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(code => catalog._setReleaseDates.GetValueOrDefault(code))
            .ThenBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var (cmcOp, cmcVal) = ParseCmc(q);
        var (colorFilter, multicolor, colorless, colorSet) = ParseColors(q);
        var descending = sortDir.Equals("desc", StringComparison.OrdinalIgnoreCase);

        // Compile the regex once, with a match timeout, before scanning ~35k names.
        var nameRegex = nameFilter is null ? null : search?.CompileForCardSearch(nameFilter, matchCase);
        // Even a single character can be an invalid pattern. Valid short queries still return no cards.
        if (query.Length < 2)
            return [];

        // "wolves" can match the Wolf subtype in search. By-name only matches titles.
        var subtype = literalName || useRegex || matchWord ? null : ResolveSubtype(catalog, nameFilter);

        IEnumerable<CardDefinition> cards = catalog._byOracleId.Values;
        if (sets.Length > 0)
        {
            cards = sets.SelectMany(code => catalog._bySetCode.GetValueOrDefault(code) ?? [])
                .Distinct()
                .Select(oid => catalog._byOracleId.GetValueOrDefault(oid))
                .OfType<CardDefinition>();
        }

        PrintingDto? Printing(CardDefinition card)
        {
            if (sets.Length == 0)
                return catalog._printingsByOracleId.GetValueOrDefault(card.OracleId)?[0];
            var bySet = catalog._byOracleAndSet[card.OracleId];
            var choices = sets.Length == 1
                ? bySet[sets[0]]
                : sets.SelectMany(code => bySet.GetValueOrDefault(code) ?? []);
            return rarity.Pick(card, choices);
        }

        // Scan each oracle id once, even for a bare name. The name index can
        // hold only one id per spelling and would drop ties before paging.
        var filtered = cards
            .Where(d =>
            {
                ct.ThrowIfCancellationRequested();
                if (!MatchesFormats(d, formats))
                    return false;
                bool? named = nameFilter is null ? null
                    : NameHit(d, nameFilter, subtype, matchCase, matchWord, useRegex, nameRegex);
                return MatchesText(named,
                    oracleFilter is null ? null : MatchesOracleText(d, oracleFilter, matchCase),
                    either);
            })
            .WhereTypes(types)
            .Without(exclusions)
            .Where(d => !rarity.Active || (sets.Length == 0
                ? rarity.Matches(Printing(d)?.Rarity ?? d.Rarity ?? string.Empty)
                : Printing(d) is not null))
            .Where(d => cmcOp is null || MatchesCmc(d, cmcOp, cmcVal))
            .Where(d => !colorFilter || MatchesColor(d, multicolor, colorless, colorSet, colorMode));

        // Only the name key reverses. Group priority, odd initials last and
        // the oracle id tie-breaker must stay fixed across page boundaries.
        IOrderedEnumerable<CardDefinition> sorted;
        if (sortBy.Equals("cmc", StringComparison.OrdinalIgnoreCase))
        {
            sorted = descending
                ? filtered.OrderByDescending(d => d.Cmc).ThenBy(d => d.Name)
                : filtered.OrderBy(d => d.Cmc).ThenBy(d => d.Name);
        }
        else if (sortBy.Equals("popular", StringComparison.OrdinalIgnoreCase))
        {
            // Scryfall's card data carries the rank; 1 is the most played. Only the rank reverses.
            var ranked = filtered.OrderBy(d => d.EdhrecRank is null);
            sorted = (descending ? ranked.ThenByDescending(d => d.EdhrecRank) : ranked.ThenBy(d => d.EdhrecRank))
                .ThenBy(d => d.Name, StringComparer.InvariantCultureIgnoreCase);
        }
        else
        {
            var text = !useRegex && sortBy.Equals("name", StringComparison.OrdinalIgnoreCase) ? nameFilter : null;
            var groups = filtered
                .OrderBy(d => text is null ? NameMatch.Other : RankName(d.Name, text))
                .ThenBy(d => d.Name.Length == 0 || !char.IsLetterOrDigit(d.Name[0]));
            sorted = descending
                ? groups.ThenByDescending(d => d.Name, StringComparer.InvariantCultureIgnoreCase)
                : groups.ThenBy(d => d.Name, StringComparer.InvariantCultureIgnoreCase);
        }

        var results = sorted
            .ThenBy(d => d.OracleId, StringComparer.Ordinal)
            .Skip(offset)
            .Take(limit)
            // A literal name is the by-name lookup's fallback: lookups keep the card's record (#1174).
            .Select(d => literalName ? Shown(catalog, d)
                : Printing(d) is { } printing ? CardParser.WithPrinting(d, printing) : d)
            .ToArray();

        if (results.Length > 0 || offset > 0)
            return results;
        return []; // An empty filtered catalog result must not become an unrelated fuzzy-name hit.
    }

    // ---- Refresh logic ---------------------------------------------------

    /// <summary>
    /// Downloads bulk files if Scryfall has updated them since our local copy,
    /// then rebuilds the in-memory indexes.
    /// Called by BulkDataRefreshWorker on startup and daily thereafter.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Checking Scryfall bulk-data for updates…");

        var meta = await FetchBulkMetaAsync(ct);
        if (meta is null)
        {
            _logger.LogWarning("Could not reach Scryfall bulk-data API; will use existing files if present");
        }

        bool changed = false;

        if (meta?.OracleCards is not null)
            changed |= await DownloadIfStaleAsync(meta.OracleCards, OracleFile, ct);

        if (meta?.DefaultCards is not null)
            changed |= await DownloadIfStaleAsync(meta.DefaultCards, DefaultFile, ct);

        // Load on first run regardless of whether we downloaded, and again after a load that did not
        // finish. A load that ran to its end is not repeated over the same files.
        if (changed || _pending.Count > 0 || (NeedsRetry && BulkFilesSeen() != _loadedFiles))
            await RebuildIndexesAsync();

        if (await IsUpToDateAsync(meta, ct))
            RecordRefresh();
    }

    /// <summary>
    /// True when Scryfall named both files, both in place hold that version or a newer one, and the
    /// last load read them whole (which <see cref="NeedsRetry"/> answers for <see cref="IsComplete"/> too).
    /// </summary>
    private async Task<bool> IsUpToDateAsync(BulkMeta? meta, CancellationToken ct)
    {
        return meta is { OracleCards: { } cards, DefaultCards: { } printings }
            && await HoldsAsync(OracleFile, cards) && await HoldsAsync(DefaultFile, printings)
            && !NeedsRetry;

        async Task<bool> HoldsAsync(string file, BulkEntry entry)
        {
            var path = Path.Combine(_bulkDir, file);
            return File.Exists(path) && await IsVersionCurrentAsync(path + ".meta", entry.UpdatedAt, ct);
        }
    }

    private void RecordRefresh()
    {
        var now = _clock.GetUtcNow();
        Interlocked.Exchange(ref _lastRefresh, now.UtcTicks);
        try
        {
            File.WriteAllText(Path.Combine(_bulkDir, LastRefreshFile), now.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not record when the card data was refreshed");
        }
    }

    private long ReadLastRefresh()
    {
        try
        {
            return DateTimeOffset.TryParseExact(ReadMarker(Path.Combine(_bulkDir, LastRefreshFile)), "O",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.UtcTicks : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read when the card data was last refreshed");
            return 0;
        }
    }

    private string BulkFilesSeen() => string.Join('|', new[] { OracleFile, DefaultFile }
        .Select(name => new FileInfo(Path.Combine(_bulkDir, name)))
        .Select(file => file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-"));

    /// <summary>True until the last load read both bulk files whole, or while a cut or held download is owed another try.</summary>
    internal bool NeedsRetry => !_loadedCleanly || _cutDownloads.Count > 0 || _pending.Count > 0;

    /// <summary>True when the loaded catalogue holds both cards and printings.</summary>
    public bool IsComplete => _complete;

    /// <summary>True once the first load has ended, whatever it managed to read.</summary>
    public bool FirstLoadEnded => _firstLoad.Task.IsCompleted;

    /// <summary>
    /// When the card data was last seen to be what Scryfall publishes, whether or not there was
    /// anything to download. Kept beside the files, so a restart knows it; null when never, and when
    /// it lies in the future: a clock that was wrong then would make old cards look fresh.
    /// </summary>
    public DateTimeOffset? LastSuccessfulRefresh =>
        Interlocked.Read(ref _lastRefresh) is var ticks and not 0 && ticks <= _clock.GetUtcNow().UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    // ---- Internal --------------------------------------------------------

    /// <summary>
    /// Waits (bounded) for the first index build to end; after that it answers at once. A warm restart parses the local bulk
    /// files in well under the cap, so briefly waiting here beats sending one request
    /// per card through the 110 ms-serialized live API. A cold first run — where the
    /// download itself takes minutes — falls through after the timeout and degrades to
    /// the API for callers that allow it. Local-only readers skip lookups on false.
    /// Daily rebuilds leave the old indexes readable until the replacements are swapped in.
    /// </summary>
    public async Task<bool> WaitReadyAsync(CancellationToken ct)
    {
        if (_ready)
            return true;
        // The delay is the request's own: a caller that leaves stops waiting, and its timer
        // goes with it rather than running out the thirty seconds.
        await Task.WhenAny(_firstLoad.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));
        ct.ThrowIfCancellationRequested();
        return _ready;
    }

    internal async Task RebuildIndexesAsync()
    {
        await _loadLock.WaitAsync();
        try
        {
            // With nothing loaded and no recorded count, only the files in place can say what a
            // download is held to, so they are read first.
            var read = _ready;
            if (!read && _pending.Keys.Any(file => RecordedCount(file) == 0))
            {
                await LoadCatalogAsync(takeDownloads: false);
                read = true;
            }

            // Nothing is refused before the files in place have been read: then it is tried once more.
            if (!await TryTakeDownloadsAsync(read) && !read)
                await TryTakeDownloadsAsync(read: true);
        }
        finally
        {
            _firstLoad.TrySetResult();
            _loadLock.Release();
        }
    }

    /// <summary>
    /// Loads with the waiting downloads. When one is not taken, refused or because a file is in use,
    /// the files in place are read instead, unless nothing in them changed since they were loaded.
    /// </summary>
    private async Task<bool> TryTakeDownloadsAsync(bool read)
    {
        var before = BulkFilesSeen();
        try
        {
            if (await LoadCatalogAsync(takeDownloads: true, read))
                return true;
        }
        catch (Exception ex) when (_pending.Count > 0 && ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "A bulk file is in use; the download is kept and tried again later");
        }
        if (!_ready || BulkFilesSeen() != before)
            await LoadCatalogAsync(takeDownloads: false);
        // Something newer was not taken, so the next check comes soon.
        _loadedCleanly = false;
        return false;
    }

    /// <summary>
    /// Reads both bulk files and swaps the catalogue in if it may replace the loaded one. With
    /// <paramref name="takeDownloads"/>, a waiting download is read in place of its file and then
    /// takes that file's place or not. False, with nothing swapped, when one was not taken.
    /// </summary>
    private async Task<bool> LoadCatalogAsync(bool takeDownloads, bool read = false)
    {
        var catalog = new CatalogSnapshot();

        var oraclePath = SourcePath(OracleFile, takeDownloads);
        var defaultPath = SourcePath(DefaultFile, takeDownloads);

        var sw = Stopwatch.StartNew();
        _loadedCleanly = false;
        var seen = BulkFilesSeen();

        var cards = await LoadFileAsync(oraclePath, stats => LoadOracleCards(oraclePath, catalog, stats),
            () => catalog._byOracleId.Count + catalog._digitalOnlyByOracleId.Count);
        var printings = await LoadFileAsync(defaultPath, stats => LoadDefaultCards(defaultPath, catalog, stats),
            () => catalog._byScryfallId.Count);
        SettleDigitalCards(catalog);
        _loadedFiles = seen;

        if (takeDownloads && !TakeDownloads(catalog, cards, printings, read))
            return false;

        // A bad or vanished file never takes away what an earlier load could answer.
        var complete = cards.Whole && printings.Whole;
        if ((_complete && !complete) || (_ready && !cards.Any) || (_cardsClean && !cards.Whole))
        {
            _logger.LogWarning("Card data is incomplete; keeping the catalogue already loaded");
            return true;
        }

        // A format change that CardParser rejects row by row leaves a whole-looking file with
        // few cards (#1034). With nothing loaded the count held is zero, so a start takes what it can.
        var held = _catalog.CardCount;
        if (IsFarFewer(catalog.CardCount, held))
        {
            _logger.LogError(
                "The new card data holds {New} cards where {Held} are loaded, under {Percent}% of them; "
                + "keeping the loaded catalogue. If the drop is real, restart the API to take it",
                catalog.CardCount, held, MinCardsKeptPercent);
            return true;
        }

        catalog.Partners = new(catalog._byOracleId.Values);
        sw.Stop();
        _logger.LogInformation(
            "Bulk indexes ready: {Oracle} oracle cards, {Prints} printing groups, {Scryfall} scryfall IDs ({Ms}ms)",
            catalog._byOracleId.Count, catalog._printingsByOracleId.Count, catalog._byScryfallId.Count, sw.ElapsedMilliseconds);

        // The derived caches are computed lazily from the indexes just replaced;
        // without this reset they keep serving the previous corpus until restart.
        catalog.Commanders = null;
        catalog.Subtypes = null;

        Volatile.Write(ref _catalog, catalog);
        Interlocked.Increment(ref _catalogVersion);
        _complete = complete;
        _loadedCleanly = complete;
        _cardsClean = cards.Whole;
        _printingsClean = printings.Whole;
        // A catalogue with no cards is never ready: every lookup would answer "not found".
        _ready = cards.Any;
        if (cards.Whole)
            RecordCount(OracleFile, catalog.CardCount);
        if (printings.Whole)
            RecordCount(DefaultFile, catalog._byScryfallId.Count);
        return true;
    }

    private string SourcePath(string file, bool takeDownloads) =>
        Path.Combine(_bulkDir, takeDownloads && _pending.ContainsKey(file) ? file + ".tmp" : file);

    private static bool IsFarFewer(int count, int held) => count * 100 < held * MinCardsKeptPercent;

    /// <summary>
    /// Puts each waiting download that read whole, with about as many entries as before or more, in
    /// its file's place. Refused downloads are discarded and the file stays. False when any was not taken.
    /// With <paramref name="read"/> false the files in place have not been read, so none is discarded.
    /// </summary>
    private bool TakeDownloads(CatalogSnapshot catalog, FileLoad cards, FileLoad printings, bool read)
    {
        var passed = true;
        foreach (var (file, version) in _pending.ToArray())
        {
            var path = Path.Combine(_bulkDir, file);
            var oracle = file == OracleFile;
            var count = oracle ? catalog.CardCount : catalog._byScryfallId.Count;
            var loaded = oracle ? _catalog.CardCount : _catalog._byScryfallId.Count;
            var whole = (oracle ? cards : printings).Whole;
            // A file in place that was read and is not whole refuses only as far as it could be read,
            // and one that gave nothing refuses nothing: a damaged download is better than no cards,
            // unless its version was already refused.
            var held = !read || (oracle ? _cardsClean : _printingsClean) ? Math.Max(RecordedCount(file), loaded) : loaded;
            var nothingInPlace = read && loaded == 0 && count > 0;

            if ((!whole && (!nothingInPlace || WasRefused(path, version))) || IsFarFewer(count, held))
            {
                passed = false;
                if (!read)
                    continue;
                if (!whole)
                    Refuse(path, version);
                else
                {
                    _logger.LogError(
                        "The downloaded {File} holds {New} entries where {Held} were held, under {Percent}% of them; "
                        + "keeping the file already there. If the drop is real, move {File} out of {Folder} "
                        + "and restart the API", file, count, held, MinCardsKeptPercent, file, _bulkDir);
                    RecordRefused(path, version);
                }
                DeleteDownload(path + ".tmp");
                _pending.Remove(file);
            }
            else
            {
                // The version is written after the file: a crash between the two only downloads it again.
                try
                {
                    File.Move(path + ".tmp", path, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // This file is in use and waits; the other one is still taken.
                    _logger.LogWarning(ex, "{File} is in use; the download is kept and tried again later", file);
                    passed = false;
                    continue;
                }

                _pending.Remove(file);
                var recorded = RecordedCount(file);
                if (IsFarFewer(count, recorded))
                    _logger.LogError(
                        "Took the downloaded {File} with {New} entries where {Recorded} were recorded, under {Percent}% "
                        + "of them: the file in place was damaged", file, count, recorded, MinCardsKeptPercent);
                try
                {
                    File.WriteAllText(path + ".meta", version);
                    if (!whole)
                        FetchAgainOnce(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not record the version of {File}", file);
                    _leftAlone[file] = version;
                }
            }
        }
        return passed;
    }

    /// <summary>A held temporary file can stay until the next download overwrites it.</summary>
    private void DeleteDownload(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {File}", Path.GetFileName(path));
        }
    }

    /// <summary>
    /// How many entries the last accepted version of a file held, kept beside it so that a restart
    /// can still tell a much smaller download. Zero when there is no readable record.
    /// </summary>
    private int RecordedCount(string file)
    {
        try
        {
            return int.TryParse(ReadMarker(Path.Combine(_bulkDir, file + ".count")), out var count) ? count : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read how many entries {File} held", file);
            return 0;
        }
    }

    private void RecordCount(string file, int count)
    {
        try
        {
            File.WriteAllText(Path.Combine(_bulkDir, file + ".count"), count.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not record how many entries {File} holds", file);
        }
    }

    /// <summary>Leaves this version alone from now on, across restarts.</summary>
    private void RecordRefused(string path, string version)
    {
        _leftAlone[Path.GetFileName(path)] = version;
        try
        {
            File.WriteAllText(path + ".refused", version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not record that {File} was refused", Path.GetFileName(path));
        }
    }

    /// <summary>What one bulk file gave: any cards at all, and the file whole rather than cut or damaged.</summary>
    private record struct FileLoad(bool Any, bool Whole);

    /// <summary>
    /// Parses one bulk file. It is cut or damaged, and is fetched again, when it gives no cards, its
    /// last line does not parse or more than 1% of its rows are unreadable. Fewer unreadable rows are
    /// skipped. A file that cannot be opened, or a failure that is not about its content, propagates
    /// and leaves the file as current: the next load reads it.
    /// </summary>
    private async Task<FileLoad> LoadFileAsync(string path, Action<ParseStats> load, Func<int> count)
    {
        if (!File.Exists(path))
        {
            _logger.LogWarning("{File} not found — using the live API", Path.GetFileName(path));
            return default;
        }

        var stats = new ParseStats();
        var damaged = false;
        try
        {
            // Parsing is CPU-bound and takes seconds; keep it off the caller's thread.
            await Task.Run(() => load(stats));
        }
        // Only a broken array file gets this far: a bad row is caught where it is read.
        catch (Exception ex) when (IsContentError(ex))
        {
            _logger.LogError(ex, "Could not read {File}", Path.GetFileName(path));
            damaged = true;
        }

        var any = count() > 0;
        var bad = stats.BadLines + stats.BadRows;
        if (any && !damaged && !stats.LastLineBad && bad * 100 <= stats.Rows + stats.BadLines)
        {
            if (bad > 0)
                _logger.LogWarning("Skipped {Count} unreadable rows in {File}", bad, Path.GetFileName(path));
            return new(true, true);
        }
        _logger.LogWarning("{File} is damaged or holds no cards ({Count} unreadable rows)", Path.GetFileName(path), bad);
        FetchAgainOnce(path);
        return new(any, false);
    }

    /// <summary>What the JSON reader and its elements throw for text or a card they cannot take.</summary>
    private static bool IsContentError(Exception ex) =>
        ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException;

    /// <summary>
    /// Drops the <c>.meta</c> of a bad file so the next refresh downloads it again, once for each
    /// version Scryfall publishes: a file that is bad at the source waits for a newer one. The
    /// version already fetched again is kept beside the file, so a restart remembers it.
    /// </summary>
    private void FetchAgainOnce(string path)
    {
        var meta = path + ".meta";
        var marker = path + ".refetched";
        try
        {
            if (!File.Exists(meta))
                return;
            var version = File.ReadAllText(meta);
            if (ReadMarker(marker) == version)
                return;
            File.WriteAllText(marker, version);
            File.Delete(meta);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not mark {File} to be fetched again", Path.GetFileName(path));
        }
    }

    private static string? ReadMarker(string marker) => File.Exists(marker) ? File.ReadAllText(marker) : null;

    /// <summary>Refused on disk, or in this run when that could not be written.</summary>
    private bool WasRefused(string path, string version) =>
        _leftAlone.GetValueOrDefault(Path.GetFileName(path)) == version || IsRefused(path, version);

    /// <summary>
    /// Whether this version was left alone after two cut downloads. An unreadable record counts as
    /// none, so it cannot stop the refresh.
    /// </summary>
    private bool IsRefused(string path, string version)
    {
        try
        {
            return ReadMarker(path + ".refused") == version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read whether {File} was refused", Path.GetFileName(path));
            return false;
        }
    }

    /// <summary>
    /// A download that arrived cut or damaged over a file already there. It gets one more attempt, soon;
    /// after that the version is left alone, and <c>.refused</c> remembers that across a restart, until
    /// the file in place gives nothing.
    /// </summary>
    private void Refuse(string path, string version)
    {
        var name = Path.GetFileName(path);
        _cutDownloads.Remove(name);
        _logger.LogWarning("The download of {File} arrived cut off or damaged; keeping the file already there", name);
        try
        {
            if (ReadMarker(path + ".refetched") == version)
            {
                File.WriteAllText(path + ".refused", version);
                return;
            }
            File.WriteAllText(path + ".refetched", version);
            _cutDownloads.Add(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // With no record of this attempt there is no limit to hold, so no quick retry.
            _logger.LogWarning(ex, "Could not record the cut download of {File}", name);
        }
    }

    /// <summary>
    /// Whether a downloaded file stops part way: its last non-blank line is not JSON. The
    /// closing bracket of the array shape counts as whole.
    /// </summary>
    private static async Task<bool> IsCutAsync(FileStream file, CancellationToken ct)
    {
        for (var size = 64L * 1024; ; size *= 2)
        {
            var start = Math.Max(0, file.Length - size);
            file.Position = start;
            var bytes = new byte[file.Length - start];
            await file.ReadExactlyAsync(bytes, ct);
            var text = System.Text.Encoding.UTF8.GetString(bytes).TrimEnd();
            var from = text.LastIndexOf('\n');
            if (from < 0 && start > 0)
                continue;

            var last = text[(from + 1)..].TrimEnd(',');
            if (last == "]")
                return false;
            try
            {
                using var doc = JsonDocument.Parse(last);
                return false;
            }
            catch (JsonException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Streams the card objects out of a bulk file.
    /// </summary>
    /// <remarks>
    /// Handles both shapes Scryfall has published: a single JSON array, and the
    /// newline-delimited form it serves now. Line-at-a-time parsing also keeps peak
    /// memory flat, where the array path had to hold the whole 500 MB document.
    /// The yielded element is only valid inside the caller's loop body.
    /// </remarks>
    private static IEnumerable<JsonElement> EnumerateCards(string path, ParseStats stats)
    {
        using var reader = new StreamReader(path);

        foreach (var el in ReadCards(reader, stats))
            yield return el;
    }

    /// <summary>Hands each card to <paramref name="read"/>; one it cannot take is counted and skipped.</summary>
    private static void ForEachRow(string path, ParseStats stats, Action<JsonElement> read)
    {
        foreach (var card in EnumerateCards(path, stats))
        {
            stats.Rows++;
            try
            {
                read(card);
            }
            catch (Exception ex) when (IsContentError(ex))
            {
                stats.BadRows++;
            }
        }
    }

    internal sealed class ParseStats
    {
        /// <summary>Lines that are not JSON.</summary>
        public int BadLines;
        /// <summary>Whether the last line read was one of them.</summary>
        public bool LastLineBad;
        /// <summary>Cards read as JSON, and those of them with a value nothing can take.</summary>
        public int Rows;
        public int BadRows;
    }

    /// <inheritdoc cref="EnumerateCards"/>
    internal static IEnumerable<JsonElement> ReadCards(TextReader reader, ParseStats? stats = null)
    {
        while (reader.Peek() is ' ' or '\t' or '\r' or '\n')
            reader.Read();

        if (reader.Peek() == '[')
        {
            foreach (var el in ReadArrayCards(reader))
                yield return el;
            yield break;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            // Tolerate the array file's punctuation in case a mixed file turns up.
            var trimmed = line.TrimEnd(',', '\r');
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed is "[" or "]")
                continue;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch (JsonException)
            {
                if (stats is not null)
                {
                    stats.BadLines++;
                    stats.LastLineBad = true;
                }
                continue;
            }

            if (stats is not null)
                stats.LastLineBad = false;
            using (doc)
                yield return doc.RootElement;
        }
    }

    private static IEnumerable<JsonElement> ReadArrayCards(TextReader reader)
    {
        reader.Read(); // opening array
        while (true)
        {
            while (reader.Peek() is ' ' or '\t' or '\r' or '\n')
                reader.Read();
            if (reader.Peek() == ']')
            {
                reader.Read();
                yield break;
            }
            if (reader.Peek() != '{')
                throw new JsonException("Expected a card object in the bulk array.");
            var text = new System.Text.StringBuilder();
            var depth = 0;
            var quoted = false;
            var escaped = false;
            do
            {
                var next = reader.Read();
                if (next < 0)
                    throw new JsonException("Incomplete card object in the bulk array.");
                var c = (char)next;
                text.Append(c);
                if (quoted)
                {
                    if (escaped)
                        escaped = false;
                    else if (c == '\\')
                        escaped = true;
                    else if (c == '"')
                        quoted = false;
                }
                else if (c == '"')
                    quoted = true;
                else if (c == '{')
                    depth++;
                else if (c == '}')
                    depth--;
            } while (depth > 0);
            using (var document = JsonDocument.Parse(text.ToString()))
                yield return document.RootElement;
            while (reader.Peek() is ' ' or '\t' or '\r' or '\n')
                reader.Read();
            if (reader.Peek() == ',')
                reader.Read();
            else if (reader.Peek() != ']')
                throw new JsonException("Expected a separator in the bulk array.");
        }
    }

    /// <summary>
    /// Scryfall layouts that are not cards anyone can put in a deck.
    /// </summary>
    /// <remarks>
    /// The oracle file is not a list of playable cards: a tenth of it is art cards, tokens,
    /// emblems and format-specific supplements. Indexing them made them real everywhere at
    /// once -- search returned them, the card modal opened them, and the AI candidate pool
    /// counted them as legal.
    /// <para>
    /// It also produced commanders that cannot work. An art card carries the front-face name
    /// twice, a <c>type_line</c> of "Card // Card", and an <b>empty colour identity</b> -- so
    /// choosing one as a commander made every card in Magic colour-legal, and the candidate
    /// pool went from 12,063 cards to 30,727 with no creature types in it for the build to
    /// find a tribe in.
    /// </para>
    /// <para>
    /// Measured against the current file: 2,243 art_series, 910 token, 291 front_card, 207
    /// planar, 102 scheme, 87 emblem, 80 double_faced_token and 33 vanguard -- 3,953 of
    /// 36,494 entries. Layouts for real cards that merely happen to be illegal in a format
    /// are deliberately absent: legality is a separate question from whether the thing is a
    /// card at all, and is decided per format elsewhere.
    /// </para>
    /// </remarks>
    private static readonly HashSet<string> NonCardLayouts = new(StringComparer.OrdinalIgnoreCase)
    {
        "art_series",
        "front_card",
        "token",
        "double_faced_token",
        "emblem",
        "planar",
        "scheme",
        "vanguard",
    };

    /// <summary>Non-card layouts and tokens identified by their type line on any layout.</summary>
    internal static bool IsNonCard(JsonElement card) =>
        (card.TryGetProperty("layout", out var layout)
            && layout.GetString() is { } name
            && NonCardLayouts.Contains(name))
        // Role tokens can have the same "flip" layout as a playable card.
        || (card.TryGetProperty("type_line", out var type)
            && type.GetString() is { } line
            && line.Split(' ').Contains("Token", StringComparer.OrdinalIgnoreCase));

    private void LoadOracleCards(string path, CatalogSnapshot catalog, ParseStats stats)
    {
        var byOracleId = new Dictionary<string, CardDefinition>(32_000);
        var byName = new Dictionary<string, string>(32_000, StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation("Parsing oracle_cards.json…");

        var digital = new Dictionary<string, CardDefinition>();
        int nonCards = 0;
        int rejected = 0;

        ForEachRow(path, stats, card =>
        {
            if (card.TryGetProperty("lang", out var lang) && lang.GetString() != "en")
                return;

            if (IsNonCard(card))
            {
                nonCards++;
                return;
            }

            var def = CardParser.Parse(card);
            if (def is null)
            {
                rejected++;
                return;
            }

            // Every value is read before the card is filed, so a row that cannot be read leaves nothing.
            var isDigital = card.TryGetProperty("digital", out var dig) && dig.GetBoolean();

            // The file names each card by one printing. A digital one there does not make the card
            // digital-only: SettleDigitalCards decides once the printings are known (#529).
            if (isDigital)
                digital[def.OracleId] = def;
            else
            {
                byOracleId[def.OracleId] = def;
                byName[def.Name] = def.OracleId;
            }
        });

        _logger.LogInformation(
            "Oracle index: {Cards} cards, {Skipped} non-card entries skipped "
            + "(art, tokens, emblems, format supplements), {Rejected} card rows rejected",
            byOracleId.Count, nonCards, rejected);

        catalog._byOracleId = byOracleId;
        catalog._byName = byName;
        catalog._digitalOnlyByOracleId = digital;
    }

    /// <summary>
    /// Settles each card the oracle file names by a digital printing (#529). One with an English paper
    /// printing is a paper card (Palinchron, Wyluli Wolf: about a thousand of them), so it joins the
    /// catalogue on its newest paper printing. The rest stay digital-only, found by id alone. Then the
    /// alias index is built over every paper name. LoadOracleCards leaves every such card in
    /// <c>_digitalOnlyByOracleId</c>; this keeps there only the ones with no paper printing.
    /// </summary>
    private void SettleDigitalCards(CatalogSnapshot catalog)
    {
        var named = catalog._digitalOnlyByOracleId;
        catalog._digitalOnlyByOracleId = [];
        foreach (var (oracleId, card) in named)
        {
            if (catalog._printingsByOracleId.TryGetValue(oracleId, out var printings))
            {
                // Not the usual printing: an owned row without a pin must not move to another price (#1174).
                catalog._byOracleId[oracleId] = CardParser.WithPrinting(card, UsualPrinting.Newest(printings));
                catalog._namedByDigital.Add(oracleId);
                catalog._byName[card.Name] = oracleId;
            }
            else
                catalog._digitalOnlyByOracleId[oracleId] = card;
        }
        // Other sites' lists write a reversible printing's own name ("Propaganda // Propaganda").
        foreach (var (scryfallId, printedName) in catalog._reversibleNames)
        {
            var oracleId = catalog._byScryfallId[scryfallId].OracleId;
            if (catalog._byOracleId.ContainsKey(oracleId))
                catalog._byName.TryAdd(printedName, oracleId);
        }
        catalog._byAlias = BuildAliasIndex(catalog._byName);
        catalog._sharedLetterKeys = BuildSharedLetterKeys(catalog._byName);
        _logger.LogInformation("Digital-only cards, found by id alone: {Cards}", catalog._digitalOnlyByOracleId.Count);
    }

    private void LoadDefaultCards(string path, CatalogSnapshot catalog, ParseStats stats)
    {
        var printings = new Dictionary<string, List<PrintingDto>>(32_000);
        // Digital printings with an MTGO id: many older cards are on MTGO only in those (#272).
        var digitalOnMtgo = new Dictionary<string, List<PrintingDto>>();
        var scryfallIdx = new Dictionary<string, PrintingEntry>(250_000);
        // Published with scryfallIdx: a read that throws part-way must leave neither.
        var reversibleNames = new Dictionary<string, string>();
        var setIdx = new Dictionary<string, HashSet<string>>(500, StringComparer.OrdinalIgnoreCase);
        var setNames = new Dictionary<string, string>(500, StringComparer.OrdinalIgnoreCase);
        var setReleaseDates = new Dictionary<string, DateOnly>(500, StringComparer.OrdinalIgnoreCase);
        var setTypes = new Dictionary<string, string>(500, StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation("Parsing default_cards.json…");
        // Every printing passes here, the oracle file's included, so this reader alone reports finishes (#633).
        var finishes = new PrintingFinishReader(_logger);

        ForEachRow(path, stats, card =>
        {
            if (card.TryGetProperty("lang", out var lang) && lang.GetString() != "en")
                return;

            var oid = CardParser.OracleId(card);
            var setType = card.TryGetProperty("set_type", out var stEl) ? stEl.GetString() ?? "" : "";

            if (oid is null)
                return;

            // Shared mapping with the live-API path; skips art-less printings.
            var parsed = ScryfallPrintingMapper.Parse(card, finishes, catalog.Card(oid)?.ScryfallId);
            if (parsed is null)
                return;
            var dto = parsed.Value.Dto;
            var setCode = dto.SetCode;
            var setName = dto.SetName;
            var isDigital = card.TryGetProperty("digital", out var dig) && dig.GetBoolean();

            scryfallIdx[dto.ScryfallId] = new PrintingEntry(oid, dto);
            // A digital printing resolves by its id and nothing else (#529): printing lists, sets and
            // prices stay paper, so a picker never offers a printing no one can own on paper.
            if (isDigital)
            {
                var (name, date) = catalog._digitalSets.GetValueOrDefault(setCode);
                if (dto.SetRelease != default && (date is null || dto.SetRelease < date))
                    date = dto.SetRelease;
                catalog._digitalSets[setCode] = (name ?? setName, date);
                if (dto.DomainPrices.MtgoId is not null)
                {
                    if (!digitalOnMtgo.TryGetValue(oid, out var online))
                        digitalOnMtgo[oid] = online = [];
                    online.Add(dto);
                }
                return;
            }

            if (parsed.Value.IsReversible && card.TryGetProperty("name", out var printedName)
                && printedName.GetString() is { } reversibleName)
                reversibleNames[dto.ScryfallId] = reversibleName;

            if (!printings.TryGetValue(oid, out var list))
            {
                list = new List<PrintingDto>(4);
                printings[oid] = list;
            }
            list.Add(dto);

            // Build set-code → oracle-id index and set name lookup
            if (setCode.Length > 0)
            {
                if (!setIdx.TryGetValue(setCode, out var setList))
                {
                    setList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    setIdx[setCode] = setList;
                }
                setList.Add(oid);
                if (setName.Length > 0)
                    setNames.TryAdd(setCode, setName);
                // released_at is per printing, and promos folded into a set can carry
                // later dates. The set released when its first card did, so keep the
                // earliest -- TryAdd would have frozen whichever card the file listed first.
                var releaseDate = dto.SetRelease;
                if (releaseDate != default)
                {
                    if (!setReleaseDates.TryGetValue(setCode, out var known) || releaseDate < known)
                        setReleaseDates[setCode] = releaseDate;
                }
                if (setType.Length > 0)
                    setTypes.TryAdd(setCode, setType);
            }
        });

        // Use each set's earliest release for all its variants, independent of file order (#529).
        catalog._printingsByOracleId = printings.ToDictionary(
            kv => kv.Key,
            kv =>
            {
                foreach (var printing in kv.Value)
                    printing.SetRelease = setReleaseDates.GetValueOrDefault(printing.SetCode);
                return UsualPrinting.Order([.. kv.Value]);
            });
        // Among digital printings the newest, whatever the file's order. A paper id below replaces it, by the usual order.
        var mtgoIds = digitalOnMtgo.ToDictionary(kv => kv.Key, kv => UsualPrinting.Newest([.. kv.Value]).DomainPrices.MtgoId!.Value);
        foreach (var (oracleId, ordered) in catalog._printingsByOracleId)
        {
            if (ordered.Select(p => p.DomainPrices.MtgoId).FirstOrDefault(id => id is not null) is { } id)
                mtgoIds[oracleId] = id;
        }
        catalog._mtgoIdByOracleId = mtgoIds;
        catalog._digitalMtgoIds = digitalOnMtgo.SelectMany(kv => kv.Value, (kv, p) => (kv.Key, p.DomainPrices.MtgoId!.Value)).ToHashSet();
        // Reset the price window within each set, as UsualPrinting.InSet does.
        // Only sets with variants need sorting. Keep references to the original DTOs.
        catalog._byOracleAndSet = catalog._printingsByOracleId.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.GroupBy(p => p.SetCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Count() == 1
                        ? group.ToArray()
                        : UsualPrinting.Order([.. group]).DistinctBy(p => p.Rarity, StringComparer.OrdinalIgnoreCase).ToArray(),
                    StringComparer.OrdinalIgnoreCase));

        // What the card actually costs to acquire: the cheapest playable printing.
        // A staple reprinted at bulk rates is a budget card however much its first printing
        // goes for, and a price filter that read the newest printing would say otherwise.
        catalog._minUsdByOracleId = catalog._printingsByOracleId
            .Select(kv => (kv.Key, Min: kv.Value
                .Where(p => !p.Unplayable)
                .Select(p => p.Prices?.Usd)
                .Where(v => v is > 0)
                .DefaultIfEmpty(null)
                .Min()))
            .Where(x => x.Min is not null)
            .ToDictionary(x => x.Key, x => x.Min!.Value);

        catalog._byScryfallId = scryfallIdx;
        catalog._reversibleNames = reversibleNames;
        catalog._bySetCode = setIdx.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        catalog._setNames = setNames;
        catalog._setReleaseDates = setReleaseDates;
        catalog._setTypes = setTypes;
    }

    // ---- Bulk-data metadata & download -----------------------------------

    private record BulkMeta(BulkEntry? OracleCards, BulkEntry? DefaultCards);
    private record BulkEntry(string Name, string DownloadUri, DateTimeOffset UpdatedAt);

    private async Task<BulkMeta?> FetchBulkMetaAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _metaClient.GetAsync("bulk-data", ct);
            if (!response.IsSuccessStatusCode)
                return null;

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

            if (!doc.RootElement.TryGetProperty("data", out var data))
                return null;

            BulkEntry? oracle = null, defaults = null;
            var missingUri = new List<string>();
            foreach (var entry in data.EnumerateArray())
            {
                var type = entry.TryGetProperty("type", out var t) ? t.GetString() : null;
                var name = entry.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                DateTimeOffset updatedAt = default;
                if (entry.TryGetProperty("updated_at", out var ua))
                    DateTimeOffset.TryParse(ua.GetString(), out updatedAt);

                // Scryfall replaced download_uri (a JSON array) with jsonl_download_uri
                // (gzipped newline-delimited JSON). Reading only the old field made every
                // entry look unusable, so refreshes quietly stopped for months.
                var uri = (entry.TryGetProperty("jsonl_download_uri", out var ju) ? ju.GetString() : null)
                          ?? (entry.TryGetProperty("download_uri", out var u) ? u.GetString() : null);

                if (uri is null)
                {
                    if (type is "oracle_cards" or "default_cards")
                        missingUri.Add(type);
                    continue;
                }
                var be = new BulkEntry(name, uri, updatedAt);
                if (type == "oracle_cards")
                    oracle = be;
                if (type == "default_cards")
                    defaults = be;
            }

            // Never let a schema change downgrade itself into "nothing to do".
            if (missingUri.Count > 0)
                _logger.LogError(
                    "Scryfall bulk-data entries {Types} have no recognised download URI — " +
                    "the API shape has changed and card data will go stale",
                    string.Join(", ", missingUri));

            return new BulkMeta(oracle, defaults);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch bulk-data metadata");
            return null;
        }
    }

    /// <summary>
    /// A read-only stream that replays a few already-consumed bytes before continuing
    /// with the underlying stream. Lets us sniff a magic number without buffering the
    /// whole (hundreds of megabytes) body.
    /// </summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
    {
        private int _prefixPos;

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_prefixPos < prefix.Length)
            {
                int n = Math.Min(buffer.Length, prefix.Length - _prefixPos);
                prefix.Span.Slice(_prefixPos, n).CopyTo(buffer);
                _prefixPos += n;
                return n;
            }
            return inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_prefixPos < prefix.Length)
                return ValueTask.FromResult(Read(buffer.Span));
            return inner.ReadAsync(buffer, ct);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A missing or unreadable version record leaves the local version unknown.</summary>
    private async Task<bool> IsVersionCurrentAsync(string metaPath, DateTimeOffset updatedAt, CancellationToken ct)
    {
        try
        {
            return File.Exists(metaPath)
                && DateTimeOffset.TryParse(await File.ReadAllTextAsync(metaPath, ct), out var saved)
                && saved >= updatedAt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read {File}", Path.GetFileName(metaPath));
            return false;
        }
    }

    /// <summary>Null when another program holds the download file: the file is then owed another try, soon.</summary>
    private FileStream? OpenDownload(string tmpPath, string fileName, Func<string, FileStream> open)
    {
        try
        {
            return open(tmpPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The download file of {File} is in use; the download is tried again soon", fileName);
            _cutDownloads.Add(fileName);
            return null;
        }
    }

    private async Task<bool> DownloadIfStaleAsync(BulkEntry entry, string fileName, CancellationToken ct)
    {
        var localPath = Path.Combine(_bulkDir, fileName);
        var metaPath = localPath + ".meta";

        var version = entry.UpdatedAt.ToString("O");
        // A refusal keeps a good file. Once a load has run and this one gave nothing, there is none to
        // keep, so the version is fetched once more.
        var nothingLoaded = _loadedFiles is not null
            && (fileName == OracleFile ? _catalog.CardCount : _catalog._byScryfallId.Count) == 0;
        if (File.Exists(localPath) && WasRefused(localPath, version)
            && !(nothingLoaded && _fetchedForNothing.GetValueOrDefault(fileName) != version))
            return false;
        // A download already waiting for this version is tried again, not fetched again.
        if (_pending.GetValueOrDefault(fileName) == version && File.Exists(localPath + ".tmp"))
            return false;

        if (File.Exists(localPath) && await IsVersionCurrentAsync(metaPath, entry.UpdatedAt, ct))
        {
            _logger.LogInformation("Bulk file {File} is current (Scryfall: {At})", fileName, entry.UpdatedAt);
            return false;
        }

        _logger.LogInformation("Downloading {Name} → {File}…", entry.Name, fileName);
        try
        {
            using var response = await _downloadClient.GetAsync(entry.DownloadUri,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var tmpPath = localPath + ".tmp";
            await using (var raw = await response.Content.ReadAsStreamAsync(ct))
            await using (var dest = OpenDownload(tmpPath, fileName, File.Create))
            {
                if (dest is null)
                    return false;
                // The file that waited is overwritten from here on.
                _pending.Remove(fileName);
                // Whether the body still needs decompressing depends on the URL, the
                // Content-Encoding header, and whether the handler already unwrapped it.
                // The first two bytes settle it without having to reason about all three.
                var head = new byte[2];
                int got = await raw.ReadAtLeastAsync(head, 2, throwOnEndOfStream: false, ct);
                await using var src = new PrefixedStream(head.AsMemory(0, got), raw);

                if (got == 2 && head[0] == 0x1f && head[1] == 0x8b)
                {
                    await using var gz = new GZipStream(src, CompressionMode.Decompress);
                    await gz.CopyToAsync(dest, ct);
                }
                else
                {
                    await src.CopyToAsync(dest, ct);
                }
            }

            var size = new FileInfo(tmpPath).Length / 1_048_576.0;
            if (nothingLoaded)
                _fetchedForNothing[fileName] = version;

            // With no file yet, even a cut one is worth reading: the load marks it as cut. Over a file
            // already there, the download stays aside until a load has read and counted it.
            if (!File.Exists(localPath))
            {
                File.Move(tmpPath, localPath);
                await File.WriteAllTextAsync(metaPath, version, ct);
            }
            else
            {
                bool cut;
                await using (var written = OpenDownload(tmpPath, fileName, File.OpenRead))
                {
                    if (written is null)
                        return false;
                    cut = await IsCutAsync(written, ct);
                }
                if (cut)
                {
                    DeleteDownload(tmpPath);
                    Refuse(localPath, version);
                    return false;
                }
                _pending[fileName] = version;
            }

            _cutDownloads.Remove(fileName);
            _logger.LogInformation("Downloaded {File} ({Size:F1} MB)", fileName, size);
            return true;
        }
        // Our own cancellation ends the refresh. A source that timed out is a failed download.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to download {File}", fileName);
            return false;
        }
    }

    public void Dispose() => _loadLock.Dispose();
}

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

// ---- Plain-text deck list parser ----------------------------------------

public static class DeckListParser
{
    /// <summary>No sane list wants more copies than a playset of basics per line.</summary>
    internal const int MaxQuantityPerLine = 99;

    private static readonly HashSet<string> SectionHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Deck", "Sideboard", "Commander", "Companion", "Maybeboard", "About",
        "Land", "Lands", "Creature", "Creatures", "Instant", "Instants",
        "Sorcery", "Sorceries", "Enchantment", "Enchantments",
        "Artifact", "Artifacts", "Planeswalker", "Planeswalkers",
        "Other Spells", "MTGA Format", "Arena Deck",
    };

    public record ParseResult(
        string? DetectedFormat,
        string? CommanderName,
        IReadOnlyList<(int Qty, string Name)> Cards,
        string? DeckName = null);

    public static ParseResult Parse(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var cards = new List<(int, string)>();
        string? commanderName = null;
        string? format = null;
        string? deckName = null;
        bool inCommanderSection = false;
        bool inAboutSection = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            { inCommanderSection = false; inAboutSection = false; continue; }
            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('#'))
                continue;

            // Section headers (bare word, optional trailing colon)
            var headerKey = line.TrimEnd(':');
            if (SectionHeaders.Contains(headerKey))
            {
                inCommanderSection = headerKey.Equals("Commander", StringComparison.OrdinalIgnoreCase);
                inAboutSection = headerKey.Equals("About", StringComparison.OrdinalIgnoreCase);
                if (inCommanderSection)
                    format ??= "commander";
                continue;
            }

            // MTG Arena's About section holds the deck's name ("Name Mono-Red Aggro"), not cards.
            if (inAboutSection)
            {
                // Capped at CreateDeckRequest's 200 characters, which nothing checks on this path.
                if (deckName is null && line.StartsWith("Name ", StringComparison.OrdinalIgnoreCase))
                    deckName = line[5..].Trim() is { Length: > 200 } longName ? longName[..200] : line[5..].Trim();
                continue;
            }

            // Strip a trailing finish marker (*F* foil, *E* etched), then set/collector
            // notation: " (M21) 148a", " (NEO) A-232", " (SLD) 123★" or " (M21)"
            var cleaned = Regex.Replace(line, @"\s+\*[FE]\*$", "");
            cleaned = Regex.Replace(cleaned, @"\s+\([A-Za-z0-9]+\)(\s+\S+)?$", "").Trim();

            // Commander marker (*CMDR* or [Commander])
            bool isCommanderCard =
                Regex.IsMatch(cleaned, @"\*CMDR\*", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(cleaned, @"\[Commander\]", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\s*(\*CMDR\*|\[Commander\])\s*", " ", RegexOptions.IgnoreCase).Trim();

            // "N[x] <name>" or just "<name>" (qty = 1). TryParse + clamp: a pasted line
            // like "99999999999 Sol Ring" used to overflow int.Parse into a 500, and
            // nothing bounded the quantity a single line could insert.
            var m = Regex.Match(cleaned, @"^(\d+)[xX]?\s+(.+)$");
            string name;
            int qty;
            if (m.Success)
            {
                // A count too large for int still names a real card — clamp it rather
                // than mistaking the whole line for a card name.
                qty = int.TryParse(m.Groups[1].Value, out var parsedQty)
                    ? Math.Clamp(parsedQty, 1, MaxQuantityPerLine)
                    : MaxQuantityPerLine;
                name = m.Groups[2].Value.Trim();
            }
            else
            {
                qty = 1;
                name = cleaned;
            }

            if (string.IsNullOrWhiteSpace(name))
                continue;

            cards.Add((qty, name));
            if ((inCommanderSection || isCommanderCard) && commanderName == null)
                commanderName = name;
        }

        return new ParseResult(format, commanderName, cards, deckName);
    }
}

// ---- Import service -------------------------------------------------------

public sealed class DeckImportService
{
    /// <summary>
    /// Copies one import may add, summed over its lines. A cube is 720; anything past this
    /// is not a deck list (#28).
    /// </summary>
    internal const int MaxCopies = 1_000;

    private readonly ICardLookup _scryfall;
    private readonly ICollectionService _collection;
    private readonly IHttpClientFactory _httpFactory;
    private readonly DeckImportLookupBudget _liveLookups;
    private readonly ILogger<DeckImportService> _logger;

    public DeckImportService(
        ICardLookup scryfall,
        ICollectionService collection,
        IHttpClientFactory httpFactory,
        DeckImportLookupBudget liveLookups,
        ILogger<DeckImportService> logger)
    {
        _scryfall = scryfall;
        _collection = collection;
        _httpFactory = httpFactory;
        _liveLookups = liveLookups;
        _logger = logger;
    }

    public async Task<ImportDeckResult> ImportAsync(string userId, ImportDeckRequest request, CancellationToken ct)
    {
        string text;
        string? detectedName = null;
        string? detectedFormat = request.Format;
        string? detectedCommanderName = null;

        if (!string.IsNullOrWhiteSpace(request.Url))
        {
            var fetched = await FetchFromUrlAsync(request.Url.Trim(), ct);
            text = fetched.Text;
            detectedName = fetched.Name;
            detectedFormat ??= fetched.Format;
            detectedCommanderName = fetched.CommanderName;
        }
        else
        {
            text = request.Text ?? string.Empty;
        }

        var parsed = DeckListParser.Parse(text);
        // Checked before the deck exists, so an oversized list leaves nothing behind.
        if (parsed.Cards.Sum(c => c.Qty) > MaxCopies)
            throw new InvalidRequestException("A deck import is limited to 1,000 cards.");

        var format = detectedFormat ?? parsed.DetectedFormat;
        var deckName = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name.Trim()
            : (detectedName ?? parsed.DeckName ?? "Imported Deck");

        ct.ThrowIfCancellationRequested();
        var deck = await _collection.CreateDeckAsync(userId,
            new CreateDeckRequest(deckName, null, format));

        var unresolved = new List<string>();
        int resolved = 0;
        int liveLookupsLeft = _liveLookups.PerImport;
        string? commanderName = detectedCommanderName ?? parsed.CommanderName;
        string? commanderOracleId = null;

        foreach (var (qty, name) in parsed.Cards)
        {
            ct.ThrowIfCancellationRequested();

            // The bulk catalogue first. Only a miss may go to the live API, and only while
            // this import and the process-wide allowance both have a lookup left.
            var def = await _scryfall.GetLocalByNameAsync(name).WaitAsync(ct);
            if (def == null && liveLookupsLeft > 0 && _liveLookups.TryTake())
            {
                liveLookupsLeft--;
                def = await _scryfall.GetByNameAsync(name, ct);
            }
            if (def == null)
            {
                unresolved.Add($"{qty}x {name}");
                continue;
            }

            var printings = await _scryfall.GetPrintingsAsync(def.OracleId, ct);
            var scryfallId = printings.FirstOrDefault()?.ScryfallId;

            await _collection.AddCardToCollectionAsync(deck.Id, userId,
                new AddCardToCollectionRequest(def.OracleId, scryfallId, qty), ct);
            resolved++;

            if (commanderName != null &&
                string.Equals(name, commanderName, StringComparison.OrdinalIgnoreCase))
            {
                commanderOracleId = def.OracleId;
            }
        }

        if (commanderOracleId != null || format == "commander")
        {
            await _collection.UpdateDeckAsync(deck.Id, userId,
                new UpdateDeckRequest { Format = format ?? "commander", CommanderOracleId = commanderOracleId });
        }

        var fullDeck = await _collection.GetDeckAsync(deck.Id, userId, ct) ?? deck;
        return new ImportDeckResult(fullDeck, resolved, parsed.Cards.Count, unresolved);
    }

    // ---- URL fetchers -------------------------------------------------------

    private async Task<(string Text, string? Name, string? Format, string? CommanderName)>
        FetchFromUrlAsync(string url, CancellationToken ct)
    {
        var moxfield = Regex.Match(url, @"moxfield\.com/decks/([A-Za-z0-9_-]+)");
        if (moxfield.Success)
            return await ReadSiteAsync("Moxfield", () => FetchMoxfieldAsync(moxfield.Groups[1].Value, ct));

        var archidekt = Regex.Match(url, @"archidekt\.com/decks/(\d+)");
        if (archidekt.Success)
            return await ReadSiteAsync("Archidekt", () => FetchArchidektAsync(archidekt.Groups[1].Value, ct));

        throw new InvalidRequestException(
            "Unsupported deck URL. Paste a Moxfield or Archidekt link, " +
            "or use the Text tab to paste a deck list directly.");
    }

    /// <summary>
    /// One failure rule for every deck site: a site that cannot be reached, or whose body is
    /// not the deck it describes, is a <see cref="DeckSourceException"/> (502).
    /// </summary>
    /// <remarks>
    /// The causes are a socket or DNS error (<see cref="HttpRequestException"/>), a body that is
    /// not JSON (<see cref="JsonException"/>), or JSON of the wrong shape — <see cref="JsonElement"/>
    /// throws <see cref="InvalidOperationException"/> for a value of the wrong kind and
    /// <see cref="FormatException"/> for a number that does not fit. Every one of those messages
    /// describes the site or its payload, so it is logged here and never returned. Cancellation
    /// passes through untouched.
    /// </remarks>
    private async Task<T> ReadSiteAsync<T>(string site, Func<Task<T>> read)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning(ex, "{Site} could not be read for a deck import", site);
            throw new DeckSourceException($"{site} could not be read.", ex);
        }
    }

    /// <summary>
    /// A site that answered but has no such deck is the caller's URL at fault: 400, naming the
    /// site and the status code. The site's reason phrase and body are its own words and go to
    /// the log only.
    /// </summary>
    private async Task EnsureDeckFoundAsync(string site, HttpResponseMessage resp, string deckId, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
            return;
        var body = await resp.Content.ReadAsStringAsync(ct);
        _logger.LogWarning(
            "{Site} returned {Status} {Reason} for deck {DeckId}: {Body}",
            site, (int)resp.StatusCode, resp.ReasonPhrase, deckId, body.Length > 2000 ? body[..2000] + "..." : body);
        throw new InvalidRequestException(
            $"Failed to fetch deck: {site} returned {(int)resp.StatusCode} for that deck URL.");
    }

    private async Task<(string Text, string? Name, string? Format, string? CommanderName)>
        FetchMoxfieldAsync(string deckId, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("DeckImport");
        var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.moxfield.com/v2/decks/all/{deckId}");
        request.Headers.Add("Accept", "application/json, text/plain, */*");
        request.Headers.Add("Origin", "https://moxfield.com");
        request.Headers.Add("Referer", "https://moxfield.com/");
        var resp = await client.SendAsync(request, ct);
        await EnsureDeckFoundAsync("Moxfield", resp, deckId, ct);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string? name = root.TryGetProperty("name", out var np) ? np.GetString() : null;
        string? format = root.TryGetProperty("format", out var fp) ? fp.GetString() : null;

        var sb = new StringBuilder();
        string? commanderName = null;

        if (root.TryGetProperty("boards", out var boards))
        {
            if (boards.TryGetProperty("commanders", out var cmdrBoard) &&
                cmdrBoard.TryGetProperty("cards", out var cmdrCards))
            {
                sb.AppendLine("Commander");
                foreach (var entry in cmdrCards.EnumerateObject())
                {
                    var qty = entry.Value.TryGetProperty("quantity", out var qp) && qp.TryGetInt32(out var q) ? Math.Clamp(q, 1, DeckListParser.MaxQuantityPerLine) : 1;
                    var cardName = entry.Value.TryGetProperty("card", out var cp) &&
                                   cp.TryGetProperty("name", out var cnp) ? cnp.GetString() : null;
                    if (cardName == null)
                        continue;
                    commanderName ??= cardName;
                    sb.AppendLine($"{qty} {cardName}");
                }
                sb.AppendLine();
            }

            if (boards.TryGetProperty("mainboard", out var mainBoard) &&
                mainBoard.TryGetProperty("cards", out var mainCards))
            {
                sb.AppendLine("Deck");
                foreach (var entry in mainCards.EnumerateObject())
                {
                    var qty = entry.Value.TryGetProperty("quantity", out var qp) && qp.TryGetInt32(out var q) ? Math.Clamp(q, 1, DeckListParser.MaxQuantityPerLine) : 1;
                    var cardName = entry.Value.TryGetProperty("card", out var cp) &&
                                   cp.TryGetProperty("name", out var cnp) ? cnp.GetString() : null;
                    if (cardName != null)
                        sb.AppendLine($"{qty} {cardName}");
                }
            }
        }

        return (sb.ToString(), name, format, commanderName);
    }

    private async Task<(string Text, string? Name, string? Format, string? CommanderName)>
        FetchArchidektAsync(string deckId, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("DeckImport");
        var resp = await client.GetAsync($"https://archidekt.com/api/decks/{deckId}/small/", ct);
        await EnsureDeckFoundAsync("Archidekt", resp, deckId, ct);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string? name = root.TryGetProperty("name", out var np) ? np.GetString() : null;
        string? format = null;
        if (root.TryGetProperty("deckFormat", out var fp))
            format = fp.GetInt32() switch { 3 => "commander", _ => null };

        var sb = new StringBuilder();
        string? commanderName = null;

        if (root.TryGetProperty("cards", out var cards))
        {
            foreach (var card in cards.EnumerateArray())
            {
                var qty = card.TryGetProperty("quantity", out var qp) && qp.TryGetInt32(out var q) ? Math.Clamp(q, 1, DeckListParser.MaxQuantityPerLine) : 1;
                string? cardName = null;
                if (card.TryGetProperty("card", out var cp) &&
                    cp.TryGetProperty("oracleCard", out var op) &&
                    op.TryGetProperty("name", out var cnp))
                    cardName = cnp.GetString();
                if (cardName == null)
                    continue;

                bool isCommander = false;
                if (card.TryGetProperty("categories", out var cats))
                    foreach (var cat in cats.EnumerateArray())
                        if (cat.GetString()?.Equals("Commander", StringComparison.OrdinalIgnoreCase) == true)
                        { isCommander = true; break; }

                if (isCommander)
                    commanderName ??= cardName;
                sb.AppendLine($"{qty} {cardName}");
            }
        }

        return (sb.ToString(), name, format, commanderName);
    }
}

using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;

namespace MtgEngine.Api.Services;

public interface IManaFineTuneService
{
    Task<ManaFineTuneDto> GetFineTuneAsync(ManaFineTuneRequest request, CancellationToken ct = default);
}

public sealed class ManaFineTuneService : IManaFineTuneService
{
    private readonly IAnthropicClient _anthropic;
    private readonly AnthropicModels _models;
    private readonly ICommanderDoctrine _doctrine;
    private readonly IAiCacheService _cache;
    private readonly ICardLookup _cards;
    private readonly ILogger<ManaFineTuneService> _logger;

    /// <summary>
    /// Cache version: the configured model, then a suffix to bump when the prompt or the
    /// response shape changes. A model change in configuration turns the cache over by itself.
    /// </summary>
    // v5: moves to a configured 5.5 model that thinks by default, with low effort and a
    //     ceiling sized for thinking.
    // Only the ManaTune role shapes the answer: the prompt carries the deck, the doctrine
    // and the request, and no commander analysis or synergy output.
    // v6: older empty advice may be an unreadable answer.
    // v7: older advice can offer a different land from the one proposed.
    // v8: older answers can mix one printing's id with another's pictures and price (#1173).
    private static string CacheVersionFor(AnthropicModels models) =>
        ModelCacheVersion.For("manatune-v8", models.ManaTune);

    public ManaFineTuneService(
        IAnthropicClient anthropic,
        IOptions<AnthropicModels> models,
        ICommanderDoctrine doctrine,
        IAiCacheService cache,
        ICardLookup cards,
        ILogger<ManaFineTuneService> logger)
    {
        _anthropic = anthropic;
        _models = models.Value;
        _doctrine = doctrine;
        _cache = cache;
        _cards = cards;
        _logger = logger;
    }

    public async Task<ManaFineTuneDto> GetFineTuneAsync(ManaFineTuneRequest req, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var formats = new[] { "", "commander", "standard", "modern", "legacy", "vintage", "pauper", "pioneer", "historic", "timeless", "brawl", "casual" };
        var format = req.Format.Trim().ToLowerInvariant();
        if (!formats.Contains(format) || req.ActiveColors.Any(c => c is not ("W" or "U" or "B" or "R" or "G" or "C")))
            throw new InvalidRequestException("Choose a valid format and colors.");
        if (req.DeckCardNames.Length > 500 || req.DeckCardNames.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 200))
            throw new InvalidRequestException("Provide up to 500 card names, each between 1 and 200 characters.");
        var canonical = new List<string>();
        var oracleIds = new List<string>();
        foreach (var name in req.DeckCardNames)
        {
            ct.ThrowIfCancellationRequested();
            var card = await _cards.GetMatchedByNameAsync(name, ct);
            if (card is null)
                continue;
            canonical.Add(card.Name);
            oracleIds.Add(card.OracleId);
        }
        req = req with { Format = format, DeckCardNames = [.. canonical] };
        // AvgCmc is rounded to the same 1dp the prompt renders, so trivially different
        // floats do not produce different cache keys for an identical prompt.
        var keyParts = new[]
            {
                req.Format,
                string.Join(',', req.ActiveColors.OrderBy(c => c, StringComparer.Ordinal)),
                req.CurrentLands.ToString(),
                req.RecommendedLands.ToString(),
                req.AvgCmc.ToString("F1"),
            }
            .Concat(oracleIds.OrderBy(n => n, StringComparer.Ordinal));

        return await _cache.GetOrCreateAsync(
            "mana-tune", CacheVersionFor(_models), keyParts, () => BuildFineTuneAsync(req, ct), ct: ct);
    }

    private async Task<ManaFineTuneDto> BuildFineTuneAsync(ManaFineTuneRequest req, CancellationToken ct)
    {
        var colorNames = req.ActiveColors.Length > 0
            ? string.Join(", ", req.ActiveColors.Select(c => c switch
            {
                "W" => "White",
                "U" => "Blue",
                "B" => "Black",
                "R" => "Red",
                "G" => "Green",
                _ => c,
            }))
            : "Colorless";

        var deckContext = req.DeckCardNames.Length > 0
            ? $"\nCards in deck: {string.Join(", ", req.DeckCardNames)}"
            : string.Empty;

        var format = string.IsNullOrWhiteSpace(req.Format) ? "unknown" : req.Format;

        var prompt = $$"""
            You are a Magic: The Gathering mana base expert.

            Deck info:
            - Format: {{format}}
            - Colors: {{colorNames}}
            - Current land count: {{req.CurrentLands}}
            - Recommended land count: {{req.RecommendedLands}}
            - Average CMC (non-land): {{req.AvgCmc:F1}}{{deckContext}}

            Provide specific mana base fine-tuning advice for this deck. Focus on:
            1. Whether the land count should be adjusted and why
            2. Specific dual lands, fetch lands, or utility lands by exact card name suited to the colors and format
            3. Any mana acceleration (ramp) if the CMC warrants it

            Respond with ONLY this exact JSON (no markdown, no extra text):
            {
              "advice": ["tip 1", "tip 2"],
              "landSuggestions": [
                {"name": "Exact Card Name", "reason": "why this helps"},
                ...
              ]
            }

            Rules:
            - advice: 2–4 concise, actionable tips tailored to this specific deck and format
            - landSuggestions: 4–6 specific land cards (exact MTG names) that fit the color identity and format
            - Only suggest lands NOT already in the deck
            - Only use real, officially printed Magic card names
            """;

        var respJson = await _anthropic.SendAsync(new AnthropicRequest(
            _models.ManaTune,
            // Was 800 on a non-thinking model. The 5.5 models think by default and bill it
            // here, and count about 30% more tokens for the same text, so 800 left no room.
            MaxTokens: 2048,
            Messages: [new { role = "user", content = prompt }])
        {
            // §3 IS the mana-base doctrine — land count against curve, coloured sources per
            // pip, the ceiling on lands entering tapped. This service tuned mana bases
            // without ever being given it, because the doctrine arrived with the card
            // suggestions work and was only wired into the services that commit touched.
            System =
            [
                new
                {
                    type = "text",
                    text = _doctrine.Text,
                    cache_control = new { type = "ephemeral" },
                },
            ],
            // Low: a short advisory answer from a fixed rubric (doctrine §3) does not need
            // deep reasoning, and more effort spends the ceiling on thinking.
            Effort = "low",
            Operation = "mana-tune",
        }, ct);

        var raw = AnthropicResponse.RequireJson<RawFineTune>(respJson);

        // `= []` initializers only cover absent properties — an explicit "landSuggestions":
        // null in the reply overwrites them with null and would NRE in grounding.
        var editions = new SuggestionPrintings(_cards);
        var lands = await GroundSuggestionsAsync(raw.LandSuggestions ?? [], req, editions, ct);
        return new ManaFineTuneDto
        {
            Advice = raw.Advice ?? [],
            LandSuggestions = lands,
            // Advice missing a pin after a failed lookup is stored for a minute only.
            Lifetime = editions.Complete ? null : TimeSpan.FromMinutes(1),
        };
    }

    /// <summary>
    /// Resolves each model-proposed land against the card database, so a suggestion is a
    /// real card the client can add directly (usual printing preselected). Hallucinated
    /// names and cards already in the deck are dropped rather than shown as dead text.
    /// </summary>
    /// <remarks>Internal for tests: the model call above it is faked away there.</remarks>
    internal async Task<ManaLandSuggestion[]> GroundSuggestionsAsync(
        RawLandSuggestion[] proposed, ManaFineTuneRequest req, SuggestionPrintings? editions = null, CancellationToken ct = default)
    {
        editions ??= new SuggestionPrintings(_cards);
        var inDeck = new HashSet<string>(
            req.DeckCardNames.Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);
        var seenOracleIds = new HashSet<string>(StringComparer.Ordinal);
        var grounded = new List<ManaLandSuggestion>(proposed.Length);

        foreach (var l in proposed)
        {
            var name = l.Name?.Trim() ?? string.Empty;
            if (name.Length == 0 || inDeck.Contains(name))
                continue;

            var def = await _cards.GetMatchedByNameAsync(name, ct);
            if (def is null)
            {
                _logger.LogInformation("Mana-tune suggestion dropped, unknown card: {Name}", name);
                continue;
            }
            // The section claims "Suggested Lands" — hold the model to it.
            if (!def.IsLand)
            {
                _logger.LogInformation("Mana-tune suggestion dropped, not a land: {Name}", def.Name);
                continue;
            }
            // Re-check under the canonical name: the model may cite one face of an MDFC
            // the deck stores as "Front // Back", or an alternate spelling.
            if (inDeck.Contains(def.Name.Trim()))
                continue;
            // The same card proposed twice (or via two resolvable spellings) shows once.
            if (!seenOracleIds.Add(def.OracleId))
                continue;

            var printing = (await editions.GetAsync(def.OracleId, ct)).FirstOrDefault();
            grounded.Add(new ManaLandSuggestion
            {
                Name = def.Name,
                Reason = l.Reason ?? string.Empty,
                ScryfallId = printing?.ScryfallId,
                Card = DomainMapper.ToDto(def, printing),
            });
        }

        if (grounded.Count < proposed.Length)
            _logger.LogInformation(
                "Mana-tune grounding kept {Kept}/{Proposed} land suggestions",
                grounded.Count, proposed.Length);

        return [.. grounded];
    }

    private sealed class RawFineTune
    {
        [JsonPropertyName("advice")] public string[] Advice { get; set; } = [];
        [JsonPropertyName("landSuggestions")] public RawLandSuggestion[] LandSuggestions { get; set; } = [];
    }

    internal sealed class RawLandSuggestion
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    }
}

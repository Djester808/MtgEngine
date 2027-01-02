using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>
/// Outcome of identifying a card from a photo.
/// </summary>
/// <remarks>
/// An empty result means the image was processed but no card could be read from it.
/// Provider failures and unreadable answers throw <see cref="AiUpstreamException"/> and
/// surface as 502, matching the other AI endpoints.
/// </remarks>
/// <remarks>
/// <see cref="SetName"/> and <see cref="SetCode"/> are only ever populated from
/// Scryfall, never from the model. The model's set guess is treated purely as a
/// hint: it is read from a small printed symbol and is frequently wrong, so it is
/// discarded unless it matches a real printing of the identified card.
/// </remarks>
public sealed record CardVisionResult
{
    /// <summary>Scryfall's canonical name when verified, otherwise the model's raw reading.</summary>
    public string? CardName { get; init; }
    public string? CollectorNumber { get; init; }

    /// <summary>Verified set name, or null when the printing could not be determined.</summary>
    public string? SetName { get; init; }
    public string? SetCode { get; init; }

    public string? OracleId { get; init; }
    public string? ScryfallId { get; init; }

    /// <summary>True when the reading matches a whole card name or a single face.</summary>
    public bool Verified { get; init; }
}

public sealed class CardVisionService
{
    private readonly IAnthropicClient _anthropic;
    private readonly AnthropicModels _models;
    private readonly ICardLookup _scryfall;
    private readonly ILogger<CardVisionService> _logger;

    public CardVisionService(
        IAnthropicClient anthropic,
        IOptions<AnthropicModels> models,
        ICardLookup scryfall,
        ILogger<CardVisionService> logger)
    {
        _anthropic = anthropic;
        _models = models.Value;
        _scryfall = scryfall;
        _logger = logger;
    }

    /// <summary>
    /// One retry for a transient failure limits a scan to two requests, but on refusal
    /// Anthropic can run a second model once within each request and bill for both models.
    /// </summary>
    /// <remarks>
    /// Below the pipeline's default of three on purpose. A player is holding a card up to the
    /// camera and can simply scan again; the deck build behind the default is minutes of work
    /// that would be lost. One retry rides out a single 429 or 529 without letting a struggling
    /// provider turn one scan into four requests.
    /// </remarks>
    public const int MaxRetries = 1;

    /// <exception cref="ContentTooLargeException">The frame is past <see cref="CardScanImage"/>'s caps.</exception>
    /// <exception cref="InvalidRequestException">The frame is not a readable image.</exception>
    public async Task<CardVisionResult> IdentifyCardAsync(string imageBase64, CancellationToken ct)
    {
        // Checked before anything is billed, and the type the model is told is the sniffed one.
        var mediaType = CardScanImage.ReadMediaType(imageBase64);

        // Transcription, not generation. No temperature is sent (no current model accepts a
        // non-default one), so repeat scans are kept steady by low effort and by verifying
        // the name against Scryfall below, not by sampling.
        var request = new AnthropicRequest(
            _models.CardVision,
            // Was 128 for a three-field JSON answer on a non-thinking model. The 5.5 models
            // think by default and bill it here, so 128 would be spent before the answer.
            MaxTokens: 2048,
            Messages:
            [
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "image",
                            source = new
                            {
                                type = "base64",
                                media_type = mediaType,
                                data = imageBase64,
                            },
                        },
                        new
                        {
                            type = "text",
                            text = """
                                Someone is holding a Magic: The Gathering card up to the camera.
                                Read the following from the card and reply with JSON only — no markdown, no explanation:

                                1. "cardName": The card name in the large bold font at the very top of the card. Spell it exactly as printed, including apostrophes.
                                2. "collectorNumber": The number at the bottom-left of the card, like "105/280" or "105". Extract only the digits before the slash. null if unreadable.
                                3. "setName": Identify the Magic: The Gathering set this card is from by recognising the set symbol icon printed in the middle-right area of the card (between the art and the text box). Return the full English set name, e.g. "Guilds of Ravnica", "Ikoria: Lair of Behemoths", "Dominaria United". Return null unless you can actually make out the symbol — a wrong set name is worse than no set name, and do not infer the set from the card name.

                                If you cannot read the card name at all, return: {"cardName":null,"collectorNumber":null,"setName":null}

                                Example valid response: {"cardName":"Healer's Hawk","collectorNumber":"11","setName":"Guilds of Ravnica"}
                                """,
                        },
                    },
                },
            ])
        {
            // Low: reading printed text off a photo needs little reasoning, and this is the
            // latency-sensitive call a player waits on with the camera up.
            Effort = "low",
            Operation = "vision",
            MaxRetries = MaxRetries,
        };

        // A provider failure throws out of SendAsync and surfaces as a 502, same as every
        // other AI endpoint. Only "the image was fine but no card was readable" gets past
        // here, and that stays a 200.
        var rawBody = await _anthropic.SendAsync(request, ct);

        var root = AnthropicResponse.RequireJson<ScanJson>(rawBody, allowThinkingOnly: true);
        var rawName = NullIfBlank(root.CardName?.Trim());
        var rawCollector = root.CollectorNumber.ValueKind switch
        {
            JsonValueKind.Number => root.CollectorNumber.GetRawText(),
            JsonValueKind.String => NullIfBlank(root.CollectorNumber.GetString()?.Trim()),
            _ => null,
        };
        if (rawCollector is not null)
            rawCollector = NullIfBlank(Regex.Match(rawCollector, @"^\d+").Value);

        var rawSet = NullIfBlank(root.SetName?.Trim());
        return await VerifyAsync(rawName, rawCollector, rawSet, ct);
    }

    /// <summary>
    /// Resolves the model's reading against Scryfall. The card name is the only field
    /// the model reads as plain text, so it is the anchor; the set is re-derived from
    /// card data rather than trusted.
    /// </summary>
    private async Task<CardVisionResult> VerifyAsync(string? rawName, string? rawCollector, string? rawSet, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return new CardVisionResult { CollectorNumber = rawCollector };

        var def = await _scryfall.GetMatchedByNameAsync(rawName, ct);
        if (def is null)
        {
            // The player still sees what was read. No id and no set: a guess identifies no
            // card, so the set guess cannot be corroborated either.
            _logger.LogInformation("Vision: '{Name}' did not resolve against Scryfall", rawName);
            return new CardVisionResult
            {
                CardName = rawName,
                CollectorNumber = rawCollector,
                Verified = false,
            };
        }

        var printings = await _scryfall.TryGetPrintingsAsync(def.OracleId, ct) ?? [];

        // Prefer the model's set, but only as a hint that must match a real printing.
        PrintingDto[] inSet = rawSet is null ? [] : printings.Where(p =>
            string.Equals(p.SetName, rawSet, StringComparison.OrdinalIgnoreCase)).ToArray();
        var chosen = UsualPrinting.Order(inSet).FirstOrDefault();
        if (rawCollector is not null)
        {
            // A number can identify a variant within the verified set. Without a set
            // it must be unique across all printings.
            var wanted = NormalizeCollectorNumber(rawCollector);
            var byNumber = (inSet.Length > 0 ? inSet : printings)
                .Where(p => NormalizeCollectorNumber(p.CollectorNumber) == wanted)
                .ToArray();
            if (byNumber.Length == 1)
                chosen = byNumber[0];
        }

        if (chosen is null && rawSet is not null)
        {
            _logger.LogInformation(
                "Vision: discarding unverifiable set '{Set}' for '{Card}'", rawSet, def.Name);
        }

        return new CardVisionResult
        {
            CardName = def.Name,                    // canonical spelling, not the model's
            CollectorNumber = printings.Length == 0 ? rawCollector : chosen?.CollectorNumber,
            SetName = chosen?.SetName,              // null when the printing is unknown
            SetCode = chosen?.SetCode,
            OracleId = def.OracleId,
            // The usual printing supplies an image only, never evidence for a set or number.
            ScryfallId = chosen?.ScryfallId ?? printings.FirstOrDefault()?.ScryfallId,
            Verified = true,
        };
    }

    private sealed record ScanJson(string? CardName, JsonElement CollectorNumber, string? SetName);

    private static string? NullIfBlank(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>
    /// Reduces a collector number to its comparable numeric core.
    /// </summary>
    /// <remarks>
    /// The two sides are written differently: the model transcribes what is printed on
    /// the card (often zero-padded, e.g. "0082") while Scryfall stores the canonical
    /// form ("82"), and printings carry suffixes such as "82a" or "★82". Comparing raw
    /// strings silently never matches.
    /// </remarks>
    internal static string NormalizeCollectorNumber(string? collectorNumber)
    {
        if (string.IsNullOrWhiteSpace(collectorNumber))
            return string.Empty;

        var digits = Regex.Match(collectorNumber, @"\d+").Value;
        if (digits.Length == 0)
            return string.Empty;

        var trimmed = digits.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}

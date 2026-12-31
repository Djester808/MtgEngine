using System.Text.Json;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Mapping;

/// <summary>
/// The single Scryfall-card-JSON → <see cref="PrintingDto"/> mapping. Both printing
/// sources go through here: the bulk-data index and the live API fallback.
/// </summary>
/// <remarks>
/// It was previously implemented twice, and the copies had drifted: the bulk path read
/// card_faces for double-faced cards while the live path did not, so the same oracle id
/// returned a printing with a back-face image and combined oracle text on a bulk hit,
/// and without them whenever the live fallback fired.
/// </remarks>
public static class ScryfallPrintingMapper
{
    /// <summary>
    /// A parsed printing plus two fields carried for the bulk index: the art crop, which
    /// the DTO does not expose (fly-ghost art and cover suggestions), and the prices as
    /// their domain type, so the pinned-printing lookup can override a
    /// CardDefinition's prices without round-tripping through the DTO.
    /// </summary>
    public readonly record struct ParsedPrinting(PrintingDto Dto, string? ImageUriArtCrop, CardPrices Prices)
    {
        internal bool IsReversible => Dto.Reversible;
    }

    /// <summary>
    /// Parses one Scryfall card object. Returns null for entries without a usable id or
    /// front image — an art-less printing is not worth offering in a printing picker.
    /// </summary>
    /// <param name="finishes">Reads the printing's finishes; the default reports nothing.</param>
    /// <param name="recordId">Reuse the oracle record's printing id when both files describe the same printing.</param>
    public static ParsedPrinting? Parse(JsonElement card, PrintingFinishReader? finishes = null, string? recordId = null)
    {
        if (card.ValueKind != JsonValueKind.Object || !card.TryGetProperty("id", out var value))
            return null;
        var id = recordId is not null && value.ValueEquals(recordId) ? recordId : value.GetString();
        if (string.IsNullOrEmpty(id))
            return null;

        // Face elements — single-faced cards have none; DFCs carry text and (when the
        // top-level image_uris is absent) per-face images here.
        JsonElement? face0 = null, face1 = null;
        if (card.TryGetProperty("card_faces", out var faces)
            && faces.ValueKind == JsonValueKind.Array
            && faces.GetArrayLength() > 0)
        {
            face0 = faces[0];
            if (faces.GetArrayLength() > 1)
                face1 = faces[1];
        }

        // Images: top-level image_uris, else the front face's.
        string? imgSmall = null, imgNormal = null, imgLarge = null, imgArtCrop = null, imgNormalBack = null;
        var hasTopImages = card.TryGetProperty("image_uris", out var topImgs);
        JsonElement? imgSource = hasTopImages
            ? topImgs
            : face0 is not null && face0.Value.TryGetProperty("image_uris", out var faceImgs)
                ? faceImgs
                : null;
        if (imgSource is not null)
        {
            imgSmall = GetStr(imgSource, "small");
            imgNormal = GetStr(imgSource, "normal");
            imgLarge = GetStr(imgSource, "large");
            imgArtCrop = GetStr(imgSource, "art_crop");
        }
        if (!hasTopImages
            && face1 is not null
            && face1.Value.TryGetProperty("image_uris", out var backImgs)
            && backImgs.TryGetProperty("normal", out var backNormal))
        {
            imgNormalBack = backNormal.GetString();
        }

        if (imgNormal is null)
            return null;

        var artist = GetStr(card, "artist") ?? GetStr(face0, "artist");
        var flavorText = GetStr(card, "flavor_text") ?? GetStr(face0, "flavor_text");
        var manaCost = GetStr(card, "mana_cost") ?? GetStr(face0, "mana_cost");

        // For DFCs, combine both faces with the same separator CardParser uses so the
        // modal can split them when showing the flipped side's oracle text.
        var reversible = CardParser.IsReversible(card);
        var oracleText = GetStr(card, "oracle_text");
        if (oracleText is null)
        {
            var f0Text = GetStr(face0, "oracle_text") ?? "";
            var f1Text = GetStr(face1, "oracle_text") ?? "";
            if (reversible && f1Text == f0Text)
                f1Text = "";
            oracleText = f0Text.Length > 0 && f1Text.Length > 0
                ? f0Text + "\n//\n" + f1Text
                : f0Text.Length > 0 ? f0Text : null;
        }

        var prices = CardParser.ParsePrices(card);

        var setType = GetStr(card, "set_type");
        var dto = new PrintingDto
        {
            ScryfallId = id,
            SetRelease = DateOnly.TryParse(GetStr(card, "released_at"), out var released) ? released : default,
            Unplayable = GetStr(card, "border_color") == "gold" || setType == "memorabilia"
                || (card.TryGetProperty("oversized", out var oversized) && oversized.ValueKind == JsonValueKind.True),
            Promo = setType == "promo"
                || (card.TryGetProperty("promo", out var promo) && promo.ValueKind == JsonValueKind.True),
            // Full art alone is not special: many ordinary basic lands have it.
            SpecialFrame = setType is "masterpiece" or "box" || GetStr(card, "border_color") == "borderless"
                || (card.TryGetProperty("frame_effects", out var effects) && effects.ValueKind == JsonValueKind.Array
                    && effects.EnumerateArray().Any(e => e.ValueEquals("showcase") || e.ValueEquals("extendedart"))),
            Reversible = reversible,
            // Interned: a handful of values repeated over every printing.
            Rarity = GetStr(card, "rarity") is { } rarity ? string.Intern(rarity) : null,
            SetCode = GetStr(card, "set") ?? "",
            SetName = GetStr(card, "set_name") ?? "",
            CollectorNumber = GetStr(card, "collector_number"),
            ImageUriSmall = imgSmall,
            ImageUriNormal = imgNormal,
            ImageUriLarge = imgLarge,
            ImageUriNormalBack = imgNormalBack,
            ImageUriArtCrop = imgArtCrop,
            Artist = artist,
            OracleText = oracleText,
            FlavorText = flavorText,
            ManaCost = manaCost,
            DomainPrices = prices,
            Prices = DomainMapper.ToDto(prices),
            Finishes = (finishes ?? PrintingFinishReader.Silent).Read(card),
        };

        return new ParsedPrinting(dto, imgArtCrop, prices);
    }

    private static string? GetStr(JsonElement? el, string prop)
    {
        if (el is null || el.Value.ValueKind != JsonValueKind.Object)
            return null;
        return el.Value.TryGetProperty(prop, out var v) ? v.GetString() : null;
    }
}

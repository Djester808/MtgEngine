using System.Globalization;
using System.Text.Json;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// Parses Scryfall JSON card objects into CardDefinition domain models.
/// Shared between ScryfallService (individual API lookups) and BulkDataService.
/// </summary>
internal static class CardParser
{
    internal static bool IsReversible(JsonElement card) =>
        card.TryGetProperty("layout", out var layout) && layout.ValueEquals("reversible_card");

    /// <summary>
    /// The card's name. A reversible printing is named for both of its sides ("Propaganda // Propaganda"),
    /// so its faces give the name the regular printing has: decks count and match cards by it.
    /// </summary>
    internal static string? Name(JsonElement card)
    {
        var printed = card.TryGetProperty("name", out var name) ? name.GetString() : null;
        if (!IsReversible(card) || !card.TryGetProperty("card_faces", out var faces))
            return printed;
        var joined = string.Join(" // ", faces.EnumerateArray()
            .Select(face => face.TryGetProperty("name", out var side) ? side.GetString() : null)
            .Where(side => !string.IsNullOrWhiteSpace(side))
            .Distinct());
        return joined.Length > 0 ? joined : printed;
    }

    /// <summary>A printing without its own oracle id can only identify one card if every face agrees.</summary>
    internal static string? OracleId(JsonElement card)
    {
        static string? Read(JsonElement id) =>
            id.ValueKind == JsonValueKind.String && id.GetString() is { } value && !string.IsNullOrWhiteSpace(value)
                ? value : null;

        if (card.ValueKind != JsonValueKind.Object)
            return null;
        if (card.TryGetProperty("oracle_id", out var root) && root.ValueKind != JsonValueKind.Null)
            return Read(root);
        if (!card.TryGetProperty("card_faces", out var faces)
            || faces.ValueKind != JsonValueKind.Array)
            return null;

        string? shared = null;
        foreach (var face in faces.EnumerateArray())
        {
            if (face.ValueKind != JsonValueKind.Object || !face.TryGetProperty("oracle_id", out var value)
                || Read(value) is not { } id || (shared is not null && shared != id))
                return null;
            shared = id;
        }
        return shared;
    }

    /// <param name="finishes">Reads the printing's finishes; the default reports nothing, for a printing another reader reports.</param>
    public static CardDefinition? Parse(JsonElement json, PrintingFinishReader? finishes = null)
    {
        try
        {
            var oracleId = OracleId(json);
            var name = Name(json);
            if (oracleId is null || string.IsNullOrWhiteSpace(name))
                return null;
            var reversible = IsReversible(json);
            var oracle = json.TryGetProperty("oracle_text", out var ot) ? ot.GetString() ?? "" : "";
            // DFC cards store oracle_text on each face, not at root. Keep the front separately:
            // the display text below can consist entirely of the back face.
            var characteristics = json;
            string? frontText = null;
            if (json.TryGetProperty("card_faces", out var facesWithText)
                && facesWithText.ValueKind == JsonValueKind.Array && facesWithText.GetArrayLength() > 0)
            {
                characteristics = facesWithText[0];
                frontText = characteristics.TryGetProperty("oracle_text", out var f0ot) ? f0ot.GetString() ?? "" : "";
                if (oracle.Length == 0)
                {
                    oracle = frontText;
                    if (facesWithText.GetArrayLength() > 1 && facesWithText[1].TryGetProperty("oracle_text", out var f1ot))
                    {
                        var back = f1ot.GetString() ?? "";
                        // A reversible printing of one card says the same thing on both sides.
                        if (back.Length > 0 && !(reversible && back == frontText))
                            oracle = oracle.Length > 0 ? oracle + "\n//\n" + back : back;
                    }
                }
            }
            if (!json.TryGetProperty("type_line", out var type)
                && !(reversible && characteristics.TryGetProperty("type_line", out type)))
                return null;
            var typeLineFull = type.GetString();
            if (string.IsNullOrWhiteSpace(typeLineFull))
                return null;
            // For split/prepared cards, type_line is "Creature ... // Sorcery". Decks use the primary face.
            var typeLine = FrontFace(typeLineFull);

            // Try root-level mana_cost first; fall back to card_faces[0] for DFCs
            var mc = ManaCost.Zero;
            var mcRaw = string.Empty;
            if (json.TryGetProperty("mana_cost", out var mcEl))
            {
                mcRaw = mcEl.GetString() ?? "";
                mc = ParseManaCost(mcRaw);
            }
            else if (json.TryGetProperty("card_faces", out var mcFaces) && mcFaces.GetArrayLength() > 0
                     && mcFaces[0].TryGetProperty("mana_cost", out var faceMcEl))
            {
                mcRaw = faceMcEl.GetString() ?? "";
                mc = ParseManaCost(mcRaw);
            }

            int? power = null, toughness = null, loyalty = null;
            if (characteristics.TryGetProperty("power", out var pw) && int.TryParse(pw.GetString(), out var p))
                power = p;
            if (characteristics.TryGetProperty("toughness", out var th) && int.TryParse(th.GetString(), out var t))
                toughness = t;
            if (characteristics.TryGetProperty("loyalty", out var lo) && int.TryParse(lo.GetString(), out var l))
                loyalty = l;

            string? imgNormal = null, imgLarge = null, imgSmall = null, imgArtCrop = null, imgNormalBack = null;
            if (json.TryGetProperty("image_uris", out var imgs))
            {
                if (imgs.TryGetProperty("normal", out var n))
                    imgNormal = n.GetString();
                if (imgs.TryGetProperty("large", out var lg))
                    imgLarge = lg.GetString();
                if (imgs.TryGetProperty("small", out var s))
                    imgSmall = s.GetString();
                if (imgs.TryGetProperty("art_crop", out var a))
                    imgArtCrop = a.GetString();
            }
            else if (json.TryGetProperty("card_faces", out var faces) && faces.GetArrayLength() > 0)
            {
                // DFC: images live on individual faces
                var face0 = faces[0];
                if (face0.TryGetProperty("image_uris", out var fi))
                {
                    if (fi.TryGetProperty("normal", out var n))
                        imgNormal = n.GetString();
                    if (fi.TryGetProperty("large", out var lg))
                        imgLarge = lg.GetString();
                    if (fi.TryGetProperty("small", out var s))
                        imgSmall = s.GetString();
                    if (fi.TryGetProperty("art_crop", out var a))
                        imgArtCrop = a.GetString();
                }
                if (faces.GetArrayLength() > 1)
                {
                    var face1 = faces[1];
                    if (face1.TryGetProperty("image_uris", out var fi1) && fi1.TryGetProperty("normal", out var nb))
                        imgNormalBack = nb.GetString();
                }
            }

            var flavorText = json.TryGetProperty("flavor_text", out var ft) ? ft.GetString() : null;
            var artist = json.TryGetProperty("artist", out var ar) ? ar.GetString() : null;
            var setCode = json.TryGetProperty("set", out var sc) ? sc.GetString() : null;
            var rarity = json.TryGetProperty("rarity", out var rar) ? rar.GetString() : null;

            // A reversible printing has one mana value. Counting symbols would misprice {2/U}.
            var cmc = json.TryGetProperty("cmc", out var cmcEl) ? (int)cmcEl.GetDouble() : 0;
            if (reversible)
            {
                if (cmcEl.ValueKind == JsonValueKind.Undefined && characteristics.TryGetProperty("cmc", out var frontCmc))
                    cmc = (int)frontCmc.GetDouble();
            }
            // Root cmc is the sum of all faces for split/prepared cards. Prefer face[0] mana cost.
            else if (json.TryGetProperty("card_faces", out var cmcFaces) && cmcFaces.GetArrayLength() > 0
                && cmcFaces[0].TryGetProperty("mana_cost", out var face0McEl))
            {
                var face0Cost = face0McEl.GetString() ?? "";
                if (!string.IsNullOrEmpty(face0Cost))
                    cmc = CalculateCmcFromCost(face0Cost);
            }
            else if (!string.IsNullOrEmpty(mcRaw) && mcRaw.Contains("//"))
            {
                // Prepared/split cards store combined cost at root with no card_faces — use first half only
                cmc = CalculateCmcFromCost(mcRaw.Split("//")[0].Trim());
            }
            var cardTypes = ParseCardTypes(typeLine);
            var subtypes = ParseSubtypes(typeLine);
            var supertypes = ParseSupertypes(typeLine);
            var keywords = ParseKeywords(json);
            var colorId = ParseColorIdentity(json, "color_identity");
            var colors = ParseColorIdentity(json, "colors");
            var legalities = ParseLegalities(json);
            var gameChanger = json.TryGetProperty("game_changer", out var gcEl) && gcEl.GetBoolean();

            return new CardDefinition
            {
                OracleId = oracleId,
                ScryfallId = json.TryGetProperty("id", out var id) ? id.GetString() : null,
                Name = name,
                // A reversible token says so only on its faces.
                IsNonCard = BulkDataService.IsNonCard(reversible ? characteristics : json),
                // "reversible_card" is the printing's; its faces name the card's own layout. Interned:
                // a handful of values repeated over every card.
                Layout = (reversible ? characteristics : json).TryGetProperty("layout", out var layout)
                    && layout.GetString() is { } layoutName ? string.Intern(layoutName) : null,
                ManaCost = mc,
                ManaCostRaw = mcRaw,
                Cmc = cmc,
                CardTypes = cardTypes,
                SearchTypes = ParseSearchTypes(json, typeLineFull, typeLine, cardTypes, supertypes, subtypes),
                Subtypes = subtypes,
                Supertypes = supertypes,
                OracleText = oracle,
                FrontFaceOracleText = frontText,
                Power = power,
                Toughness = toughness,
                HasPowerToughnessBox = pw.ValueKind == JsonValueKind.String && th.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(pw.GetString()) && !string.IsNullOrWhiteSpace(th.GetString()),
                IsMeldResult = IsMeldResult(json, name),
                StartingLoyalty = loyalty,
                Keywords = keywords,
                ColorIdentity = colorId,
                Colors = colors,
                ImageUriNormal = imgNormal,
                ImageUriLarge = imgLarge,
                ImageUriNormalBack = imgNormalBack,
                ImageUriSmall = imgSmall,
                ImageUriArtCrop = imgArtCrop,
                FlavorText = flavorText,
                Artist = artist,
                EdhrecRank = json.TryGetProperty("edhrec_rank", out var rank) && rank.ValueKind == JsonValueKind.Number && rank.TryGetInt32(out var rankValue) ? rankValue : null,
                CollectorNumber = json.TryGetProperty("collector_number", out var number) ? number.GetString() : null,
                ProducedMana = json.TryGetProperty("produced_mana", out var produced) && produced.ValueKind == JsonValueKind.Array ? produced.EnumerateArray().Select(p => p.GetString() ?? "").Where(p => p is "W" or "U" or "B" or "R" or "G" or "C").Distinct().ToArray() : null,
                SetCode = setCode,
                Rarity = rarity,
                Legalities = legalities,
                GameChanger = gameChanger,
                Prices = ParsePrices(json),
                Finishes = (finishes ?? PrintingFinishReader.Silent).Read(json),
            };
        }
        catch
        {
            return null;
        }
    }

    internal static CardDefinition WithPrinting(CardDefinition oracle, PrintingDto printing) =>
        WithPrinting(
            oracle,
            printing.ImageUriNormal,
            printing.ImageUriLarge,
            printing.ImageUriSmall,
            printing.ImageUriArtCrop,
            printing.SetCode,
            printing.ImageUriNormalBack,
            printing.DomainPrices,
            printing.CollectorNumber,
            printing.Finishes,
            printing.Artist,
            printing.FlavorText,
            printing.Unplayable,
            printing.Rarity,
            printing.ScryfallId);

    /// <summary>
    /// Copies a CardDefinition but overrides the id, image URIs and set code for a specific
    /// printing. Prices replace wholesale when given — falling back per-field would show
    /// another printing's price for a finish this printing does not have. Finishes replace
    /// wholesale the same way. Missing art and artist credits stay absent.
    /// </summary>
    public static CardDefinition WithPrinting(
        CardDefinition oracle,
        string? imgNormal,
        string? imgLarge,
        string? imgSmall,
        string? imgArtCrop,
        string? setCode,
        string? imgNormalBack = null,
        CardPrices? prices = null,
        string? collectorNumber = null,
        IReadOnlyList<string>? finishes = null,
        string? artist = null,
        string? flavorText = null,
        bool unplayable = false,
        string? rarity = null,
        string? scryfallId = null) =>
        new()
        {
            OracleId = oracle.OracleId,
            ScryfallId = scryfallId,
            Name = oracle.Name,
            IsNonCard = oracle.IsNonCard,
            Layout = oracle.Layout,
            ManaCost = oracle.ManaCost,
            ManaCostRaw = oracle.ManaCostRaw,
            Cmc = oracle.Cmc,
            CardTypes = oracle.CardTypes,
            SearchTypes = oracle.SearchTypes,
            Subtypes = oracle.Subtypes,
            Supertypes = oracle.Supertypes,
            OracleText = oracle.OracleText,
            FrontFaceOracleText = oracle.FrontFaceOracleText,
            Power = oracle.Power,
            Toughness = oracle.Toughness,
            HasPowerToughnessBox = oracle.HasPowerToughnessBox,
            IsMeldResult = oracle.IsMeldResult,
            StartingLoyalty = oracle.StartingLoyalty,
            Keywords = oracle.Keywords,
            ColorIdentity = oracle.ColorIdentity,
            Colors = oracle.Colors,
            FlavorText = flavorText,
            Artist = artist,
            UnplayablePrinting = unplayable,
            Rarity = rarity ?? oracle.Rarity,
            ImageUriNormal = imgNormal,
            ImageUriLarge = imgLarge,
            ImageUriNormalBack = imgNormalBack,
            ImageUriSmall = imgSmall,
            ImageUriArtCrop = imgArtCrop,
            CollectorNumber = collectorNumber,
            ProducedMana = oracle.ProducedMana,
            EdhrecRank = oracle.EdhrecRank,
            SetCode = setCode ?? oracle.SetCode,
            Legalities = oracle.Legalities,
            GameChanger = oracle.GameChanger,
            Prices = prices ?? oracle.Prices,
            Finishes = finishes ?? oracle.Finishes,
        };

    /// <summary>
    /// Parses Scryfall's market data: the <c>prices</c> object (values arrive as decimal
    /// strings or null, e.g. <c>"usd": "3.47"</c>) plus the root-level marketplace ids
    /// used to build listing links. Returns the shared <see cref="CardPrices.None"/>
    /// when nothing is listed, so unlisted cards allocate nothing.
    /// </summary>
    public static CardPrices ParsePrices(JsonElement json)
    {
        decimal? usd = null, usdFoil = null, usdEtched = null, eur = null, eurFoil = null, tix = null;
        if (json.TryGetProperty("prices", out var prices) && prices.ValueKind == JsonValueKind.Object)
        {
            usd = ReadPrice(prices, "usd");
            usdFoil = ReadPrice(prices, "usd_foil");
            usdEtched = ReadPrice(prices, "usd_etched");
            eur = ReadPrice(prices, "eur");
            eurFoil = ReadPrice(prices, "eur_foil");
            tix = ReadPrice(prices, "tix");
        }

        var tcgplayerId = ReadId(json, "tcgplayer_id");
        var cardmarketId = ReadId(json, "cardmarket_id");
        var mtgoId = ReadId(json, "mtgo_id");

        if (usd is null && usdFoil is null && usdEtched is null && eur is null && eurFoil is null && tix is null
            && tcgplayerId is null && cardmarketId is null && mtgoId is null)
        {
            return CardPrices.None;
        }

        return new CardPrices
        {
            Usd = usd,
            UsdFoil = usdFoil,
            UsdEtched = usdEtched,
            Eur = eur,
            EurFoil = eurFoil,
            Tix = tix,
            TcgplayerId = tcgplayerId,
            CardmarketId = cardmarketId,
            MtgoId = mtgoId,
        };
    }

    private static int? ReadId(JsonElement json, string name)
    {
        if (!json.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number)
            return null;
        return el.TryGetInt32(out var value) ? value : null;
    }

    private static decimal? ReadPrice(JsonElement prices, string name)
    {
        if (!prices.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        return decimal.TryParse(el.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    // ---- Parsers -------------------------------------------------------

    private static int CalculateCmcFromCost(string cost)
    {
        // Parse each {token} and sum CMC contributions:
        // X/Y/Z = 0, integers = face value, everything else (W,U,B,R,G,C,S,hybrid,phyrexian) = 1
        var total = 0;
        var i = 0;
        while (i < cost.Length)
        {
            if (cost[i] != '{')
            { i++; continue; }
            var end = cost.IndexOf('}', i);
            if (end < 0)
                break;
            var sym = cost[(i + 1)..end];
            total += sym switch
            {
                "X" or "Y" or "Z" => 0,
                _ when int.TryParse(sym, out var n) => n,
                _ => 1,
            };
            i = end + 1;
        }
        return total;
    }

    private static ManaCost ParseManaCost(string cost)
    {
        // Strip braces, then keep only digits + WUBRGC (drop X, hybrid /, phyrexian P, snow S, etc.)
        var cleaned = new string(
            cost.Replace("{", "").Replace("}", "")
                .Where(c => char.IsDigit(c) || "WwUuBbRrGg".Contains(c))
                .ToArray()
        );
        try
        { return ManaCost.Parse(cleaned); }
        catch { return ManaCost.Zero; }
    }

    // The DTO and deck summaries read CardTypes. Keep the historical Tribal bit and
    // the other parts of a single printed side in the search index only.
    private static CardSearchTypes? ParseSearchTypes(
        JsonElement card,
        string full,
        string front,
        CardType flags,
        IReadOnlyList<string> supertypes,
        IReadOnlyList<string> subtypes)
    {
        // Neither word is a subtype, so the whole type line can be asked.
        static bool IsKindred(string line) =>
            line.Contains("Kindred", StringComparison.Ordinal) || line.Contains("Tribal", StringComparison.Ordinal);

        var kindred = IsKindred(front);
        if (kindred)
            flags |= CardType.Tribal;
        if (card.TryGetProperty("layout", out var layout) && layout.GetString() is "split" or "adventure" or "flip" or "prepare")
        {
            var lines = full.Split("//", StringSplitOptions.TrimEntries);
            if (lines.Length == 1 && card.TryGetProperty("card_faces", out var faces) && faces.ValueKind == JsonValueKind.Array)
            {
                lines = [.. faces.EnumerateArray().Select(face =>
                    face.TryGetProperty("type_line", out var type) ? type.GetString() ?? "" : "")];
            }
            if (lines.Length > 1)
            {
                foreach (var line in lines.Skip(1))
                {
                    flags |= ParseCardTypes(line);
                    if (IsKindred(line))
                        flags |= CardType.Tribal;
                    supertypes = [.. supertypes, .. ParseSupertypes(line)];
                    subtypes = [.. subtypes, .. ParseSubtypes(line)];
                }
                return new CardSearchTypes(flags, supertypes, subtypes);
            }
        }
        return kindred ? new CardSearchTypes(flags, supertypes, subtypes) : null;
    }

    private static CardType ParseCardTypes(string typeLine)
    {
        var flags = CardType.None;
        if (typeLine.Contains("Token"))
            flags |= CardType.Token;
        if (typeLine.Contains("Creature"))
            flags |= CardType.Creature;
        if (typeLine.Contains("Instant"))
            flags |= CardType.Instant;
        if (typeLine.Contains("Sorcery"))
            flags |= CardType.Sorcery;
        if (typeLine.Contains("Enchantment"))
            flags |= CardType.Enchantment;
        if (typeLine.Contains("Artifact"))
            flags |= CardType.Artifact;
        if (typeLine.Contains("Land"))
            flags |= CardType.Land;
        if (typeLine.Contains("Planeswalker"))
            flags |= CardType.Planeswalker;
        if (typeLine.Contains("Battle"))
            flags |= CardType.Battle;
        if (flags == CardType.None)
            flags = CardType.Other;
        return flags;
    }

    /// <summary>
    /// The subtypes of a card's front face (CR 205.3).
    /// </summary>
    /// <remarks>
    /// A double-faced card prints both faces' type lines with "//" between them, and taking
    /// everything after the first dash swept the whole back face in. "Legendary Creature —
    /// Human Werewolf // Legendary Creature — Werewolf" gave the front face the subtypes
    /// "Human", "Werewolf", "//", "Legendary" and "Creature" — so a Human answered to "target
    /// Werewolf" before it had transformed, and 642 cards carried a subtype named "//".
    /// <para>
    /// The card's characteristics are its front face's (CR 712.4a), which is the face it is
    /// cast as and the one the deck builder reasons about.
    /// </para>
    /// </remarks>
    private static IReadOnlyList<string> ParseSubtypes(string typeLine)
    {
        var front = FrontFace(typeLine);
        var idx = front.IndexOf('—');
        if (idx < 0)
            return [];
        // Time Lord is a single creature type, despite containing a space.
        return front[(idx + 1)..].Trim().Replace("Time Lord", "Time\u001fLord", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(type => type.Replace('\u001f', ' ')).ToArray();
    }

    private static IReadOnlyList<string> ParseSupertypes(string typeLine)
    {
        // Same trap as the subtypes, and quieter: a card whose back face alone is legendary was
        // legendary on the front too, which is a state-based action away from being sacrificed
        // next to its own twin (CR 704.5j).
        var front = FrontFace(typeLine);
        var supers = new[] { "Legendary", "Basic", "Snow", "World" };
        return supers.Where(front.Contains).ToArray();
    }

    // A part and its result both list the result, so match the card's own name. The id there can
    // be another printing's.
    private static bool IsMeldResult(JsonElement card, string name) =>
        card.TryGetProperty("all_parts", out var parts) && parts.ValueKind == JsonValueKind.Array
        && parts.EnumerateArray().Any(part =>
            part.TryGetProperty("component", out var component) && component.GetString() == "meld_result"
            && part.TryGetProperty("name", out var partName) && partName.GetString() == name);

    internal static string FrontText(CardDefinition card) =>
        card.FrontFaceOracleText ?? FrontFace(card.OracleText);

    /// <summary>The front face of a combined type line, name or rules text.</summary>
    internal static string FrontFace(string value)
    {
        var divider = value.IndexOf("//", StringComparison.Ordinal);
        return divider < 0 ? value.Trim() : value[..divider].Trim();
    }

    /// <summary>
    /// The keywords Scryfall lists, kept as printed.
    /// </summary>
    /// <remarks>
    /// This used to translate each string into a <c>KeywordAbility</c> flag and fold anything
    /// it did not recognise to <c>None</c>. It knew 34 spellings; the bulk file holds 890, so
    /// 12,399 of 38,633 cards lost at least one keyword on the way to the client and to the
    /// AI fact sheet — Enchant, Equip, Cycling, Ward, Flashback, Kicker and Landfall among
    /// them. Nothing downstream needs a flag: both readers want the names.
    /// </remarks>
    private static IReadOnlyList<string> ParseKeywords(JsonElement json)
    {
        if (!json.TryGetProperty("keywords", out var kwArr)
            || kwArr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. kwArr.EnumerateArray()
            .Select(kw => kw.GetString())
            .Where(kw => !string.IsNullOrWhiteSpace(kw))
            .Select(kw => kw!)];
    }

    private static IReadOnlyDictionary<string, string> ParseLegalities(JsonElement json)
    {
        if (!json.TryGetProperty("legalities", out var leg))
            return new Dictionary<string, string>();
        var result = new Dictionary<string, string>();
        foreach (var prop in leg.EnumerateObject())
            result[prop.Name] = prop.Value.GetString() ?? "unknown";
        return result;
    }

    /// <summary>
    /// One of Scryfall's two colour lists, by name. "colors" is what the card is (CR 202.2);
    /// "color_identity" is what it may be played alongside (CR 903.4), and they differ.
    /// </summary>
    private static IReadOnlyList<ManaColor> ParseColorIdentity(JsonElement json, string field)
    {
        if (!json.TryGetProperty(field, out var ci) || ci.ValueKind != JsonValueKind.Array)
        {
            if (json.TryGetProperty("card_faces", out var faces)
                && faces.ValueKind == JsonValueKind.Array
                && faces.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } front)
            {
                return ParseColorIdentity(front, field);
            }

            return [];
        }
        return ci.EnumerateArray()
            .Select(c => c.GetString() switch
            {
                "W" => ManaColor.White,
                "U" => ManaColor.Blue,
                "B" => ManaColor.Black,
                "R" => ManaColor.Red,
                "G" => ManaColor.Green,
                _ => ManaColor.Colorless,
            })
            .ToArray();
    }
}

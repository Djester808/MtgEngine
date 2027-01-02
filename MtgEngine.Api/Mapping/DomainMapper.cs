using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Mapping;

/// <summary>
/// The single card-to-DTO mapping. Every endpoint that returns a card goes through here.
/// </summary>
/// <remarks>
/// It was previously copied inline into five callers, which had already drifted: four of
/// them left <see cref="CardDto.ImageUriLarge"/> unset, so the same card carried a large
/// image URI when fetched from the cards endpoint and null when it arrived inside a
/// collection, a deck suggestion, a commander page or a forum post.
/// </remarks>
public static class DomainMapper
{
    /// <summary>
    /// Catalog data only: the oracle id stands in as the card id. <see cref="CardDto"/> is
    /// served on anonymous pages (forum, explore, commanders), so it carries nothing about
    /// who owns a copy — it used to have an always-empty <c>OwnerId</c>, removed for #24.
    /// </summary>
    public static CardDto ToDto(CardDefinition def) => MapCard(def, forDeck: false);

    /// <summary>Oracle card to DTO. Use the same printing for all display fields and the id offered for Add.</summary>
    internal static CardDto ToDto(CardDefinition def, PrintingDto? printing) =>
        ToDto(printing is null ? def : CardParser.WithPrinting(def, printing));

    internal static CardDto ToDeckCard(CardDefinition def) => MapCard(def, forDeck: true);

    private static CardDto MapCard(CardDefinition def, bool forDeck) => new()
    {
        CardId = def.OracleId,
        OracleId = def.OracleId,
        ScryfallId = def.ScryfallId,
        Name = def.Name,
        Layout = def.Layout,
        ManaCost = string.IsNullOrEmpty(def.ManaCostRaw) ? def.ManaCost.ToString() : def.ManaCostRaw,
        // Scryfall's cmc, not ManaCost.ManaValue: the parsed cost sums generic + coloured
        // pips, which reads X as 0 and counts hybrid pips twice. Cmc is authoritative --
        // see the remarks on CardDefinition.Cmc.
        ManaValue = def.Cmc,
        CardTypes = ToCardTypeDto(def.CardTypes),
        Subtypes = def.Subtypes.ToArray(),
        Supertypes = def.Supertypes.ToArray(),
        OracleText = def.OracleText,
        Power = def.Power,
        Toughness = def.Toughness,
        StartingLoyalty = def.StartingLoyalty,
        Keywords = [.. def.Keywords],
        ImageUriNormal = def.ImageUriNormal,
        ImageUriLarge = def.ImageUriLarge,
        ImageUriNormalBack = def.ImageUriNormalBack,
        ImageUriSmall = def.ImageUriSmall,
        ImageUriArtCrop = def.ImageUriArtCrop,
        ColorIdentity = def.ColorIdentity.Select(ToDto).ToArray(),
        FlavorText = def.FlavorText,
        Artist = def.Artist,
        CollectorNumber = def.CollectorNumber,
        EdhrecRank = def.EdhrecRank,
        ProducedMana = def.ProducedMana?.ToArray(),
        Colors = def.Colors.Select(ToDto).ToArray(),
        SetCode = def.SetCode,
        Rarity = def.Rarity,
        Legalities = def.Legalities.ToDictionary(kv => kv.Key, kv => kv.Value),
        GameChanger = def.GameChanger,
        CommanderFormats = forDeck ? CommanderRules.Formats(def) : null,
        Prices = ToDto(def.Prices),
        // A definition not read from a Scryfall printing knows no finishes; the DTO is never empty.
        Finishes = def.Finishes?.ToArray() ?? ["nonfoil"],
    };

    /// <summary>
    /// Null when no finish has a listing, so the client can tell "unknown" from a real
    /// price without probing six fields. Record equality makes any all-null instance
    /// match <see cref="CardPrices.None"/>.
    /// </summary>
    public static CardPricesDto? ToDto(CardPrices prices) => prices == CardPrices.None
        ? null
        : new CardPricesDto
        {
            Usd = prices.Usd,
            UsdFoil = prices.UsdFoil,
            UsdEtched = prices.UsdEtched,
            Eur = prices.Eur,
            EurFoil = prices.EurFoil,
            Tix = prices.Tix,
            TcgplayerId = prices.TcgplayerId,
            CardmarketId = prices.CardmarketId,
            MtgoId = prices.MtgoId,
        };

    /// <summary>
    /// The single collection-entry mapping — decks, collections, and forum posts all
    /// return their card rows through here.
    /// </summary>
    /// <remarks>
    /// Previously copied inline into six callers, which had drifted twice over: only the
    /// deck and forum copies normalized <see cref="CollectionCardDto.Board"/>, and two
    /// copies resolved the definition by oracle id even when the row pinned a printing.
    /// Resolve <paramref name="def"/> via
    /// <see cref="CardLookupExtensions.ResolveForEntryAsync"/> so the pinned printing's
    /// art wins on every endpoint.
    /// </remarks>
    public static CollectionCardDto ToDto(CollectionCard card, CardDefinition? def, bool isDeck = false) => new()
    {
        Language = card.Language,
        Condition = card.Condition,
        Tags = System.Text.Json.JsonSerializer.Deserialize<string[]>(card.TagsJson) ?? [],
        Id = card.Id,
        OracleId = card.OracleId,
        ScryfallId = card.ScryfallId,
        Quantity = card.Quantity,
        QuantityFoil = card.QuantityFoil,
        QuantityEtched = card.QuantityEtched,
        FinishData = MtgEngine.Api.Services.CollectionFinishData.Summaries(card),
        Notes = card.Notes,
        Board = NormalizeBoard(card.Board),
        StorageLocationId = card.StorageLocationId,
        CategoryIds = card.CategoryIds,
        AddedAt = card.AddedAt,
        PriceUsdAtAdd = card.PriceUsdAtAdd,
        PriceUsdFoilAtAdd = card.PriceUsdFoilAtAdd,
        PriceUsdEtchedAtAdd = card.PriceUsdEtchedAtAdd,
        CardDetails = def is null ? null : MapCard(def, isDeck),
    };

    /// <summary>
    /// The public projection of a deck row, for anonymous readers of a published deck.
    /// </summary>
    /// <remarks>
    /// The forum post detail used to return <see cref="ToDto(CollectionCard, CardDefinition?, bool)"/>
    /// to anyone, which published the owner's notes, tags, condition, language, acquisition
    /// date and price at add (per row and per finish) — issue #24. Owner endpoints keep the
    /// full row; anonymous ones go through here, and <see cref="PublicDeckCardDto"/> has no
    /// property that could carry any of it.
    /// </remarks>
    public static PublicDeckCardDto ToPublicDto(CollectionCard card, CardDefinition? def) => new()
    {
        CategoryIds = card.CategoryIds,
        Id = card.Id,
        OracleId = card.OracleId,
        ScryfallId = card.ScryfallId,
        Quantity = card.Quantity,
        QuantityFoil = card.QuantityFoil,
        QuantityEtched = card.QuantityEtched,
        Board = NormalizeBoard(card.Board),
        CardDetails = def is null ? null : ToDto(def),
    };

    private static string NormalizeBoard(string board) => board is "main" or "side" or "maybe" ? board : "main";

    internal static ManaColorDto ToDto(ManaColor c) => c switch
    {
        ManaColor.White => ManaColorDto.W,
        ManaColor.Blue => ManaColorDto.U,
        ManaColor.Black => ManaColorDto.B,
        ManaColor.Red => ManaColorDto.R,
        ManaColor.Green => ManaColorDto.G,
        ManaColor.Colorless => ManaColorDto.C,
        _ => ManaColorDto.C
    };

    public static CardTypeDto[] ToCardTypeDto(CardType flags)
    {
        var result = new List<CardTypeDto>();
        if (flags.HasFlag(CardType.Creature))
            result.Add(CardTypeDto.Creature);
        if (flags.HasFlag(CardType.Instant))
            result.Add(CardTypeDto.Instant);
        if (flags.HasFlag(CardType.Sorcery))
            result.Add(CardTypeDto.Sorcery);
        if (flags.HasFlag(CardType.Enchantment))
            result.Add(CardTypeDto.Enchantment);
        if (flags.HasFlag(CardType.Artifact))
            result.Add(CardTypeDto.Artifact);
        if (flags.HasFlag(CardType.Land))
            result.Add(CardTypeDto.Land);
        if (flags.HasFlag(CardType.Planeswalker))
            result.Add(CardTypeDto.Planeswalker);
        if (flags.HasFlag(CardType.Battle))
            result.Add(CardTypeDto.Battle);
        if (flags.HasFlag(CardType.Tribal))
            result.Add(CardTypeDto.Tribal);
        if (flags.HasFlag(CardType.Token))
            result.Add(CardTypeDto.Token);
        if (flags.HasFlag(CardType.Other))
            result.Add(CardTypeDto.Other);
        return result.ToArray();
    }
}

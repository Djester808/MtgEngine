using MtgEngine.Domain.Enums;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Domain.Models;

/// <summary>Type words available to catalogue search when they differ from the front-face fields.</summary>
public sealed record CardSearchTypes(CardType Flags, IReadOnlyList<string> Supertypes, IReadOnlyList<string> Subtypes);

/// <summary>
/// Catalog data used by collection and deck features, loaded from Scryfall.
/// Includes Oracle characteristics and the resolved printing's display/price metadata.
/// This is not an individual game card or an executable rules program.
/// </summary>
public sealed class CardDefinition
{
    public string OracleId { get; init; } = string.Empty;
    /// <summary>The printing behind the images, prices and finishes, or null without a source printing.</summary>
    public string? ScryfallId { get; init; }
    public string Name { get; init; } = string.Empty;
    /// <summary>A token, emblem, art card or other entry that is no card for a deck.</summary>
    public bool IsNonCard { get; init; }
    /// <summary>Scryfall's layout of the card: "normal", "split", "adventure", "transform" and so on. Null when unknown.</summary>
    public string? Layout { get; init; }
    public ManaCost ManaCost { get; init; } = ManaCost.Zero;
    /// <summary>Raw Scryfall mana cost string e.g. "{2}{W}{B}". Used for display only.</summary>
    public string ManaCostRaw { get; init; } = string.Empty;
    /// <summary>Authoritative mana value (CMC) from Scryfall's cmc field. Use this for filtering.</summary>
    public int Cmc { get; init; }
    public CardType CardTypes { get; init; }
    public CardSearchTypes? SearchTypes { get; init; }
    public IReadOnlyList<string> Subtypes { get; init; } = [];
    public IReadOnlyList<string> Supertypes { get; init; } = [];
    public string OracleText { get; init; } = string.Empty;
    /// <summary>Separate front-face text when the card has faces. An empty front stays empty.</summary>
    public string? FrontFaceOracleText { get; init; }
    public int? Power { get; init; }
    public int? Toughness { get; init; }
    /// <summary>A printed box can contain a nonnumeric value such as *.</summary>
    public bool HasPowerToughnessBox
    {
        get => field || Power.HasValue && Toughness.HasValue;
        init;
    }
    /// <summary>The combined face of a meld pair. It is no card of a deck (CR 712.4b).</summary>
    public bool IsMeldResult { get; init; }
    public int? StartingLoyalty { get; init; }

    /// <summary>
    /// The keywords Scryfall lists for this card, spelled the way it spells them
    /// ("First strike", "Ward", "Cycling").
    /// </summary>
    /// <remarks>
    /// Carried as the printed strings rather than as a flags enum. The enum this replaced
    /// recognised 34 of the 890 keyword spellings in the bulk file and silently dropped the
    /// rest, so 12,399 of 38,633 cards reached the client and the AI's fact sheet missing at
    /// least one keyword — Ward, Cycling, Flashback, Kicker and Landfall among them.
    /// </remarks>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    // Scryfall image URIs and metadata -- populated by ScryfallService
    public string? ImageUriNormal { get; init; }
    public string? ImageUriLarge { get; init; }
    public string? ImageUriNormalBack { get; init; }
    public string? ImageUriSmall { get; init; }
    public string? ImageUriArtCrop { get; init; }
    public IReadOnlyList<ManaColor> ColorIdentity { get; init; } = [];

    /// <summary>
    /// The colours the card <em>is</em> (CR 202.2), which is not the same list as
    /// <see cref="ColorIdentity"/> (CR 903.4).
    /// </summary>
    /// <remarks>
    /// A card's colour comes from its mana cost and colour indicator; its identity also counts
    /// the mana symbols in its rules text, and a devoid card's identity keeps colours the card
    /// itself does not have. The two lists differ on 1,158 nonland cards in the corpus - Bosh,
    /// Iron Golem is a colourless spell with a red identity, and Wasteland Strangler is a
    /// colourless spell with a black one - so a rules question about colour answered from the
    /// identity is wrong about every one of them.
    /// </remarks>
    public IReadOnlyList<ManaColor> Colors { get; init; } = [];

    public string? FlavorText { get; init; }
    public string? Artist { get; init; }
    public int? EdhrecRank { get; init; }
    public string? CollectorNumber { get; init; }
    public IReadOnlyList<string>? ProducedMana { get; init; }
    /// <summary>Gold-bordered, oversized or memorabilia printing, ineligible for an AI budget.</summary>
    public bool UnplayablePrinting { get; init; }
    public string? SetCode { get; init; }
    public string? Rarity { get; init; }
    public IReadOnlyDictionary<string, string> Legalities { get; init; } = new Dictionary<string, string>();
    public bool GameChanger { get; init; }
    /// <summary>Prices of the printing this definition currently reflects (per-printing, not per-oracle).</summary>
    public CardPrices Prices { get; init; } = CardPrices.None;
    /// <summary>
    /// The finishes the printing this definition reflects comes in (nonfoil, foil, etched, in
    /// that order). Null when the definition was not read from a Scryfall printing, so nothing
    /// is known about them and a collection write is not checked against them.
    /// </summary>
    public IReadOnlyList<string>? Finishes { get; init; }

    public bool IsCreature => CardTypes.HasFlag(CardType.Creature);
    public bool IsInstant => CardTypes.HasFlag(CardType.Instant);
    public bool IsSorcery => CardTypes.HasFlag(CardType.Sorcery);
    public bool IsLand => CardTypes.HasFlag(CardType.Land);
    public bool IsBasicLand => IsLand && Supertypes.Any(s => s.Equals("Basic", StringComparison.OrdinalIgnoreCase));
    public bool IsEnchantment => CardTypes.HasFlag(CardType.Enchantment);
    public bool IsArtifact => CardTypes.HasFlag(CardType.Artifact);
    public bool IsPlaneswalker => CardTypes.HasFlag(CardType.Planeswalker);
    public bool IsBattle => CardTypes.HasFlag(CardType.Battle);
    public bool IsNonland => !IsLand;
}

using System.Text.RegularExpressions;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// Format rules shared by every path that puts a card into a Commander deck.
/// </summary>
internal static class CommanderRules
{
    /// <summary>
    /// True only when Scryfall reports the card as <c>legal</c> in Commander.
    /// </summary>
    /// <remarks>
    /// Checking <c>!= "banned"</c> is not equivalent and was the bug this replaces.
    /// Scryfall reports four values, and <c>not_legal</c> is the common one: it covers
    /// every card never printed for the format -- Un-sets, Alchemy digital-only cards,
    /// and standalone Universes Beyond products such as the Marvel sets. Those are not
    /// banned, so a banned-only check waved them straight through into decks.
    /// </remarks>
    public static bool IsLegalInCommander(CardDefinition def) => IsLegalIn(def, "commander");

    /// <summary>True when the card is in Brawl's pool, which is Scryfall's <c>standardbrawl</c>.</summary>
    public static bool IsLegalInBrawl(CardDefinition def) => IsLegalIn(def, DeckLegality.StandardBrawl);

    private static bool IsLegalIn(CardDefinition def, string format) =>
        def.Legalities.TryGetValue(format, out var legality)
        && string.Equals(legality, "legal", StringComparison.OrdinalIgnoreCase);

    // Grist: "As long as Grist isn't on the battlefield, it's a 1/1 Insect creature". The ability
    // works during deck construction, so the card is a creature card for CR 903.3.
    private static readonly Regex CreatureOffBattlefield = new(
        @"isn't on the battlefield, it's an? [^.\n]*\bcreature\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(50));

    /// <summary>
    /// Checks designation and the Commander pool. Brawl checks its pool separately on the card.
    /// </summary>
    public static bool IsCommanderEligible(CardDefinition card, bool brawl = false, bool paired = false) =>
        (brawl || IsLegalInCommander(card)) && CanBeDesignated(card, brawl, paired);

    /// <summary>
    /// CR 903.3, 903.3a and 903.12c, judged on the front face independently of the card pool.
    /// Only Spacecraft require power and toughness boxes. A Background that is not a creature
    /// needs a chooser (CR 702.124k).
    /// </summary>
    internal static bool CanBeDesignated(CardDefinition card, bool brawl, bool paired)
    {
        // CR 903.3 asks for a card; a meld result is two cards' combined face (CR 712.4b).
        if (card.IsMeldResult || card.CardTypes.HasFlag(CardType.Token))
            return false;
        var legendary = card.Supertypes.Contains("Legendary");
        if (IsBackground(card) && !card.IsCreature)
            return paired && legendary;

        var text = CardParser.FrontText(card);
        if (legendary && (card.IsCreature || CreatureOffBattlefield.IsMatch(text) || brawl && card.IsPlaneswalker
            || card.Subtypes.Contains("Vehicle") || card.Subtypes.Contains("Spacecraft") && card.HasPowerToughnessBox))
            return true;
        return text.Contains("can be your commander", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBackground(CardDefinition card) =>
        card.IsEnchantment && card.Subtypes.Contains("Background");

    /// <summary>The formats in which this card can lead a deck on its own, pool included.</summary>
    internal static string[] Formats(CardDefinition card)
    {
        var formats = new List<string>(2);
        if (IsCommanderEligible(card))
            formats.Add("commander");
        if (IsLegalInBrawl(card) && IsCommanderEligible(card, brawl: true))
            formats.Add("brawl");
        return [.. formats];
    }
}

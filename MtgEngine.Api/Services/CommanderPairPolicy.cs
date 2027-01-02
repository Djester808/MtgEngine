using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>Compatibility of the two designated commanders under CR 702.124.</summary>
public static class CommanderPairPolicy
{
    /// <summary>Requires a compatible pair in the Commander pool. Brawl checks its pool separately.</summary>
    public static bool CanPair(CardDefinition first, CardDefinition second, bool brawl = false) =>
        (brawl || CommanderRules.IsLegalInCommander(first) && CommanderRules.IsLegalInCommander(second))
        && AbilitiesMatch(first, second, brawl);

    /// <summary>Judge both roles and their abilities independently of either card's pool status.</summary>
    internal static bool AbilitiesMatch(CardDefinition first, CardDefinition second, bool brawl) =>
        first.OracleId != second.OracleId
        && CommanderRules.CanBeDesignated(first, brawl, paired: true)
        && CommanderRules.CanBeDesignated(second, brawl, paired: true)
        && Roles(first).Any(role => Roles(second).Contains(role.Reverse()));

    // The same reciprocal keys drive designation and the catalogue index. CR 702.124f–j:
    // each ability stands alone, and named partners must name one another.
    private readonly record struct Role(string Self, string Other, bool Named = false)
    {
        public Role Reverse() => new(Other, Self, Named);
    }

    private static IEnumerable<Role> Roles(CardDefinition card)
    {
        if (!card.Supertypes.Contains("Legendary"))
            yield break;
        if (CommanderRules.IsBackground(card))
        {
            yield return new("Background", "Choose");
            // Faceless One is a creature too, and keeps its own "Choose a Background".
            if (!card.IsCreature)
                yield break;
        }
        if (card.IsCreature && card.Subtypes.Count == 2 && card.Subtypes.Contains("Time Lord") && card.Subtypes.Contains("Doctor"))
            yield return new("Doctor", "Companion");

        const string named = "PARTNER WITH ";
        foreach (var line in CardParser.FrontText(card).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var ability = line.Split('(')[0].Trim().TrimEnd('.').Replace('’', '\'').ToUpperInvariant();
            if (ability == "FRIENDS FOREVER")
                ability = "PARTNER—FRIENDS FOREVER";
            if (ability == "PARTNER" || ability.StartsWith("PARTNER—", StringComparison.Ordinal))
                yield return new(ability, ability);
            else if (ability.StartsWith(named, StringComparison.Ordinal))
                yield return new(CardParser.FrontFace(card.Name).Replace('’', '\'').ToUpperInvariant(), ability[named.Length..], true);
            else if (ability == "CHOOSE A BACKGROUND")
                yield return new("Choose", "Background");
            else if (card.IsCreature && ability == "DOCTOR'S COMPANION")
                yield return new("Companion", "Doctor");
        }
    }

    /// <summary>Built once per catalogue. A request visits only the matching CR 702.124 groups.</summary>
    internal sealed class PartnerIndex(IEnumerable<CardDefinition> cards)
    {
        private readonly ILookup<Role, CardDefinition> _byRole = cards
            .SelectMany(card => Roles(card), (card, role) => (card, role))
            .OrderBy(entry => entry.card.Name, StringComparer.OrdinalIgnoreCase)
            .ToLookup(entry => entry.role, entry => entry.card);

        /// <summary>
        /// What a deck editor may offer. Unlike <see cref="CanPair"/>, which leaves a Brawl pool
        /// violation to the verdict on the card, both cards must be in the pool here.
        /// </summary>
        internal IEnumerable<CardDefinition> Matches(CardDefinition first, bool brawl) =>
            Roles(first).OrderByDescending(role => role.Named)
                .SelectMany(role => _byRole[role.Reverse()])
                .DistinctBy(card => card.OracleId)
                .Where(card => CanPair(first, card, brawl)
                    && (!brawl || CommanderRules.IsLegalInBrawl(first) && CommanderRules.IsLegalInBrawl(card)));
    }
}

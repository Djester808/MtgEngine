using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// Commander and Brawl construction (CR 903.3–903.5, 903.12, 702.124) over resolved oracle metadata.
/// Reports all problems so a deck under construction can still be saved.
/// </summary>
public static class CommanderDeckLegality
{
    /// <summary>CR 903.5a.</summary>
    public const int DeckSize = 100;

    /// <summary>What the designated commanders allow in this deck.</summary>
    internal sealed record CommanderCheck(CommanderExceptions Exceptions, Func<CardDefinition, ManaColor[]>? OutsideIdentity);

    /// <summary>Check the designation once and return the colour check for cards in Main.</summary>
    internal static CommanderCheck CheckCommanders(
        IReadOnlyList<DeckLegalityEntry> main, string? commanderOracleId, string? partnerOracleId, string? chosenColor,
        List<DeckLegalityIssue> issues, bool brawl)
    {
        var commanders = Commanders(main, commanderOracleId, partnerOracleId, issues, brawl);
        var exceptions = CommanderExceptions.For(commanders, chosenColor);
        // CR 702.124c: two commanders share one, combined colour identity. With no commander the
        // identity is undefined (CR 903.4f), so nothing can be outside it. Nor is it judged when the
        // commander changes it (CR 101.1, 113.6n) in words the server does not understand.
        if (commanders.Count == 0 || !exceptions.AllRead)
            return new(exceptions, null);
        var basic = brawl && exceptions.Identity.Count == 0 ? PreferredBasicType(main) : null;
        return new(exceptions, card => exceptions.StillOutside(card, OutsideIdentity(card, exceptions.Identity, basic)));
    }

    // CR 903.12e: count basic land types across printings and names, breaking ties in WUBRG order.
    private static ManaColor? PreferredBasicType(IReadOnlyList<DeckLegalityEntry> main) =>
        main.Where(entry => entry.Card is { } card && card.IsBasicLand)
            .SelectMany(entry => entry.Card!.Subtypes.Select(BasicLandColor).OfType<ManaColor>(),
                (entry, color) => (Color: color, entry.Copies))
            .GroupBy(entry => entry.Color)
            .OrderByDescending(group => group.Sum(entry => entry.Copies))
            .ThenBy(group => group.Key)
            .Select(group => (ManaColor?)group.Key)
            .FirstOrDefault();

    /// <summary>
    /// The designated commanders that are in the deck and resolved, after recording any problem with
    /// the designation itself (CR 903.3, 903.3a, 702.124).
    /// </summary>
    private static List<CardDefinition> Commanders(
        IReadOnlyList<DeckLegalityEntry> main, string? commanderOracleId, string? partnerOracleId,
        List<DeckLegalityIssue> issues, bool brawl)
    {
        if (commanderOracleId is null)
        {
            issues.Add(DeckLegalityIssue.NoCommander);
            return [];
        }
        string[] designated = partnerOracleId is null ? [commanderOracleId] : [commanderOracleId, partnerOracleId];
        var entries = designated
            .Select(id => main.FirstOrDefault(entry => string.Equals(entry.OracleId, id, StringComparison.Ordinal)))
            .ToList();
        if (entries.Any(entry => entry.OracleId is null))
        {
            issues.Add(DeckLegalityIssue.CommanderNotInDeck);
            return [];
        }
        var commanders = entries.Where(entry => entry.Card is not null).Select(entry => entry.Card!).ToList();
        if (commanders.Count != designated.Length)
            return commanders; // metadata missing: nothing to judge the designation by
        if (commanders.Count == 1 && !CommanderRules.IsCommanderEligible(commanders[0], brawl))
            issues.Add(DeckLegalityIssue.IneligibleCommander);
        if (commanders.Count == 2 && !CommanderPairPolicy.CanPair(commanders[0], commanders[1], brawl))
            issues.Add(DeckLegalityIssue.IncompatiblePair);
        return commanders;
    }

    /// <summary>
    /// The colours outside the identity: CR 903.5c (colour identity) and 903.5d (a land's basic
    /// land types), each colour once, in WUBRG order.
    /// </summary>
    private static ManaColor[] OutsideIdentity(CardDefinition card, IReadOnlySet<ManaColor> identity, ManaColor? basic)
    {
        var landColors = card.IsLand
            ? card.Subtypes.Select(BasicLandColor).OfType<ManaColor>()
            : [];
        var allowedBasic = basic is { } colorType && card.IsBasicLand && landColors.Contains(colorType)
            ? basic : null;
        return [.. card.ColorIdentity.Concat(landColors)
            .Where(color => color != ManaColor.Colorless && color != allowedBasic && !identity.Contains(color))
            .Distinct()
            .Order()];
    }

    private static ManaColor? BasicLandColor(string type) => type switch
    {
        "Plains" => ManaColor.White,
        "Island" => ManaColor.Blue,
        "Swamp" => ManaColor.Black,
        "Mountain" => ManaColor.Red,
        "Forest" => ManaColor.Green,
        _ => null,
    };
}

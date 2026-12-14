using System.Globalization;
using System.Text.RegularExpressions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>One main-deck card and how many copies of it the deck holds, across every finish.</summary>
/// <param name="Card">Null when the catalog cannot resolve the card; it still counts toward the deck size.</param>
public readonly record struct DeckLegalityEntry(string OracleId, CardDefinition? Card, int Copies);

/// <summary>
/// Commander deck construction (CR 903.3–903.5, 702.124) over resolved oracle metadata. Pure: it
/// reports every problem rather than stopping at the first, because a deck under construction is
/// expected to be illegal and the builder shows the user what is left to fix.
/// </summary>
public static partial class CommanderDeckLegality
{
    /// <summary>CR 903.5a.</summary>
    public const int DeckSize = 100;

    public static DeckLegalityDto Evaluate(
        IReadOnlyList<DeckLegalityEntry> main, string? commanderOracleId, string? partnerOracleId)
    {
        var issues = new List<DeckLegalityIssue>();
        var cardCount = main.Sum(entry => entry.Copies);
        if (cardCount != DeckSize)
            issues.Add(DeckLegalityIssue.DeckSize);

        var commanders = Commanders(main, commanderOracleId, partnerOracleId, issues);
        // CR 702.124c: two commanders share one, combined colour identity. With no commander the
        // identity is undefined (CR 903.4f), so nothing can be outside it.
        HashSet<ManaColor>? identity = commanders.Count == 0 ? null
            : [.. commanders.SelectMany(card => card.ColorIdentity).Where(color => color != ManaColor.Colorless)];

        var resolved = main.Where(entry => entry.Card is not null)
            .GroupBy(entry => entry.OracleId, StringComparer.Ordinal)
            .Select(group => (Card: group.First().Card!, Copies: group.Sum(entry => entry.Copies)))
            .ToList();
        // CR 903.5b: singleton is by English name, so copies are counted per name, not per oracle id.
        var copiesByName = resolved
            .GroupBy(entry => entry.Card.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Copies), StringComparer.OrdinalIgnoreCase);

        var cards = new List<DeckLegalityCardDto>();
        foreach (var (card, copies) in resolved)
        {
            var cardIssues = new List<CardLegalityIssue>();
            if (FormatIssue(card) is { } legality)
                cardIssues.Add(legality);
            if (copiesByName[card.Name] > CopyLimit(card))
                cardIssues.Add(CardLegalityIssue.TooManyCopies);
            ManaColor[] outside = identity is null ? [] : OutsideIdentity(card, identity);
            if (outside.Length > 0)
                cardIssues.Add(CardLegalityIssue.ColorIdentity);
            if (cardIssues.Count > 0)
                cards.Add(new DeckLegalityCardDto(card.OracleId, card.Name, copies, [.. cardIssues],
                    [.. outside.Select(color => DomainMapper.ToDto(color))]));
        }

        return new DeckLegalityDto(issues.Count == 0 && cards.Count == 0, cardCount, [.. issues], [.. cards]);
    }

    /// <summary>
    /// The designated commanders that are in the deck and resolved, after recording any problem with
    /// the designation itself (CR 903.3, 903.3a, 702.124).
    /// </summary>
    private static List<CardDefinition> Commanders(
        IReadOnlyList<DeckLegalityEntry> main, string? commanderOracleId, string? partnerOracleId,
        List<DeckLegalityIssue> issues)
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
        if (commanders.Count == 1 && !CommanderRules.IsCommanderEligible(commanders[0]))
            issues.Add(DeckLegalityIssue.IneligibleCommander);
        if (commanders.Count == 2 && !CommanderPairPolicy.CanPair(commanders[0], commanders[1]))
            issues.Add(DeckLegalityIssue.IncompatiblePair);
        return commanders;
    }

    /// <summary>
    /// Format legality is not a rule of the game but the format's list (CR 100.6), and no card text
    /// can change it (CR 113.6n). Scryfall reports it per card; only <c>legal</c> is legal.
    /// </summary>
    private static CardLegalityIssue? FormatIssue(CardDefinition card)
    {
        if (CommanderRules.IsLegalInCommander(card))
            return null;
        return card.Legalities.TryGetValue("commander", out var legality)
            && string.Equals(legality, "banned", StringComparison.OrdinalIgnoreCase)
            ? CardLegalityIssue.Banned
            : CardLegalityIssue.NotLegal;
    }

    /// <summary>
    /// The colours outside the identity: CR 903.5c (colour identity) and 903.5d (a land's basic
    /// land types), each colour once, in WUBRG order.
    /// </summary>
    private static ManaColor[] OutsideIdentity(CardDefinition card, HashSet<ManaColor> identity)
    {
        var landColors = card.IsLand
            ? card.Subtypes.Select(BasicLandColor).OfType<ManaColor>()
            : [];
        return [.. card.ColorIdentity.Concat(landColors)
            .Where(color => color != ManaColor.Colorless && !identity.Contains(color))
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

    /// <summary>
    /// CR 903.5b allows one copy of each name other than basic lands. A card that says how many
    /// copies a deck can have modifies that rule for itself (CR 101.1, 113.6n).
    /// </summary>
    private static int CopyLimit(CardDefinition card)
    {
        if (card.IsLand && card.Supertypes.Contains("Basic"))
            return int.MaxValue;
        foreach (Match match in CopyPermission().Matches(card.OracleText))
        {
            if (!string.Equals(match.Groups["name"].Value, card.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (match.Groups["any"].Success)
                return int.MaxValue;
            var count = match.Groups["count"].Value;
            if (int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric))
                return numeric;
            return count.ToLowerInvariant() switch
            {
                "two" => 2,
                "three" => 3,
                "four" => 4,
                "five" => 5,
                "six" => 6,
                "seven" => 7,
                "eight" => 8,
                "nine" => 9,
                "ten" => 10,
                _ => 1,
            };
        }
        return 1;
    }

    [GeneratedRegex(@"A deck can have (?:(?<any>any number of)|up to (?<count>\w+)) cards named (?<name>[^.\r\n]+)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyPermission();
}

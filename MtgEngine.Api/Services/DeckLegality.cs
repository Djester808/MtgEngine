using System.Globalization;
using System.Text.RegularExpressions;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>One row and how many copies it holds across all finishes.</summary>
/// <param name="Card">Null when the catalog cannot resolve the card. It still counts toward board size.</param>
public readonly record struct DeckLegalityEntry(string OracleId, CardDefinition? Card, int Copies);

/// <summary>Format selection, board counts and card checks shared by deck detail and rechecks.</summary>
internal sealed partial record DeckLegality(string Key, int? MinCards, int? MaxCards, int? SideboardLimit)
{
    internal const string StandardBrawl = "standardbrawl";
    internal static readonly DeckLegality Commander = new("commander", CommanderDeckLegality.DeckSize, CommanderDeckLegality.DeckSize, null);

    internal static DeckLegality? ForFormat(string? format) => format switch
    {
        "oathbreaker" => new(format, null, null, null),
        "historic" or "timeless" => Constructed(format),
        _ => ForSearchFormat(format),
    };

    /// <summary>The deck formats exposed by catalogue search, with their Scryfall pool keys.</summary>
    internal static DeckLegality? ForSearchFormat(string? format) => format switch
    {
        "commander" => Commander,
        "brawl" => new(StandardBrawl, 60, 60, null),
        "standard" or "pioneer" or "modern" or "legacy" or "vintage" or "pauper"
            => Constructed(format),
        _ => null,
    };

    private static DeckLegality Constructed(string format) => new(format, 60, null, 15);

    private bool IsConstructed => SideboardLimit.HasValue;
    private bool JudgesConstruction => Key != "oathbreaker";
    private bool UsesCommanders => Key is "commander" or StandardBrawl;

    internal bool NeedsDefinition(CollectionCard row) => row.Board != "side" || !UsesCommanders;

    private string[] CheckedRules() => Key switch
    {
        "commander" or StandardBrawl =>
        [
            nameof(DeckLegalityIssue.DeckSize), nameof(DeckLegalityIssue.NoCommander),
            nameof(DeckLegalityIssue.CommanderNotInDeck), nameof(DeckLegalityIssue.IneligibleCommander),
            nameof(DeckLegalityIssue.IncompatiblePair), nameof(CardLegalityIssue.NotLegal),
            nameof(CardLegalityIssue.Banned), nameof(CardLegalityIssue.TooManyCopies), nameof(CardLegalityIssue.ColorIdentity),
        ],
        "oathbreaker" => [nameof(CardLegalityIssue.NotLegal), nameof(CardLegalityIssue.Banned)],
        _ =>
        [
            nameof(DeckLegalityIssue.DeckSize), nameof(DeckLegalityIssue.SideboardSize),
            nameof(CardLegalityIssue.NotLegal), nameof(CardLegalityIssue.Banned),
            nameof(CardLegalityIssue.TooManyCopies), nameof(CardLegalityIssue.Restricted),
        ],
    };

    internal DeckLegalityDto Evaluate(Collection deck, IEnumerable<(CollectionCard Row, CardDefinition? Card)> rows)
    {
        var main = new List<DeckLegalityEntry>();
        var side = new List<DeckLegalityEntry>();
        foreach (var (row, card) in rows)
        {
            if (row.Board == "maybe")
                continue;
            // Seeded decks also use "commander" for rows in Main.
            var board = row.Board == "side" ? side : main;
            board.Add(new(row.OracleId, card, row.Quantity + row.QuantityFoil + row.QuantityEtched));
        }
        return Evaluate(main, side, deck.CommanderOracleId, deck.SecondaryCommanderOracleId, deck.CommanderColor);
    }

    internal DeckLegalityDto Evaluate(IReadOnlyList<DeckLegalityEntry> main, IReadOnlyList<DeckLegalityEntry> side,
        string? commanderOracleId, string? partnerOracleId, string? commanderColor = null)
    {
        // CR 903.5e: Side contributes only its count in Commander and Brawl.
        var commanderIssues = new List<DeckLegalityIssue>();
        var commanders = UsesCommanders
            ? CommanderDeckLegality.CheckCommanders(main, commanderOracleId, partnerOracleId, commanderColor, commanderIssues, Key == StandardBrawl)
            : null;
        // CR 101.1, 113.6n: a commander's own sentence comes before the format's size and colours.
        // One that could not be read leaves both unjudged, never broken.
        var exceptions = commanders?.Exceptions;
        var rulesRead = exceptions?.AllRead ?? true;
        var minCards = rulesRead ? MinCards : null;
        var maxCards = rulesRead && exceptions?.NoMaximumSize != true ? MaxCards : null;

        var issues = new List<DeckLegalityIssue>();
        var cardCount = main.Sum(entry => entry.Copies);
        var sideCount = side.Sum(entry => entry.Copies);
        if (cardCount < minCards || cardCount > maxCards)
            issues.Add(DeckLegalityIssue.DeckSize);
        if (sideCount > SideboardLimit)
            issues.Add(DeckLegalityIssue.SideboardSize);
        issues.AddRange(commanderIssues);

        var judged = (UsesCommanders ? main : main.Concat(side)).ToList();
        var (cards, waiting) = CheckCards(judged, commanders);
        // A rule that is not settled is not one the deck was checked for.
        var unsettled = !rulesRead ? ChangedByCommanders : waiting ? [nameof(CardLegalityIssue.ColorIdentity)] : [];
        var unread = judged.Where(entry => entry.Card is null).Sum(entry => entry.Copies);
        return new DeckLegalityDto(issues.Count == 0 && cards.Length == 0, cardCount, [.. issues], cards,
            minCards, maxCards, sideCount, SideboardLimit, [.. CheckedRules().Except(unsettled)],
            JudgesConstruction && unread == 0 && rulesRead && !waiting, unread)
        {
            CommanderRules = [.. (exceptions?.Rules ?? []).Select(rule =>
                new CommanderRuleDto(rule.Text, rule.IsRead, rule.ChoosesColor, exceptions!.ColorMissing(rule)))],
        };
    }

    private static readonly string[] ChangedByCommanders = [nameof(DeckLegalityIssue.DeckSize), nameof(CardLegalityIssue.ColorIdentity)];

    /// <returns>The cards with a violation, and whether one waits for the deck's chosen colour.</returns>
    private (DeckLegalityCardDto[] Cards, bool Waiting) CheckCards(IEnumerable<DeckLegalityEntry> entries,
        CommanderDeckLegality.CommanderCheck? commanders)
    {
        var waiting = false;
        var resolved = entries.Where(entry => entry.Card is not null).ToList();
        // Commander reports each oracle id separately but shares the singleton limit by English name.
        // Constructed groups by name already, so there the two counts are the same.
        var copiesByName = resolved.GroupBy(entry => entry.Card!.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(entry => entry.Copies), StringComparer.OrdinalIgnoreCase);
        var groups = IsConstructed
            ? resolved.GroupBy(entry => entry.Card!.Name, StringComparer.OrdinalIgnoreCase)
            : resolved.GroupBy(entry => entry.OracleId, StringComparer.Ordinal);

        var cards = new List<DeckLegalityCardDto>();
        foreach (var group in groups)
        {
            // mutation-gate equivalent `group.FirstOrDefault`: a group always has an entry.
            var card = group.First().Card!;
            var copies = group.Sum(entry => entry.Copies);
            var cardIssues = new List<CardLegalityIssue>();
            var limit = CheckPoolAndCopies(card, copiesByName[card.Name], cardIssues);
            var outside = commanders?.OutsideIdentity?.Invoke(card) ?? [];
            if (commanders?.Exceptions.WaitsForColor(card, outside) == true)
            {
                // The right choice could still let this card in, so it is not checked yet.
                waiting = true;
                outside = [];
            }
            if (outside.Length > 0)
                cardIssues.Add(CardLegalityIssue.ColorIdentity);
            if (cardIssues.Count > 0)
                cards.Add(new DeckLegalityCardDto(card.OracleId, card.Name, copies, [.. cardIssues],
                    [.. outside.Select(color => DomainMapper.ToDto(color))], limit));
        }
        return ([.. cards], waiting);
    }

    private static bool IsLegal(string? status) => string.Equals(status, "legal", StringComparison.OrdinalIgnoreCase);
    private static bool IsRestricted(string? status) => string.Equals(status, "restricted", StringComparison.OrdinalIgnoreCase);

    internal bool InCardPool(CardDefinition card)
    {
        var status = card.Legalities.GetValueOrDefault(Key);
        return IsLegal(status) || IsRestricted(status);
    }

    /// <summary>Format lists override copy permissions (CR 100.6, 113.6n). Return only a violated limit.</summary>
    private int? CheckPoolAndCopies(CardDefinition card, int copies, List<CardLegalityIssue> issues)
    {
        var status = card.Legalities.GetValueOrDefault(Key);
        if (IsConstructed && IsRestricted(status))
        {
            if (copies <= 1)
                return null;
            issues.Add(CardLegalityIssue.Restricted);
            return 1;
        }
        if (!IsLegal(status))
            issues.Add(string.Equals(status, "banned", StringComparison.OrdinalIgnoreCase)
                ? CardLegalityIssue.Banned : CardLegalityIssue.NotLegal);

        if (!JudgesConstruction)
            return null;
        var allowed = CopyLimit(card, IsConstructed ? 4 : 1);
        if (copies <= allowed)
            return null;
        issues.Add(CardLegalityIssue.TooManyCopies);
        return allowed;
    }

    /// <summary>
    /// CR 100.2a and 903.5b exempt basic lands. A card that states its own limit modifies the
    /// format default for its English name (CR 101.1, 113.6n).
    /// </summary>
    private static int CopyLimit(CardDefinition card, int defaultLimit)
    {
        if (card.IsBasicLand)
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
                _ => defaultLimit,
            };
        }
        return defaultLimit;
    }

    [GeneratedRegex(@"A deck can have (?:(?<any>any number of)|up to (?<count>\w+)) cards named (?<name>[^.\r\n]+)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CopyPermission();
}

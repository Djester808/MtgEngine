using System.Globalization;
using System.Text.RegularExpressions;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// What one commander's "A deck with this commander ..." sentence changes in deck construction
/// (CR 101.1, 113.6n), read from the front face. No card is named here, so a new card with a known
/// wording works by itself. A sentence that is not understood word for word is reported as unread.
/// </summary>
internal sealed partial class DeckBuildingText
{
    private readonly List<CardKind> _anyIdentity = [];
    private readonly List<CardKind> _chosenColor = [];
    private bool _basicLands, _allLands;

    /// <summary>The sentences as printed, without the ability word and reminder text.</summary>
    public string Text { get; private init; } = string.Empty;

    /// <summary>False when any part was not understood. Nothing may be judged by the rest then.</summary>
    public bool IsRead { get; private set; } = true;

    public bool NoMaximumSize { get; private set; }

    public bool ChoosesColor => _chosenColor.Count > 0;

    /// <summary>Null when the card changes nothing about deck construction.</summary>
    public static DeckBuildingText? Read(CardDefinition commander)
    {
        var line = AbilityLine().Match(CardParser.FrontText(commander));
        if (!line.Success)
            return null;
        var read = new DeckBuildingText { Text = Reminder().Replace(line.Groups["text"].Value, string.Empty).Trim() };
        foreach (var sentence in read.Text.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            read.IsRead &= read.Understand(sentence);
        // Half a sentence allows nothing: the part that was not understood may take it back.
        return read.IsRead ? read : new DeckBuildingText { Text = read.Text, IsRead = false };
    }

    private bool Understand(string sentence)
    {
        if (NoMaximum().IsMatch(sentence))
            return NoMaximumSize = true;

        var rest = CanHave().Replace(sentence, string.Empty);
        var lands = Lands().Match(rest);
        if (lands.Success)
        {
            _basicLands = true;
            _allLands |= !lands.Groups["basic"].Success;
            rest = rest[..lands.Index];
            if (rest.Length == 0)
                return true;
        }
        if (AnyIdentity().Match(rest) is { Success: true } any)
            return AddKinds(_anyIdentity, any);
        return ChosenColor().Match(rest) is { Success: true } chosen && AddKinds(_chosenColor, chosen);
    }

    /// <summary>"artifact creature and Equipment": each part is a card with all of its words.</summary>
    private static bool AddKinds(List<CardKind> kinds, Match match)
    {
        var minimum = match.Groups["mana"] is { Success: true } mana ? int.Parse(mana.Value, CultureInfo.InvariantCulture) : 0;
        foreach (var part in match.Groups["kinds"].Value.Split(" and "))
        {
            var types = CardType.None;
            var subtypes = new List<string>();
            foreach (var word in part.Split(' '))
            {
                if (CardWords.TryGetValue(word, out var type))
                    types |= type;
                else if (word.Length > 0 && char.IsUpper(word[0]))
                    subtypes.Add(word);
                else
                    return false;
            }
            kinds.Add(new CardKind(types, subtypes, minimum));
        }
        return true;
    }

    /// <summary>The commander lets this card in whatever its colours are.</summary>
    public bool LetsIn(CardDefinition card) =>
        _allLands && card.IsLand || _basicLands && card.IsBasicLand || _anyIdentity.Any(kind => kind.Matches(card));

    /// <summary>The commander lets this card in if its extra colour is the one chosen for the deck.</summary>
    public bool LetsInChosenColor(CardDefinition card) => _chosenColor.Any(kind => kind.Matches(card));

    private sealed record CardKind(CardType Types, List<string> Subtypes, int MinimumManaValue)
    {
        public bool Matches(CardDefinition card) =>
            (card.CardTypes & Types) == Types && card.Cmc >= MinimumManaValue
            && Subtypes.All(type => card.Subtypes.Contains(type) || CreatureTypes.Value.Contains(type) && IsEveryCreatureType(card));
    }

    // CR 702.73a: changeling works everywhere, even outside the game. Mistform Ultimus says the same in words.
    private static bool IsEveryCreatureType(CardDefinition card) => EveryCreatureType().IsMatch(CardParser.FrontText(card));

    private static readonly Dictionary<string, CardType> CardWords = new(StringComparer.Ordinal)
    {
        ["artifact"] = CardType.Artifact,
        ["creature"] = CardType.Creature,
        ["enchantment"] = CardType.Enchantment,
        ["instant"] = CardType.Instant,
        ["planeswalker"] = CardType.Planeswalker,
        ["sorcery"] = CardType.Sorcery,
    };

    // CR 205.3m lists every creature type, so a changeling is an Angel and no Aura. Read from the
    // rulebook the app ships, so a new release brings its new types along.
    private static readonly Lazy<HashSet<string>> CreatureTypes = new(() =>
    {
        var rule = File.ReadLines(Path.Combine(AppContext.BaseDirectory, ComprehensiveRules.FolderName, ComprehensiveRules.FileName))
            .First(line => line.StartsWith("205.3m ", StringComparison.Ordinal));
        return [.. CreatureTypeWord().Matches(rule).Select(match => match.Value)];
    });

    [GeneratedRegex(@"[A-Z][\w’'-]*(?=,|\.$)", RegexOptions.CultureInvariant)]
    private static partial Regex CreatureTypeWord();

    [GeneratedRegex(@"^(?:Rulebreaker\s*[—–-]\s*(?<text>.+)|(?<text>.*\bA deck with this commander\b.*))$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AbilityLine();

    [GeneratedRegex(@"\s*\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Reminder();

    [GeneratedRegex(@"^A deck with this commander has no maximum deck size$", RegexOptions.CultureInvariant)]
    private static partial Regex NoMaximum();

    [GeneratedRegex(@"^(?:A deck with this commander|Your deck) can (?:also )?(?:have|include|contain) ", RegexOptions.CultureInvariant)]
    private static partial Regex CanHave();

    [GeneratedRegex(@"(?:^|,? and (?:(?:your deck |it )?can (?:also )?(?:have|include|contain) )?)any (?<basic>basic )?land cards$", RegexOptions.CultureInvariant)]
    private static partial Regex Lands();

    [GeneratedRegex(@"^(?<kinds>.+?) cards(?: with mana value (?<mana>\d{1,3}) or greater)? of any color identity$", RegexOptions.CultureInvariant)]
    private static partial Regex AnyIdentity();

    // Tolabow as printed, then as updated: one colour for the whole deck, outside the commander's own.
    [GeneratedRegex(@"^(?:(?<kinds>.+?) cards of one additional color not in this commander['’]s color identity|(?:[^,]*\bcommander, )?[Tt]he color identity of (?<kinds>.+?) cards in your deck can include one (?:additional )?color\b(?:(?! and ).)*)$", RegexOptions.CultureInvariant)]
    private static partial Regex ChosenColor();

    [GeneratedRegex(@"^(?:[\w ]+, )*Changeling\b|is every creature type \(even if this card isn['’]t on the battlefield\)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryCreatureType();
}

/// <summary>
/// The exceptions to colour identity and deck size that a deck's commanders state, with the colour
/// the owner chose. Every place that asks whether a card fits the commander uses this one answer.
/// </summary>
public sealed class CommanderExceptions
{
    private readonly ManaColor? _color;

    private CommanderExceptions(DeckBuildingText[] rules, HashSet<ManaColor> identity, ManaColor? color)
    {
        Rules = rules;
        Identity = identity;
        // The choice is a colour the commander does not have, so one it has is no choice.
        _color = color is { } chosen && !identity.Contains(chosen) ? chosen : null;
    }

    internal IReadOnlyList<DeckBuildingText> Rules { get; }

    /// <summary>The commanders' combined colour identity (CR 702.124c), without colourless.</summary>
    internal IReadOnlySet<ManaColor> Identity { get; }

    internal bool AllRead => Rules.All(rule => rule.IsRead);

    internal bool NoMaximumSize => Rules.Any(rule => rule.NoMaximumSize);

    /// <summary>The sentence asks for a colour and the deck has none that counts.</summary>
    internal bool ColorMissing(DeckBuildingText rule) => rule.ChoosesColor && _color is null;

    public static CommanderExceptions For(IEnumerable<CardDefinition> commanders, string? chosenColor = null)
    {
        var all = commanders.ToArray();
        return new(
            [.. all.Select(DeckBuildingText.Read).OfType<DeckBuildingText>()],
            [.. all.SelectMany(card => card.ColorIdentity).Where(color => color != ManaColor.Colorless)],
            chosenColor switch
            {
                "W" => ManaColor.White,
                "U" => ManaColor.Blue,
                "B" => ManaColor.Black,
                "R" => ManaColor.Red,
                "G" => ManaColor.Green,
                _ => null,
            });
    }

    /// <summary>The colours that still keep the card out, from those outside the identity.</summary>
    internal ManaColor[] StillOutside(CardDefinition card, ManaColor[] outside)
    {
        if (outside.Length == 0 || Rules.Any(rule => rule.LetsIn(card)))
            return [];
        return Rules.Any(rule => rule.LetsInChosenColor(card))
            ? [.. outside.Where(color => color != _color)]
            : outside;
    }

    /// <summary>One colour keeps the card out, and no colour was chosen yet that could let it in.</summary>
    internal bool WaitsForColor(CardDefinition card, ManaColor[] stillOutside) =>
        stillOutside.Length == 1 && Rules.Any(rule => ColorMissing(rule) && rule.LetsInChosenColor(card));

    /// <summary>The card's colour identity fits the commanders, by their colours or by their text.</summary>
    internal bool Allows(CardDefinition card) => StillOutside(card, OutsideIdentity(card)).Length == 0;

    private ManaColor[] OutsideIdentity(CardDefinition card) =>
        [.. card.ColorIdentity.Where(color => color != ManaColor.Colorless && !Identity.Contains(color))];

    /// <summary>The sentences for a prompt that states the colour identity, or nothing.</summary>
    internal string Describe()
    {
        if (Rules.Count == 0)
            return string.Empty;
        var chosen = _color is { } color && Rules.Any(rule => rule.ChoosesColor) ? $" The chosen color is {color}." : string.Empty;
        return $" (the commander changes this rule: \"{string.Join(" ", Rules.Select(rule => rule.Text))}\"{chosen})";
    }
}

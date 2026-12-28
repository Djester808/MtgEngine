using System.Globalization;
using System.Runtime.CompilerServices;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>One index per owner-checked read snapshot. A new revision or catalog gets a new
/// snapshot. Expiring the snapshot also releases the index, without storing typed prefixes.</summary>
internal sealed class CollectionFilterIndex
{
    private static readonly ConditionalWeakTable<CollectionDetailDto, CollectionFilterIndex> Indexes = new();

    /// <summary>A null <paramref name="lookup"/> names each set by its code.</summary>
    public static CollectionFilterIndex For(CollectionDetailDto snapshot, ICardLookup? lookup, CancellationToken ct) =>
        Indexes.GetValue(snapshot, collection => new CollectionFilterIndex(collection, lookup, ct));

    private const int MaxMatches = 8;
    private const string HighMana = "7+";

    // The panel starts in Includes mode. Use the page predicates, including C and M.
    private static readonly (string Pip, Func<ManaColorDto[], bool> Matches)[] Pips =
        new[] { "W", "U", "B", "R", "G", "C", "M" }
            .Select(pip => (pip, ColorFilter.ForPage(new() { Colors = [pip], ColorMode = "includes" }))).ToArray();

    private readonly CollectionFilterChoices _choices;
    private readonly HashSet<Guid> _locations = [];
    private readonly string[] _tags;
    private readonly bool _uniformTag;

    private CollectionFilterIndex(CollectionDetailDto collection, ICardLookup? lookup, CancellationToken ct)
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var colors = new HashSet<string>(StringComparer.Ordinal);
        var mana = new SortedSet<string>(StringComparer.Ordinal);
        var rarities = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var finishes = new HashSet<string>(StringComparer.Ordinal);
        var conditions = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var languages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var sets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasNoLocation = false, duplicates = false;
        // A singleton list proves agreement only if no owned row or finish lacked a value.
        bool missingType = false, missingColor = false, missingMana = false, missingRarity = false;
        bool missingSet = false, missingLanguage = false, missingCondition = false, missingTag = false;
        foreach (var row in collection.Cards)
        {
            ct.ThrowIfCancellationRequested();
            if (CollectionReadService.Copies(row) <= 0)
                continue;
            var card = row.CardDetails;
            var cardTypes = Types(card);
            missingType |= cardTypes.Length == 0;
            foreach (var type in cardTypes)
                types.Add(type.ToString());
            var identity = Identity(card);
            // Only a known empty identity means colorless. A literal C is an unmapped catalog pip.
            missingColor |= card is null || identity is [ManaColorDto.C];
            foreach (var (pip, matches) in Pips)
                if (!colors.Contains(pip) && matches(identity))
                    colors.Add(pip);
            if (card is not null)
                mana.Add(ManaBucket(card));
            else
                missingMana = true;
            if (Value(card?.Rarity) is { } rarity)
                rarities.Add(rarity);
            else
                missingRarity = true;
            if (Value(card?.SetCode) is { } code)
                sets.Add(code.ToLowerInvariant());
            else
                missingSet = true;
            if (Value(row.Language) is { } language)
                languages.Add(language);
            else
                missingLanguage = true;
            if (row.StorageLocationId is { } id)
                _locations.Add(id);
            else
                hasNoLocation = true;
            duplicates |= IsDuplicate(row);
            foreach (var finish in CollectionFinishData.Finishes)
            {
                var (quantity, condition, finishTags) = Finish(row, finish);
                if (quantity <= 0)
                    continue;
                finishes.Add(finish);
                if (condition is not null)
                    conditions.Add(condition);
                else
                    missingCondition = true;
                missingTag |= finishTags.Length == 0;
                tags.UnionWith(finishTags);
            }
        }
        ct.ThrowIfCancellationRequested();
        // Tag suggestions and visible locations also depend on the request (see Match).
        _uniformTag = tags.Count == 1 && !missingTag;
        List<string> uniform = [];
        if (types.Count == 1 && !missingType)
            uniform.Add("types");
        if (colors.Count == 1 && !missingColor)
            uniform.Add("colors");
        if (mana.Count == 1 && !missingMana)
            uniform.Add("cmc");
        if (rarities.Count == 1 && !missingRarity)
            uniform.Add("rarities");
        if (finishes.Count == 1)
            uniform.Add("finish");
        if (conditions.Count == 1 && !missingCondition)
            uniform.Add("condition");
        if (languages.Count == 1 && !missingLanguage)
            uniform.Add("language");
        if (sets.Count == 1 && !missingSet)
            uniform.Add("set");

        _choices = new([.. types], [], [.. Pips.Select(p => p.Pip).Where(colors.Contains)], [.. mana],
            [.. rarities], [.. CollectionFinishData.Finishes.Where(finishes.Contains)], [.. conditions],
            [.. languages], SetChoices(sets, lookup), [], hasNoLocation, duplicates)
        { Uniform = [.. uniform] };
        _tags = tags.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static CollectionSetChoice[] SetChoices(IEnumerable<string> codes, ICardLookup? lookup) =>
        codes.Select(code =>
        {
            var (name, date) = lookup?.GetLocalSet(code) ?? default;
            return (Code: code, Name: Value(name) ?? code.ToUpperInvariant(), Date: date);
        }).OrderByDescending(s => s.Date)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Code, StringComparer.Ordinal)
            .Select(s => new CollectionSetChoice(s.Code, s.Name)).ToArray();

    public CollectionFilterChoices Match(string? prefix, IReadOnlyDictionary<Guid, string>? names = null)
    {
        prefix ??= string.Empty;
        // An exact tag sorts before all its longer matches. Otherwise start at its insertion point.
        var position = Array.BinarySearch(_tags, prefix, StringComparer.OrdinalIgnoreCase);
        // mutation-gate equivalent `position <= 0`: only 0 differs, and Skip(~0) and Skip(0) both start at the first tag.
        var matches = _tags.Skip(position < 0 ? ~position : position)
            .TakeWhile(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(MaxMatches).ToArray();
        var locations = names?.Where(pair => _locations.Contains(pair.Key))
            .OrderBy(pair => pair.Value, StorageLocationNames.Comparer)
            .Select(pair => new StorageLocationDto(pair.Key, pair.Value)).ToArray() ?? [];
        var uniform = _choices.Uniform;
        if (_uniformTag && matches.Length == 1)
            uniform = [.. uniform, "tags"];
        if (!_choices.HasNoLocation && _locations.Count == 1 && locations.Length == 1)
            uniform = [.. uniform, "location"];
        return _choices with { Tags = matches, Location = locations, Uniform = uniform };
    }

    private static bool IsDuplicate(CollectionCardDto row) => CollectionReadService.Copies(row) >= 2;

    private static string? Value(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static CardTypeDto[] Types(CardDto? card) => card?.CardTypes ?? [];

    private static ManaColorDto[] Identity(CardDto? card) => card?.ColorIdentity ?? [];

    private static string ManaBucket(CardDto card) =>
        card.ManaValue >= 7 ? HighMana : card.ManaValue.ToString(CultureInfo.InvariantCulture);

    private static (int Quantity, string? Condition, string[] Tags) Finish(CollectionCardDto row, string finish)
    {
        row.FinishData.TryGetValue(finish, out var data);
        return (CollectionReadService.Quantity(row, finish), Value(data is null ? row.Condition : data.Condition), data?.Tags ?? row.Tags);
    }

    internal static bool Matches(CollectionCardDto row, CollectionPageQuery q, OwnedNameMatcher matcher, Func<ManaColorDto[], bool> matchesColor)
    {
        var card = row.CardDetails;
        if (!matcher.Matches(card?.Name ?? "", row.OracleId))
            return false;
        if (!string.IsNullOrEmpty(q.Language) && !Equal(q.Language, Value(row.Language)))
            return false;
        if (q.DuplicatesOnly && !IsDuplicate(row))
            return false;
        if (!string.IsNullOrEmpty(q.Set) && !Equal(q.Set, Value(card?.SetCode)))
            return false;
        if (q.Location is { } location && (location == CollectionPageQuery.NoLocation
                ? row.StorageLocationId is not null
                : !(Guid.TryParse(location, out var wanted) && row.StorageLocationId == wanted)))
            return false;
        if (q.Types.Length > 0 && !Types(card).Any(t => q.Types.Contains(t.ToString(), StringComparer.OrdinalIgnoreCase)))
            return false;
        if (q.Rarities.Length > 0 && !q.Rarities.Contains(Value(card?.Rarity) ?? "", StringComparer.OrdinalIgnoreCase))
            return false;
        if (!matchesColor(Identity(card)))
            return false;
        if (!string.IsNullOrEmpty(q.Cmc) && !ManaValueMatches(card, q.Cmc))
            return false;
        return MatchingCopies(row, q) > 0;
    }

    /// <summary>A card with no details has no known mana value: the curve counts it as Unknown, so no value matches it.</summary>
    private static bool ManaValueMatches(CardDto? card, string wanted) => card is not null && wanted switch
    {
        "6+" => card.ManaValue >= 6,
        HighMana => ManaBucket(card) == wanted,
        _ => int.TryParse(wanted, out var exact) && card.ManaValue == exact,
    };

    /// <summary>The row's copies in the finishes that pass the finish, condition and tag filters together.</summary>
    internal static int MatchingCopies(CollectionCardDto row, CollectionPageQuery q)
    {
        var copies = 0;
        foreach (var finish in CollectionFinishData.Finishes)
        {
            if (!string.IsNullOrEmpty(q.Finish) && !Equal(finish, q.Finish))
                continue;
            var (quantity, condition, tags) = Finish(row, finish);
            if ((string.IsNullOrEmpty(q.Condition) || Equal(q.Condition, condition))
                && (string.IsNullOrEmpty(q.Tag) || tags.Contains(q.Tag, StringComparer.OrdinalIgnoreCase)))
                copies += quantity;
        }
        return copies;
    }

    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

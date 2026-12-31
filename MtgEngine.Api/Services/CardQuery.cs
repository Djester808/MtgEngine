using System.Globalization;
using System.Numerics;
using System.Text;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// The search query language: parses a raw query string into filters, and tests cards
/// against them.
/// </summary>
/// <remarks>
/// Understands a subset of Scryfall's syntax -- <c>name:"..."</c>, <c>o:</c>, <c>t:</c>,
/// <c>s:</c>, <c>r:</c>, <c>c:</c>, <c>f:</c> or <c>format:</c>
/// and <c>cmc</c> comparisons. A leading minus excludes matches. Unsupported comparisons
/// on known fields are ignored unless negated. Remaining free text
/// is a name filter.
/// <para>
/// Lives apart from <see cref="BulkDataService"/> because none of it needs the card index:
/// every method here is a pure function of its arguments. That makes the query language
/// testable on its own, where previously exercising a matching rule meant standing up bulk
/// data and network I/O first.
/// </para>
/// </remarks>
internal static class CardQuery
{
    /// <summary>
    /// The singular forms a query might be the plural of, including the query itself.
    /// </summary>
    /// <remarks>
    /// Players type "wolves", not "Wolf". English is irregular enough that guessing one
    /// singular goes wrong ("faeries" is not "faery"), so every plausible form is offered
    /// and the caller keeps whichever is a real creature type.
    /// </remarks>
    internal static string[] SingularCandidates(string word)
    {
        var w = word.Trim();
        if (w.Length < 3)
            return [w];

        var forms = new List<string>(5) { w };

        if (w.EndsWith("ves", StringComparison.OrdinalIgnoreCase))
            forms.Add(w[..^3] + "f");           // wolves -> wolf, dwarves -> dwarf
        if (w.EndsWith("ies", StringComparison.OrdinalIgnoreCase))
            forms.Add(w[..^3] + "y");           // allies -> ally
        if (w.EndsWith("es", StringComparison.OrdinalIgnoreCase))
            forms.Add(w[..^2]);                 // foxes -> fox
        if (w.EndsWith('s'))
            forms.Add(w[..^1]);                 // goblins -> goblin, faeries -> faerie

        return [.. forms.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static readonly string[] FormatTokens = ["f:", "format:"];

    /// <summary>The token prefixes the query language actually understands.</summary>
    private static readonly string[] QueryTokens = ["name:", "o:", "t:", "s:", "r:", "c:", .. FormatTokens];

    internal static string FoldQuotes(string text) =>
        text.Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"').Replace('«', '"').Replace('»', '"');

    // Phones type ’ for an apostrophe. Only o: and t: values read the two alike.
    private static string FoldApostrophes(string text) => text.Replace('’', '\'').Replace('‘', '\'');

    // Only a literal containing a quote needs a second spelling of the stored text.
    internal static string LiteralText(string text, string filter) => filter.Contains('"') ? FoldQuotes(text) : text;

    // All readers must see the same delimiters. In regex mode only change filter
    // delimiters: a bare pattern or the contents of name:"..." belong to the engine.
    internal static string PrepareQuery(string query, bool useRegex = false)
    {
        var folded = FoldQuotes(query);
        // A pattern may open with "-(" in a set of characters, which reads like a filter below.
        if (folded == query || (useRegex && IsRawPattern(query)))
            return query;

        var result = query.ToCharArray();
        for (var i = 0; i < query.Length; i++)
        {
            if (query[i] == '"')
            {
                // A literal curly mark inside o:"..." must not end the phrase.
                i = QuoteEnd(query, i);
                continue;
            }
            if (folded[i] == query[i])
                continue;
            if (!useRegex)
            {
                result[i] = '"';
                continue;
            }
            // In a mixed search the free words are a pattern too. Only fold a
            // mark in a filter word, skipping over the pattern in name:«...».
            var start = i;
            while (start > 0 && !char.IsWhiteSpace(query[start - 1]))
                start--;
            if (!IsFilter(query[start..i]))
                continue;
            result[i] = '"';
            if (query[i - 1] is ':')
            {
                i = QuoteEnd(folded, i);
                result[i] = '"';
            }
        }
        return new string(result);
    }

    /// <summary>
    /// The index of <paramref name="token"/> at a word boundary (start of query,
    /// whitespace, or an opening bracket) outside quoted values, or -1. A loose
    /// <c>IndexOf</c> made "foo:bar" match "o:" mid-word, which turned unrecognised
    /// queries into accidental oracle-text searches — or, before the name-filter fix,
    /// into a match of the entire corpus.
    /// </summary>
    /// <remarks>
    /// The bracket cases are not cosmetic. Add Cards and Home send text searches as
    /// <c>(name:"x" or o:"x")</c>; with only whitespace counting as a boundary the
    /// leading <c>name:</c> was invisible, so the name filter silently dropped out and
    /// the search degraded to oracle text alone. That looked like it worked — most
    /// creatures name themselves in their own rules text — but any card that doesn't
    /// (Llanowar Elves, whose text is just "{T}: Add {G}") could not be found at all.
    /// </remarks>
    private static int IndexOfToken(string q, string token, int startIndex = 0)
    {
        for (var i = startIndex; i < q.Length; i++)
        {
            if (q[i] == '"')
                i = QuoteEnd(q, i);
            else if ((i == 0 || char.IsWhiteSpace(q[i - 1]) || q[i - 1] is '(' or '[')
                && q.AsSpan(i).StartsWith(token, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // The client wraps the text without escaping quotes inside it. Use the clause
    // boundaries for those two values. Elsewhere an unmatched quote is literal.
    private static int QuoteEnd(string q, int start)
    {
        const string prefix = "(name:\"";
        const string separator = "\" or o:\"";
        if (q.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var split = q.IndexOf(separator, prefix.Length, StringComparison.OrdinalIgnoreCase);
            if (split >= 0)
            {
                if (start == prefix.Length - 1)
                    return split;
                if (start == split + separator.Length - 1)
                {
                    var close = q.IndexOf("\")", start + 1, StringComparison.Ordinal);
                    if (close >= 0)
                        return close;
                }
            }
        }
        // The cover picker sends name:"text" alone. A quote inside belongs to the text.
        const string alone = "name:\"";
        if (start == alone.Length - 1 && q.StartsWith(alone, StringComparison.OrdinalIgnoreCase))
        {
            for (var close = q.IndexOf('"', start + 1); close >= 0; close = q.IndexOf('"', close + 1))
            {
                if (close + 1 == q.Length || char.IsWhiteSpace(q[close + 1]))
                    return close;
            }
            return start;
        }
        var end = q.IndexOf('"', start + 1);
        if (end < 0)
            return start;
        // A type word's quote closes at the next one, so t:"vehicle", still names a type.
        if (end + 1 == q.Length || char.IsWhiteSpace(q[end + 1]) || q[end + 1] is ')' or ']' || OpensTypeWord(q, start))
            return end;
        // A second opening quote (e.g. t:"creature") cannot close a stray one.
        // The cover picker can also send a literal leading quote in name:""light".
        return end == start + 1 ? Math.Max(start, q.IndexOf('"', end + 1)) : start;
    }

    private static bool OpensTypeWord(string q, int quote)
    {
        var start = quote - 2;
        if (start < 0 || !q.AsSpan(start, 2).Equals("t:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (start > 0 && q[start - 1] == '-')
            start--;
        return start == 0 || char.IsWhiteSpace(q[start - 1]) || q[start - 1] is '(' or '[';
    }

    /// <summary>
    /// Recognize filter-shaped words even when the operator is unsupported. A bare
    /// "cmcguffin" or an unknown "foo:bar" is still a name.
    /// </summary>
    private static bool IsFilter(string word)
    {
        var token = word.TrimStart('(', '[');
        if (token is ['-', '(' or '[', ..])
            return true;
        var negative = token.StartsWith('-');
        if (negative)
            token = token[1..];
        if (QueryTokens.Any(t => token.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
            return true;

        var op = negative ? token.AsSpan().IndexOfAny("<>=:") : token.AsSpan().IndexOfAny('<', '>', '=');
        if (op <= 0)
            return false;
        var field = token[..op].ToLowerInvariant();
        return field is "cmc" or "mv" or "pow" or "tou" or "loy" or "usd" or "eur" or "year"
            or "t" or "r" or "c" or "o" or "s" or "f" or "format" or "name"
            || (negative && field is "id" or "identity");
    }

    private static string Unquote(string text) =>
        text.Length > 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1] : text;

    // Removing a filter can leave one side of its group on the name. Preserve
    // paired brackets in the name itself, as in "Erase (Not the Urza's Legacy One)".
    private static string TrimGrouping(string name, char open, char close, bool useRegex)
    {
        var balance = name.AsSpan().Count(open) - name.AsSpan().Count(close);
        while (balance > 0 && name.StartsWith(open))
        {
            name = name[1..];
            balance--;
        }
        while (balance < 0 && name.EndsWith(close))
        {
            name = name[..^1];
            balance++;
        }
        if (!useRegex && name.StartsWith(open) && name.EndsWith(close))
            return name[1..^1].Trim();
        return name;
    }

    /// <summary>
    /// A regex search with no filter in it. "-(" alone is not one: it can stand in a set
    /// of characters, as in <c>[-(]</c>.
    /// </summary>
    internal static bool IsRawPattern(string q) =>
        !QueryTokens.Any(t => IndexOfToken(q, t) >= 0) && ParseCmc(q).Op is null
        && !(q.Contains('-') && TypeTokens(q).Any(static word => word != "-(" && IsExclusion(word)));

    // A curly mark left inside "..." is part of the literal. Compare it as a straight one.
    internal static string? ParseName(string q, bool useRegex = false) =>
        ReadName(q, useRegex) is { } name ? useRegex ? name : FoldQuotes(name) : null;

    private static string? ReadName(string q, bool useRegex)
    {
        var explicitName = ReadText(q, "name:", allowWord: false);
        if (explicitName is not null)
            return explicitName;
        // In a raw regex, brackets, quotes and comparisons belong to the pattern.
        if (useRegex && IsRawPattern(q))
            return q.Trim();

        // Keep the free text alongside filters, whichever comes first. A quoted
        // filter value such as o:"draw a card" belongs entirely to that filter.
        var words = QueryWords(q).Where(w => useRegex || w.Trim('(', '[', ')', ']').Length > 0).ToArray();
        var filters = Array.ConvertAll(words, IsFilter);
        if (!filters.Contains(true))
            return Unquote(q.Trim());
        var text = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            if (filters[i])
                continue;
            var word = words[i];
            var left = i > 0 && filters[i - 1];
            var right = i + 1 < words.Length && filters[i + 1];
            if (left || right)
            {
                // "And They Shall Know No Fear" is still found by the rest of its name.
                if (word.Equals("and", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (word.Equals("or", StringComparison.OrdinalIgnoreCase))
                {
                    // Master applied only the structured filters in "goblin or t:creature".
                    // An OR between two filters must not discard a name outside their group.
                    if (left != right && i > 0 && i + 1 < words.Length)
                        return null;
                    continue;
                }
            }
            text.Add(word);
        }
        if (text.Count == 0)
            return null;
        var name = TrimGrouping(string.Join(' ', text), '(', ')', useRegex);
        name = TrimGrouping(name, '[', ']', useRegex);
        return !useRegex && name.AsSpan().Count('"') == 2 ? Unquote(name) : name;
    }

    private static IEnumerable<string> QueryWords(string q)
    {
        for (var start = 0; start < q.Length; start++)
        {
            if (char.IsWhiteSpace(q[start]))
                continue;
            var end = start;
            while (end < q.Length && !char.IsWhiteSpace(q[end]))
            {
                if (q[end] == '"')
                    end = QuoteEnd(q, end);
                end++;
            }
            yield return q[start..end];
            start = end;
        }
    }

    /// <summary>
    /// Refuses a filter written against what stands before it, as in <c>c:r,t:goblin</c>.
    /// The readers do not all see such a filter, so it would be lost without a word.
    /// </summary>
    internal static void RefuseGluedFilters(string q)
    {
        for (var i = 0; i < q.Length; i++)
        {
            if (q[i] == '"')
                i = QuoteEnd(q, i);
            else if (IsGlued(q, i))
                throw new InvalidRequestException("Put a space before each filter.");
        }
    }

    private static readonly string[] CmcTokens = ["cmc=", "cmc<=", "cmc>="];

    // Whether a filter starts here, its minus aside, straight after punctuation.
    private static bool IsGlued(string q, int start)
    {
        var rest = q.AsSpan(start);
        var type = rest.StartsWith("t:", StringComparison.OrdinalIgnoreCase);
        if (!StartsWithAny(rest, QueryTokens) && !StartsWithAny(rest, CmcTokens))
            return false;

        var minus = start > 0 && q[start - 1] == '-';
        var before = (minus ? start - 1 : start) - 1;
        if (before < 0 || char.IsWhiteSpace(q[before]) || q[before] is '(' or '[')
            return false;
        // A closing bracket ends a word for type words and for every exclusion.
        if (q[before] is ')' or ']')
            return !type && !minus;
        // The s: in "Urza's:" and the t: in "don’t:" belong to the word.
        if (!minus && before > 0 && q[before] is '\'' or '’' && char.IsLetter(q[before - 1]) && EndsWord(rest))
            return false;
        // "Cost:" is a word that ends like a filter. With a minus between, it is not one.
        return minus || !char.IsLetterOrDigit(q[before]);

        static bool StartsWithAny(ReadOnlySpan<char> text, string[] tokens)
        {
            foreach (var token in tokens)
                if (text.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        // Nothing after the colon, so no filter value is lost.
        static bool EndsWord(ReadOnlySpan<char> text)
        {
            var end = text.IndexOfAny(":<>=");
            return text[end] == ':' && (end + 1 == text.Length || char.IsWhiteSpace(text[end + 1]));
        }
    }

    internal static DeckLegality[] ParseFormats(string q)
    {
        var formats = new List<DeckLegality>();
        foreach (var word in QueryWords(q))
        {
            var token = word.TrimStart('(', '[').TrimEnd(')', ']', ',', ';', '.');
            var prefix = Array.Find(FormatTokens, p => token.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (prefix is null)
                continue;
            var pool = DeckLegality.ForSearchFormat(Unquote(token[prefix.Length..]).ToLowerInvariant());
            if (pool is not null)
                formats.Add(pool);
        }
        return [.. formats];
    }

    internal static bool MatchesFormats(CardDefinition card, DeckLegality[] formats)
    {
        foreach (var pool in formats)
            if (pool.InCardPool(card))
                return true;
        return formats.Length == 0;
    }

    /// <summary>
    /// <c>name:"x"</c> beside <c>o:"x"</c> is the clients' "either" search. A bare word
    /// beside <c>o:</c> is not: there <c>o:</c> is a filter and narrows like any other.
    /// </summary>
    internal static bool EitherText(string q) => IndexOfToken(q, "name:") >= 0;

    /// <summary>Joins the two text filters; null means that filter was not asked for.</summary>
    internal static bool MatchesText(bool? named, bool? ruled, bool either) =>
        named is null ? ruled ?? true
        : ruled is null ? named.Value
        : either ? named.Value || ruled.Value
        : named.Value && ruled.Value;

    internal static string? ParseOracleText(string q) =>
        ReadText(q, "o:", allowWord: true) is { } text ? FoldApostrophes(FoldQuotes(text)) : null;

    // Null means absent. An empty value is a requested filter that cannot match.
    private static string? ReadText(string q, string token, bool allowWord)
    {
        var idx = IndexOfToken(q, token);
        if (idx < 0)
            return null;
        var start = idx + token.Length;
        var value = ReadTextValue(q, start, allowWord);
        // In o:draw" the lone closing quote is a stray. After a sign, as in o:card."
        // it ends a quoted ability; quoted values keep theirs too.
        return value is [.., var last, '"'] && char.IsLetterOrDigit(last)
            && q[start] != '"' && value.IndexOf('"') == value.Length - 1 ? value[..^1] : value;
    }

    private static string ReadTextValue(string q, int start, bool allowWord)
    {
        if (start < q.Length && q[start] == '"')
        {
            var close = QuoteEnd(q, start);
            return close > start ? q[(start + 1)..close] : "";
        }
        if (!allowWord)
            return "";
        var end = start;
        while (end < q.Length && !char.IsWhiteSpace(q[end]))
            end++;
        return q[start..end].TrimEnd(')', ']');
    }

    internal static bool MatchesOracleText(CardDefinition d, string filter, bool matchCase)
    {
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var text = LiteralText(d.OracleText, filter);
        if (filter.Contains('\''))
            text = FoldApostrophes(text);
        return filter.Length > 0 && text.Contains(filter, comparison);
    }

    // Quoted values end at the closing quote. Unquoted values keep the
    // vocabulary of the field (e.g. digits for cmc, letters for colors).
    private static string ReadValue(string q, int start, Func<char, bool> accepts)
    {
        var quoted = start < q.Length && q[start] == '"';
        if (quoted)
            start++;
        var end = start;
        while (end < q.Length && accepts(q[end]))
            end++;
        if (quoted && (end == q.Length || q[end] != '"'))
            return "";
        return q[start..end];
    }

    // A branch requires all its words and one alternative from each nested group.
    // Ordinary queries need only a mask and short lists, with no per-card allocations.
    internal sealed class TypeFilter
    {
        internal CardType Flags { get; private set; }
        internal HashSet<string> Supertypes { get; } = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _subtypes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<AnyOf> _groups = [];
        internal bool OnlyFlags => Supertypes.Count == 0 && _subtypes.Count == 0 && _groups.Count == 0;
        internal bool Empty => Flags == CardType.None && OnlyFlags;
        internal bool NamesSubtype => _subtypes.Count > 0 || _groups.Exists(group => group.NamesSubtype);
        internal bool HasExclusion => _groups.Exists(group => group.HasExclusion);

        // One card type, supertype or subtype and nothing else.
        private bool OneWord => _groups.Count == 0
            && (Flags == CardType.None
                ? Supertypes.Count + _subtypes.Count == 1
                : BitOperations.IsPow2((int)Flags) && Supertypes.Count + _subtypes.Count == 0);

        internal void AddGroup(TypeFilter[] group, bool negate = false)
        {
            // Only positive single branches can be flattened into the enclosing AND.
            if (group.Length == 1 && !negate)
            {
                var child = group[0];
                Flags |= child.Flags;
                Supertypes.UnionWith(child.Supertypes);
                _subtypes.UnionWith(child._subtypes);
                _groups.AddRange(child._groups);
            }
            else if (group.Length > 0)
                _groups.Add(new AnyOf(group, negate));
        }

        internal void Add(string token)
        {
            var type = token switch
            {
                "creature" => CardType.Creature,
                "instant" => CardType.Instant,
                "sorcery" => CardType.Sorcery,
                "enchantment" => CardType.Enchantment,
                "artifact" => CardType.Artifact,
                "land" => CardType.Land,
                "planeswalker" => CardType.Planeswalker,
                "token" => CardType.Token,
                "battle" => CardType.Battle,
                "kindred" or "tribal" => CardType.Tribal,
                "other" => CardType.Other,
                _ => CardType.None
            };
            if (type != CardType.None)
                Flags |= type;
            else if (token is "legendary" or "basic" or "snow" or "world")
                Supertypes.Add(token);
            else if (token.Length > 0)
                _subtypes.Add(token);
        }

        internal bool MatchesFlags(CardDefinition card) => ((card.SearchTypes?.Flags ?? card.CardTypes) & Flags) == Flags;

        internal bool Matches(CardDefinition card)
        {
            if (Flags != CardType.None && !MatchesFlags(card))
                return false;
            var search = card.SearchTypes;
            foreach (var word in Supertypes)
                if (!Contains(search?.Supertypes ?? card.Supertypes, word))
                    return false;
            foreach (var word in _subtypes)
                if (!Contains(search?.Subtypes ?? card.Subtypes, word))
                    return false;
            foreach (var group in _groups)
                if (group.Matches(card) == group.Negated)
                    return false;
            return true;
        }

        private static bool Contains(IReadOnlyList<string> words, string word)
        {
            for (var i = 0; i < words.Count; i++)
                if (word.Equals(FoldApostrophes(words[i]), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        // The single words of an OR group are collected, so a long list still reads each
        // of a card's words once. Only the other alternatives are tried one by one.
        private sealed class AnyOf
        {
            private readonly CardType _flags;
            private readonly HashSet<string> _supertypes = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _subtypes = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<TypeFilter> _others = [];

            internal bool Negated { get; }

            internal AnyOf(TypeFilter[] branches, bool negate)
            {
                Negated = negate;
                foreach (var branch in branches)
                {
                    if (!branch.OneWord)
                    {
                        _others.Add(branch);
                        continue;
                    }
                    _flags |= branch.Flags;
                    _supertypes.UnionWith(branch.Supertypes);
                    _subtypes.UnionWith(branch._subtypes);
                }
            }

            internal bool NamesSubtype => _subtypes.Count > 0 || _others.Exists(branch => branch.NamesSubtype);
            internal bool HasExclusion => Negated || _others.Exists(branch => branch.HasExclusion);

            internal bool Matches(CardDefinition card)
            {
                var search = card.SearchTypes;
                if (((search?.Flags ?? card.CardTypes) & _flags) != CardType.None
                    || Overlaps(_supertypes, search?.Supertypes ?? card.Supertypes)
                    || Overlaps(_subtypes, search?.Subtypes ?? card.Subtypes))
                    return true;
                foreach (var branch in _others)
                    if (branch.Matches(card))
                        return true;
                return false;
            }

            private static bool Overlaps(HashSet<string> wanted, IReadOnlyList<string> words)
            {
                for (var i = 0; i < words.Count; i++)
                    if (wanted.Contains(FoldApostrophes(words[i])))
                        return true;
                return false;
            }
        }
    }

    /// <summary>Apply the same grouped type words to the card and set searches.</summary>
    internal static IEnumerable<CardDefinition> WhereTypes(this IEnumerable<CardDefinition> cards, TypeFilter types)
    {
        if (types.Empty)
            return cards;
        return types.OnlyFlags ? cards.Where(types.MatchesFlags) : cards.Where(types.Matches);
    }

    internal static IEnumerable<CardDefinition> Without(this IEnumerable<CardDefinition> cards, Func<CardDefinition, bool>[] exclusions)
    {
        foreach (var matches in exclusions)
            cards = cards.Where(card => !matches(card));
        return cards;
    }

    // The words and brackets of a query. A space or a bracket ends a word anywhere
    // outside quotes, including the client's name/oracle pair. "-(" is a bracket
    // with a minus straight before it.
    private static IEnumerable<string> TypeTokens(string q)
    {
        var start = 0;
        for (var i = 0; i <= q.Length; i++)
        {
            if (i < q.Length && q[i] == '"')
            {
                i = QuoteEnd(q, i);
                continue;
            }
            var opens = i < q.Length && q[i] is '(' or '[';
            var closes = i < q.Length && q[i] is ')' or ']';
            if (i < q.Length && !opens && !closes && !char.IsWhiteSpace(q[i]))
                continue;

            var word = q[start..i];
            start = i + 1;
            var minus = opens && word == "-";
            // A single parenthesized word is a value, not a group of filters.
            // Keep "t:(goblin" unknown rather than losing the whole filter.
            if ((opens || closes) && (word.Equals("t:", StringComparison.OrdinalIgnoreCase)
                || word.Equals("-t:", StringComparison.OrdinalIgnoreCase)) && HasValue(q, i))
            {
                var end = i + 1;
                while (end < q.Length && (char.IsLetterOrDigit(q[end]) || q[end] == '-'))
                    end++;
                if (q[i] == '(' && end > i + 1 && end < q.Length && q[end] == ')'
                    && (end + 1 == q.Length || !char.IsLetterOrDigit(q[end + 1])))
                {
                    yield return word + q[(i + 1)..end];
                    i = end;
                    start = end + 1;
                    continue;
                }
                yield return word + "?";
            }
            else if (word.Length > 0 && !minus)
                yield return word;
            if (opens)
                yield return minus ? "-(" : "(";
            else if (closes)
                yield return ")";
        }

        static bool HasValue(string q, int start)
        {
            var end = start;
            while (end < q.Length && !char.IsWhiteSpace(q[end]))
                end++;
            return q.AsSpan(start, end - start).TrimEnd(")],;.").Length > 0;
        }
    }

    private static bool IsTypeWord(string word) =>
        word.StartsWith("t:", StringComparison.OrdinalIgnoreCase) || word.StartsWith("-t:", StringComparison.OrdinalIgnoreCase);

    private static bool IsExclusion(string word) => word.StartsWith('-') && IsFilter(word);

    internal const string UnsupportedMinus = "A minus is not supported here.";

    // Type exclusions bind inside the expression. All other exclusions narrow the
    // whole result. Collect them in the same walk so quotes and brackets agree.
    internal static TypeFilter ParseTypes(string q, List<string>? exclusions = null)
    {
        if (!TypeTokens(q).Any(static word => IsTypeWord(word) || IsExclusion(word)))
            return new TypeFilter();

        using var tokens = TypeTokens(q).GetEnumerator();
        var terms = 0;
        var branches = ReadGroup(0);
        if (branches.Length == 1)
            return branches[0];
        var root = new TypeFilter();
        root.AddGroup(branches);
        return root;

        TypeFilter[] ReadGroup(int depth, bool insideMinus = false)
        {
            if (depth > 32)
                throw new InvalidRequestException("Use at most 32 levels of brackets in a type search.");

            var alternatives = new List<TypeFilter>();
            var branch = new TypeFilter();
            var pendingOr = false;
            while (tokens.MoveNext())
            {
                var token = tokens.Current;
                if (token == ")")
                {
                    if (depth > 0)
                        break;
                    continue; // Nothing to close.
                }

                var group = token is "(" or "-(" ? ReadGroup(depth + 1, insideMinus || token == "-(") : null;
                if (group is not { Length: > 0 } && !IsTypeWord(token))
                {
                    // Other filters apply to the whole search, so they never cancel an "or"
                    // between two type words.
                    var word = token.TrimEnd(',', ';', '.');
                    var join = word.Equals("or", StringComparison.OrdinalIgnoreCase);
                    pendingOr |= join;
                    if (exclusions is null)
                        continue;
                    if (token == "-(" || (insideMinus && group is null && !join && word.Length > 0
                        && !word.Equals("and", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidRequestException(UnsupportedMinus);
                    if (IsExclusion(token))
                    {
                        // Each one is a pass over the catalogue.
                        if (exclusions.Count == 32)
                            throw new InvalidRequestException("Use at most 32 minus filters besides type words.");
                        exclusions.Add(token[1..]);
                    }
                    continue;
                }
                if (pendingOr && !branch.Empty)
                {
                    alternatives.Add(branch);
                    branch = new TypeFilter();
                }
                pendingOr = false;
                if (group is not null)
                    branch.AddGroup(group, token == "-(");
                else
                {
                    if (++terms > 256)
                        throw new InvalidRequestException("Use at most 256 type words.");
                    var negate = token[0] == '-';
                    if (negate)
                        token = token[1..];
                    // Keep an unclosed quote in the word so it cannot match.
                    var word = token.Length > 2 && token[2] == '"' && QuoteEnd(token, 2) == 2
                        ? token[2..] : ReadTextValue(token, 2, allowWord: true);
                    var target = negate ? new TypeFilter() : branch;
                    word = FoldApostrophes(FoldQuotes(word.TrimEnd(',', ';', '.').ToLowerInvariant()));
                    // Ignore stray signs only at the edges of a type word. Never
                    // turn a punctuation-only miss into an absent filter.
                    var bare = word.Trim(':', '!', '\'');
                    if (bare.Length > 0)
                        word = bare;
                    // A stray quote or a word of signs only matches nothing. Negating it
                    // or its group could return every card.
                    var stray = word.Contains('"') || (word.Length > 0 && !word.Any(char.IsLetterOrDigit));
                    if (exclusions is not null && ((negate && word.Length == 0) || ((negate || insideMinus) && stray)))
                        throw new InvalidRequestException(UnsupportedMinus);
                    target.Add(word);
                    if (negate)
                        branch.AddGroup([target], negate: true);
                }
            }
            if (!branch.Empty)
                alternatives.Add(branch);
            return [.. alternatives];
        }
    }

    internal static string? ParseSet(string q) => ParseSets(q).FirstOrDefault();

    internal static IEnumerable<string> ParseSets(string q)
    {
        var i = 0;
        while ((i = IndexOfToken(q, "s:", i)) >= 0)
        {
            i += 2;
            var set = ReadValue(q, i, char.IsLetterOrDigit);
            if (set.Length > 0)
                yield return set;
        }
    }

    internal static HashSet<string> ParseRarities(string q)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while ((i = IndexOfToken(q, "r:", i)) >= 0)
        {
            i += 2;
            var r = ReadValue(q, i, char.IsLetterOrDigit).ToLowerInvariant();
            if (r is "common" or "uncommon" or "rare" or "mythic")
                result.Add(r);
        }
        return result;
    }

    internal static (string? Op, int Val) ParseCmc(string q)
    {
        foreach (var op in new[] { "<=", ">=", "=" })
        {
            var key = "cmc" + op;
            var idx = IndexOfToken(q, key);
            if (idx < 0)
                continue;
            if (int.TryParse(ReadValue(q, idx + key.Length, char.IsDigit), out var val))
                return (op, val);
        }
        return (null, 0);
    }

    internal static bool MatchesCmc(CardDefinition d, string op, int val)
        => op switch { "<=" => d.Cmc <= val, ">=" => d.Cmc >= val, _ => d.Cmc == val };

    internal static (bool HasFilter, bool Multicolor, bool Colorless, HashSet<ManaColor> Colors) ParseColors(string q)
    {
        var idx = IndexOfToken(q, "c:");
        if (idx < 0)
            return (false, false, false, []);
        // Every lit pip rides in one token — 'm' and 'c' are not colour letters, so they
        // cannot be confused with one. The old form only recognised a whole token of "m" or
        // "c", which meant a combination like "multicolour, within red and white" had to be
        // thrown away by the client before it was ever sent.
        var token = ReadValue(q, idx + 2, char.IsLetter).ToLowerInvariant();
        var multicolor = token.Contains('m');
        var colorless = token.Contains('c');
        var colors = new HashSet<ManaColor>();
        foreach (var ch in token)
        {
            var c = ch switch
            {
                'w' => ManaColor.White,
                'u' => ManaColor.Blue,
                'b' => ManaColor.Black,
                'r' => ManaColor.Red,
                'g' => ManaColor.Green,
                _ => (ManaColor?)null
            };
            if (c.HasValue)
                colors.Add(c.Value);
        }
        var hasFilter = multicolor || colorless || colors.Count > 0;
        return hasFilter ? (true, multicolor, colorless, colors) : (false, false, false, []);
    }

    internal static bool MatchesColor(CardDefinition d, bool multicolor, bool colorless, HashSet<ManaColor> colors, string? colorMode = null)
        => ColorFilter.Matches(d.ColorIdentity, colors, multicolor, colorless, colorMode);

    private static readonly char[] _wordSeparators = [' ', ',', '-', '\'', '"', '(', ')', '/', ':', '.'];

    internal static bool MatchesName(
        string name, string filter, bool matchCase, bool matchWord, bool useRegex, Func<string, bool>? compiled)
    {
        if (filter.Length == 0)
            return false;
        if (useRegex)
            return compiled?.Invoke(name) == true; // invalid pattern → no matches
        if (!matchWord)
            return FindName(name, filter, matchCase, out _) >= 0;

        var span = name.AsSpan();
        foreach (var range in span.SplitAny(_wordSeparators))
        {
            var word = span[range];
            if (FindName(word, filter, matchCase, out var length) == 0 && length == word.Length)
                return true;
        }
        return false;
    }

    private const CompareOptions NameOptions = CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase;
    internal static readonly StringComparer NameComparer = StringComparer.Create(CultureInfo.InvariantCulture, NameOptions);

    internal static bool HasLetterOrDigit(string name) => name.EnumerateRunes().Any(Rune.IsLetterOrDigit);

    // Accept typographic quotes and the split-card spellings used by deck exporters.
    // Keep empty parts so a missing face or an extra slash cannot turn into a match.
    internal static string NameKey(string name)
    {
        name = name.Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"');
        return name.Contains('/')
            ? string.Join(" // ", name.Replace("//", "/", StringComparison.Ordinal).Split('/', StringSplitOptions.TrimEntries))
            : name;
    }

    // The faces a card's own name prints, apart by " // ". Slashes inside a face stay:
    // "SP//dr, Piloted by Peni" is one face, whatever its key looks like.
    internal static string[] FaceKeys(string cardName) => [.. cardName.Split(" // ").Select(NameKey)];

    // The blank of "_____ Goblin" is part of its name, not punctuation.
    internal static string LetterKey(string name) =>
        string.Concat(name.EnumerateRunes().Where(r => Rune.IsLetterOrDigit(r) || r.Value == '_'));

    // A live answer is the card asked for when the letters, digits and blanks of its whole name,
    // or of one face, are those of the text: punctuation and spacing do not count (#1120).
    internal static bool MatchesWholeNameOrFace(string name, string input)
    {
        var key = LetterKey(input);
        return name.Split(" // ").Prepend(name).Any(part => NameComparer.Equals(LetterKey(part), key));
    }

    // Keep the common scan ordinal. For accents the matching span can have a
    // different length from the query (e.g. a separate combining acute accent).
    // Match case stays ordinal: ICU's search drops case once it ignores accents.
    private static int FindName(ReadOnlySpan<char> name, string text, bool matchCase, out int length)
    {
        if (matchCase || (Ascii.IsValid(name) && Ascii.IsValid(text)))
        {
            length = text.Length;
            return name.IndexOf(text, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }
        var index = CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            name, text, NameOptions, out length);
        return length == 0 ? -1 : index;
    }

    internal enum NameMatch : byte { Exact, Face, Prefix, Word, Substring, Other }

    /// <summary>Best name match. The whole name beats one exact face of a split name.</summary>
    internal static NameMatch RankName(string name, string text)
    {
        if (text.Length == 0)
            return NameMatch.Other;
        var span = name.AsSpan();
        var best = NameMatch.Other;
        for (var start = 0; start < span.Length; start++)
        {
            var index = FindName(span[start..], text, false, out var length);
            if (index < 0)
                break;
            start += index;
            var before = span[..start];
            var after = span[(start + length)..];
            if ((before.IsEmpty || before.EndsWith(" // ", StringComparison.Ordinal))
                && (after.IsEmpty || after.StartsWith(" // ", StringComparison.Ordinal)))
                return before.IsEmpty && after.IsEmpty ? NameMatch.Exact : NameMatch.Face;

            if (before.IsEmpty)
                best = NameMatch.Prefix;
            else if (best > NameMatch.Word && !char.IsLetterOrDigit(before[^1])
                     && (after.IsEmpty || !char.IsLetterOrDigit(after[0])))
                best = NameMatch.Word;
            else if (best == NameMatch.Other)
                best = NameMatch.Substring;
        }
        return best;
    }
}

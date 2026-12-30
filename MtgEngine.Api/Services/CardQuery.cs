using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>
/// The search query language: parses a raw query string into filters, and tests cards
/// against them.
/// </summary>
/// <remarks>
/// Understands a subset of Scryfall's syntax -- <c>name:"..."</c>, <c>o:</c>, <c>t:</c>,
/// <c>s:</c>, <c>r:</c>, <c>c:</c>, <c>f:</c> or <c>format:</c> (negate with <c>-</c>)
/// and <c>cmc</c> comparisons. Unsupported comparisons on known fields are ignored. Remaining free text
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

    private static readonly string[] FormatTokens = ["f:", "format:", "-f:", "-format:"];

    /// <summary>The token prefixes the query language actually understands.</summary>
    private static readonly string[] QueryTokens = ["name:", "o:", "t:", "s:", "r:", "c:", .. FormatTokens];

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

    private static bool OpensTypeWord(string q, int quote) =>
        quote >= 2 && q.AsSpan(quote - 2, 2).Equals("t:", StringComparison.OrdinalIgnoreCase)
        && (quote == 2 || char.IsWhiteSpace(q[quote - 3]) || q[quote - 3] is '(' or '[');

    /// <summary>
    /// Recognize filter-shaped words even when the operator is unsupported. A bare
    /// "cmcguffin" or an unknown "foo:bar" is still a name.
    /// </summary>
    private static bool IsFilter(string word)
    {
        var token = word.TrimStart('(', '[');
        if (token.StartsWith('-'))
            token = token[1..];
        if (QueryTokens.Any(t => token.StartsWith(t, StringComparison.OrdinalIgnoreCase)))
            return true;

        var op = token.AsSpan().IndexOfAny('<', '>', '=');
        return op > 0 && token[..op].ToLowerInvariant() is
            "cmc" or "mv" or "pow" or "tou" or "loy" or "usd" or "eur" or "year"
            or "t" or "r" or "c" or "o" or "s" or "f" or "format" or "name";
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

    internal static string? ParseName(string q, bool useRegex = false)
    {
        var explicitName = ReadText(q, "name:", allowWord: false);
        if (explicitName is not null)
            return explicitName;
        // In a raw regex, brackets, quotes and comparisons belong to the pattern.
        if (useRegex && !QueryTokens.Any(t => IndexOfToken(q, t) >= 0) && ParseCmc(q).Op is null)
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

    internal static (DeckLegality Pool, bool Exclude)[] ParseFormats(string q)
    {
        var formats = new List<(DeckLegality, bool)>();
        foreach (var word in QueryWords(q))
        {
            var token = word.TrimStart('(', '[').TrimEnd(')', ']');
            var prefix = Array.Find(FormatTokens, p => token.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (prefix is null)
                continue;
            var pool = DeckLegality.ForSearchFormat(Unquote(token[prefix.Length..]).ToLowerInvariant());
            if (pool is not null)
                formats.Add((pool, prefix[0] == '-'));
        }
        return [.. formats];
    }

    internal static bool MatchesFormats(CardDefinition card, (DeckLegality Pool, bool Exclude)[] formats)
    {
        var hasPositive = false;
        var included = false;
        foreach (var (pool, exclude) in formats)
        {
            if (exclude)
            {
                if (pool.InCardPool(card))
                    return false;
            }
            else
            {
                hasPositive = true;
                included = included || pool.InCardPool(card);
            }
        }
        return !hasPositive || included;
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

    internal static string? ParseOracleText(string q) => ReadText(q, "o:", allowWord: true);

    // Null means absent. An empty value is a requested filter that cannot match.
    private static string? ReadText(string q, string token, bool allowWord)
    {
        var idx = IndexOfToken(q, token);
        if (idx < 0)
            return null;
        return ReadTextValue(q, idx + token.Length, allowWord);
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
        return filter.Length > 0 && d.OracleText.Contains(filter, comparison);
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

    internal sealed record TypeFilter(CardType Flags, HashSet<string> Supertypes, HashSet<string> Subtypes);

    /// <summary>Card types are alternatives. Every supertype and subtype must be present on the front face.</summary>
    internal static IEnumerable<CardDefinition> WhereTypes(this IEnumerable<CardDefinition> cards, TypeFilter types)
    {
        if (types.Flags == CardType.None && types.Supertypes.Count == 0 && types.Subtypes.Count == 0)
            return cards;

        return cards.Where(card =>
            (types.Flags == CardType.None || (card.CardTypes & types.Flags) != CardType.None)
            && types.Supertypes.IsSubsetOf(card.Supertypes)
            && types.Subtypes.IsSubsetOf(card.Subtypes));
    }

    internal static TypeFilter ParseTypes(string q)
    {
        var flags = CardType.None;
        var supertypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while ((i = IndexOfToken(q, "t:", i)) >= 0)
        {
            i += 2;
            // An unclosed quote is kept in the word, so it matches nothing instead of being dropped.
            var word = i < q.Length && q[i] == '"' && QuoteEnd(q, i) == i ? q[i..] : ReadTextValue(q, i, allowWord: true);
            // No type ends in punctuation, so "t:creature, goblin" still means creature.
            var token = word.TrimEnd(')', ']', ',', ';', '.').ToLowerInvariant();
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
                "other" => CardType.Other,
                _ => CardType.None
            };
            if (type != CardType.None)
                flags |= type;
            else if (token is "legendary" or "basic" or "snow" or "world")
                supertypes.Add(token);
            else if (token.Length > 0)
                subtypes.Add(token);
        }
        return new TypeFilter(flags, supertypes, subtypes);
    }

    internal static string? ParseSet(string q)
    {
        var idx = IndexOfToken(q, "s:");
        if (idx < 0)
            return null;
        var set = ReadValue(q, idx + 2, char.IsLetterOrDigit);
        return set.Length > 0 ? set : null;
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

    /// <summary>
    /// Compiles a user-supplied name pattern with a hard match timeout, or null if the
    /// pattern is invalid. Compile once per search and reuse across the scan — never per
    /// card: the timeout is the only guard against a catastrophic-backtracking pattern
    /// (e.g. <c>(a+)+b</c>) pegging a core over ~35k names.
    /// </summary>
    internal static Regex? CompileNameRegex(string pattern, bool matchCase)
    {
        try
        {
            var opts = (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase)
                       | RegexOptions.CultureInvariant;
            return new Regex(pattern, opts, TimeSpan.FromMilliseconds(50));
        }
        // A half-typed regex is a normal thing for a user to send; caller treats null as
        // "matches nothing" rather than failing the whole search.
        catch (RegexParseException) { return null; }
        catch (ArgumentException) { return null; }
    }

    internal static bool MatchesName(
        string name, string filter, bool matchCase, bool matchWord, bool useRegex, Regex? compiled)
    {
        if (filter.Length == 0)
            return false;
        if (useRegex)
        {
            if (compiled is null)
                return false; // invalid pattern → no matches
            try
            { return compiled.IsMatch(name); }
            // One pathological name hitting the timeout is a non-match, not a dead search.
            catch (RegexMatchTimeoutException) { return false; }
        }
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

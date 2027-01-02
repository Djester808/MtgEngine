using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScanServerSpike;

/// <summary>
/// Made-up card rows in Scryfall's shape. api.scryfall.com is refused by this machine's network
/// policy, so the real bulk files could not be fetched. Every row is the repository's one real row
/// (tests/.../Fixtures/scryfall) with new ids, names, sets, numbers, text and picture links, so a
/// row weighs what a real one weighs (about 5 KB).
/// </summary>
public sealed record GeneratedBulk(string Folder, int Cards, int Printings, int Sets)
{
    public sealed record Row(string Id, string Oracle, string Illustration, string Name, string Set, string Number, int SetIndex);

    public List<Row> Rows { get; } = [];

    private static Guid NextGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        bytes[7] = (byte)((bytes[7] & 0x0f) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes);
    }

    private static readonly string[] Onset = ["b", "br", "c", "ch", "d", "dr", "f", "fl", "g", "gr", "h", "j", "k", "kr", "l", "m", "n", "p", "r", "s", "sh", "sk", "st", "t", "th", "tr", "v", "w", "z"];
    private static readonly string[] Vowel = ["a", "e", "i", "o", "u", "ai", "ea", "ou", "ie"];
    private static readonly string[] Coda = ["", "n", "r", "l", "s", "nd", "rn", "st", "ck", "m", "th", "ng", "ll", "rt"];

    private static string Word(Random r)
    {
        var s = new StringBuilder();
        for (var i = r.Next(1, 4); i > 0; i--)
            s.Append(Onset[r.Next(Onset.Length)]).Append(Vowel[r.Next(Vowel.Length)]).Append(Coda[r.Next(Coda.Length)]);
        return char.ToUpperInvariant(s[0]) + s.ToString(1, s.Length - 1);
    }

    /// <summary>Names reuse a limited stock of words, as real ones do ("Fire", "Dragon", "of the").</summary>
    private static string[] Names(Random r, int count)
    {
        var stock = Enumerable.Range(0, 6000).Select(_ => Word(r)).Distinct().ToArray();
        string Pick() => stock[(int)(stock.Length * Math.Pow(r.NextDouble(), 2))];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (names.Count < count)
        {
            string One() => r.Next(10) switch
            {
                0 => Pick(),
                < 6 => $"{Pick()} {Pick()}",
                < 8 => $"{Pick()}, {Pick()} {Pick()}",
                8 => $"{Pick()} of the {Pick()}",
                _ => $"{Pick()}'s {Pick()}",
            };
            names.Add(r.Next(25) == 0 ? $"{One()} // {One()}" : One());
        }
        return [.. names];
    }

    public static GeneratedBulk Make(string work, int cards, int printings, int sets)
    {
        var folder = Path.Combine(work, $"bulk-{cards}-{printings}");
        var bulk = new GeneratedBulk(folder, cards, printings, sets);
        var random = new Random(20270102);
        var names = Names(random, cards);
        var oracles = Enumerable.Range(0, cards).Select(_ => NextGuid(random).ToString()).ToArray();
        var pictures = new List<string>[cards];
        var inSet = new int[sets];
        for (var i = 0; i < printings; i++)
        {
            // Each card once, then reprints that lean towards a few much-reprinted cards.
            var card = i < cards ? i : (int)(cards * Math.Pow(random.NextDouble(), 3));
            var known = pictures[card] ??= [];
            if (known.Count == 0 || random.NextDouble() < 0.45)
                known.Add(NextGuid(random).ToString());
            var set = random.Next(sets);
            var number = ++inSet[set];
            // One number in fifty carries a letter or a star, as promos and variants do.
            var printed = number.ToString(System.Globalization.CultureInfo.InvariantCulture) + (random.Next(50) switch { 0 => "a", _ => "" });
            bulk.Rows.Add(new(NextGuid(random).ToString(), oracles[card], known[random.Next(known.Count)], names[card], SetCode(set), printed, set));
        }
        if (File.Exists(Path.Combine(folder, "done")))
            return bulk;

        Directory.CreateDirectory(folder);
        var fixture = Path.Combine(RepoRoot(), "tests/MtgEngine.Api.Tests/Fixtures/scryfall/weather-the-storm-sta-58.json");
        var text = File.ReadAllText(fixture);
        using var defaults = new StreamWriter(Path.Combine(folder, "default_cards.json"));
        using var oracle = new StreamWriter(Path.Combine(folder, "oracle_cards.json"));
        var template = JsonNode.Parse(text)!;
        foreach (var (i, row) in bulk.Rows.Index())
        {
            template["name"] = row.Name;
            template["oracle_id"] = row.Oracle;
            template["illustration_id"] = row.Illustration;
            template["set"] = row.Set;
            template["set_name"] = "Set " + row.Set;
            template["collector_number"] = row.Number;
            template["oracle_text"] = $"Whenever {row.Name} deals damage, you gain {i % 7} life.\nStorm (When you cast this spell, copy it for each spell cast before it this turn.)";
            template["released_at"] = new DateOnly(1995, 1, 1).AddDays(row.SetIndex * 16).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            // One printing in five is foil only, one in five nonfoil only.
            template["finishes"] = (i % 5) switch { 0 => new JsonArray("foil"), 1 => new JsonArray("nonfoil"), _ => new JsonArray("nonfoil", "foil") };
            template["prices"]!["usd"] = (0.05 + i % 900 / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            var line = template.ToJsonString(Plain).Replace("02f960f2-1324-4d48-bab7-c46b836a8907", row.Id, StringComparison.Ordinal);
            defaults.WriteLine(line);
            if (i < cards)
                oracle.WriteLine(line);
        }
        File.WriteAllText(Path.Combine(folder, "done"), "");
        return bulk;
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string SetCode(int n) => string.Concat((char)('a' + n / 676 % 26), (char)('a' + n / 26 % 26), (char)('a' + n % 26));

    public static string RepoRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "MtgEngine.sln")))
            folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("Run from inside the repository.");
    }
}

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Services;

namespace ScanServerSpike;

/// <summary>
/// The whole catalogue at real size (35,000 cards, 110,000 printings): what today's loader costs,
/// and what the three missing lookups would add.
/// </summary>
internal static class CatalogueMeasure
{
    private const int Queries = 2000;

    public static async Task RunAsync(string work)
    {
        var bulk = GeneratedBulk.Make(work, 35_000, 110_000, 700);
        var size = new DirectoryInfo(bulk.Folder).GetFiles("*.json").Sum(f => f.Length);
        Console.WriteLine($"generated bulk files: {size / 1e6:0} MB, {bulk.Cards:N0} cards, {bulk.Printings:N0} printings, {bulk.Rows.Select(r => r.Illustration).Distinct().Count():N0} pictures");

        var before = Live();
        await using var host = new SpikeHost(Path.Combine(work, $"cat-{Guid.NewGuid():N}.db"), bulk.Folder);
        var catalogue = host.Services.GetRequiredService<BulkDataService>();
        var started = Live();
        var load = await Spike.MsAsync(() => catalogue.RefreshAsync());
        if (await catalogue.GetLocalByScryfallIdAsync(bulk.Rows[^1].Id) is null)
            throw new InvalidOperationException("The generated files did not load.");
        Console.WriteLine($"today's loader: {load / 1000:0.0} s, {(Live() - started) / 1e6:0} MB live (host alone {(started - before) / 1e6:0} MB)");

        Numbers(bulk);
        Names(bulk);
        Pictures(bulk);
        Downloads(bulk);
        GC.KeepAlive(catalogue);
    }

    private static long Live()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(true);
    }

    private static T Built<T>(string what, Func<T> build)
    {
        var before = Live();
        var sw = Stopwatch.StartNew();
        var made = build();
        var ms = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine($"{what}: built in {ms:0} ms, {(Live() - before) / 1e6:0.0} MB");
        return made;
    }

    // ---- set + number -------------------------------------------------

    /// <summary>"082/280" and "82" are one number; "82a" and "82" are two.</summary>
    public static string Number(string printed) => printed.Split('/')[0].Trim().TrimStart('0').ToLowerInvariant();

    private static void Numbers(GeneratedBulk bulk)
    {
        var index = Built("set + number index", () =>
        {
            var map = new Dictionary<(string, string), int>(bulk.Rows.Count);
            foreach (var (i, row) in bulk.Rows.Index())
                map.TryAdd((row.Set, Number(row.Number)), i);
            return map;
        });
        var sw = Stopwatch.StartNew();
        var found = bulk.Rows.Count(r => index.ContainsKey((r.Set, Number(r.Number))));
        Console.WriteLine($"  {sw.Elapsed.TotalMicroseconds / bulk.Rows.Count:0.00} us a lookup, {found:N0} found, {bulk.Rows.Count - index.Count} numbers that two printings share");
    }

    // ---- names with reading mistakes ----------------------------------

    /// <summary>Three-letter pieces to cards, then edit distance over the best few.</summary>
    private sealed class NameIndex
    {
        private readonly string[] _keys;
        private readonly int[] _card;
        private readonly Dictionary<int, int[]> _postings;
        [ThreadStatic] private static ushort[]? _hits;

        public NameIndex(IReadOnlyList<string> names)
        {
            var keys = new List<string>();
            var card = new List<int>();
            foreach (var (i, name) in names.Index())
                foreach (var part in name.Contains(" // ", StringComparison.Ordinal) ? name.Split(" // ").Prepend(name) : [name])
                {
                    keys.Add(Key(part));
                    card.Add(i);
                }
            (_keys, _card) = ([.. keys], [.. card]);
            var lists = new Dictionary<int, List<int>>();
            for (var k = 0; k < _keys.Length; k++)
                foreach (var gram in Grams(_keys[k]))
                    (lists.TryGetValue(gram, out var list) ? list : lists[gram] = []).Add(k);
            _postings = lists.ToDictionary(p => p.Key, p => p.Value.ToArray());
        }

        public static string Key(string name)
        {
            var s = new StringBuilder(name.Length);
            foreach (var c in name.Normalize(NormalizationForm.FormD))
                if (char.IsLetterOrDigit(c))
                    s.Append(char.ToLowerInvariant(c));
                else if (char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && s.Length > 0 && s[^1] != ' ')
                    s.Append(' ');
            return s.ToString().Trim();
        }

        private static HashSet<int> Grams(string key)
        {
            var padded = $"  {key} ";
            var set = new HashSet<int>();
            for (var i = 0; i + 3 <= padded.Length; i++)
                set.Add((padded[i] << 20) ^ (padded[i + 1] << 10) ^ padded[i + 2]);
            return set;
        }

        /// <summary>The best cards with a likeness from 0 to 1.</summary>
        public List<(int Card, double Likeness)> Find(string read, int take = 5)
        {
            var key = Key(read);
            var hits = _hits is { } h && h.Length == _keys.Length ? h : _hits = new ushort[_keys.Length];
            var touched = new List<int>(4096);
            foreach (var gram in Grams(key))
                if (_postings.TryGetValue(gram, out var list))
                    foreach (var k in list)
                        if (hits[k]++ == 0)
                            touched.Add(k);
            // Shared pieces, less a little for length, so a short name inside a long one does not win.
            var best = new PriorityQueue<int, double>();
            foreach (var k in touched)
            {
                best.Enqueue(k, hits[k] - Math.Abs(_keys[k].Length - key.Length) * 0.3);
                if (best.Count > 40)
                    best.Dequeue();
                hits[k] = 0;
            }
            return [.. best.UnorderedItems.Select(b => b.Element)
                .Select(k => (Card: _card[k], Likeness: 1 - Distance(key, _keys[k]) / (double)Math.Max(key.Length, _keys[k].Length)))
                .GroupBy(x => x.Card).Select(g => g.MaxBy(x => x.Likeness)).OrderByDescending(x => x.Likeness).Take(take)];
        }

        private static int Distance(string a, string b)
        {
            Span<int> row = stackalloc int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++)
                row[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                var corner = row[0];
                row[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var above = row[j];
                    row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                    corner = above;
                }
            }
            return row[b.Length];
        }
    }

    private static readonly (string, string)[] Misreadings = [("rn", "m"), ("m", "rn"), ("l", "i"), ("i", "l"), ("e", "c"), ("c", "e"), ("o", "0"), ("u", "v"), ("h", "b"), ("s", "5"), ("t", "f"), ("a", "o")];

    private static string Misread(string name, int mistakes, Random r)
    {
        for (var m = 0; m < mistakes; m++)
        {
            var places = Misreadings.SelectMany(p => Enumerable.Range(0, name.Length).Where(i => string.CompareOrdinal(name, i, p.Item1, 0, p.Item1.Length) == 0).Select(i => (i, p))).ToArray();
            if (r.Next(4) == 0 || places.Length == 0)
                name = name.Remove(r.Next(name.Length), 1); // a letter lost in glare
            else
            {
                var (i, (from, to)) = places[r.Next(places.Length)];
                name = name[..i] + to + name[(i + from.Length)..];
            }
            if (name.Length < 2)
                break;
        }
        return name;
    }

    private static void Names(GeneratedBulk bulk)
    {
        var names = bulk.Rows.Take(bulk.Cards).Select(r => r.Name).ToArray();
        var index = Built("fuzzy name index", () => new NameIndex(names));
        index.Find(names[0]);
        foreach (var mistakes in new[] { 0, 1, 2, 3, 5 })
        {
            var random = new Random(mistakes);
            int first = 0, sure = 0, sureWrong = 0;
            var times = new List<double>();
            for (var q = 0; q < Queries; q++)
            {
                var wanted = random.Next(names.Length);
                var read = Misread(names[wanted].Split(" // ")[0], mistakes, random);
                var sw = Stopwatch.StartNew();
                var hits = index.Find(read);
                times.Add(sw.Elapsed.TotalMilliseconds);
                var right = hits.Count > 0 && hits[0].Card == wanted;
                first += right ? 1 : 0;
                // Sure: a close reading, and no second card nearly as close.
                if (hits.Count > 0 && hits[0].Likeness >= 0.8 && (hits.Count == 1 || hits[0].Likeness - hits[1].Likeness >= 0.1))
                {
                    sure++;
                    sureWrong += right ? 0 : 1;
                }
            }
            Console.WriteLine($"  {mistakes} mistakes: right card first {100.0 * first / Queries:0.0}%, called sure {100.0 * sure / Queries:0.0}%, sure but wrong {100.0 * sureWrong / Queries:0.00}%, {Spike.Median(times):0.00} ms median, {Spike.Percentile(times, 0.95):0.00} ms p95");
        }
    }

    // ---- picture fingerprints -----------------------------------------

    private static void Pictures(GeneratedBulk bulk)
    {
        var pictures = bulk.Rows.Select(r => r.Illustration).Distinct().Count();
        foreach (var (what, count) in new[] { ("one per picture", pictures), ("one per printing", bulk.Rows.Count) })
        {
            // Random bits: good for time and size, says nothing about how well a real photo matches.
            var bits = Built($"256-bit fingerprints, {what} ({count:N0})", () =>
            {
                var made = new ulong[count * 4];
                var random = new Random(7);
                for (var i = 0; i < made.Length; i++)
                    made[i] = (ulong)random.NextInt64(long.MinValue, long.MaxValue);
                return made;
            });
            var times = new List<double>();
            var found = 0;
            var noise = new Random(8);
            for (var q = 0; q < 300; q++)
            {
                var wanted = noise.Next(count);
                var photo = bits.AsSpan(wanted * 4, 4).ToArray();
                for (var flip = 0; flip < 40; flip++)
                    photo[noise.Next(4)] ^= 1UL << noise.Next(64);
                var sw = Stopwatch.StartNew();
                int best = -1, at = int.MaxValue;
                for (var i = 0; i < bits.Length; i += 4)
                {
                    var d = BitOperations.PopCount(bits[i] ^ photo[0]) + BitOperations.PopCount(bits[i + 1] ^ photo[1])
                        + BitOperations.PopCount(bits[i + 2] ^ photo[2]) + BitOperations.PopCount(bits[i + 3] ^ photo[3]);
                    if (d < at)
                        (best, at) = (i / 4, d);
                }
                times.Add(sw.Elapsed.TotalMilliseconds);
                found += best == wanted ? 1 : 0;
            }
            Console.WriteLine($"  compare with all, one core: {Spike.Median(times):0.00} ms median, {Spike.Percentile(times, 0.95):0.00} ms p95 ({found}/300 found, random bits)");
        }
    }

    // ---- what the phone downloads -------------------------------------

    /// <summary>Column by column, so that like stands next to like and compresses.</summary>
    private static byte[] Pack(IReadOnlyList<GeneratedBulk.Row> rows, bool fingerprints, bool names)
    {
        using var file = new MemoryStream();
        using var w = new BinaryWriter(file, Encoding.UTF8);
        var ordered = rows.OrderBy(r => r.Set, StringComparer.Ordinal).ThenBy(r => r.Number.Length).ThenBy(r => r.Number, StringComparer.Ordinal).ToArray();
        w.Write(ordered.Length);
        foreach (var set in ordered.GroupBy(r => r.Set))
        {
            w.Write(set.Key);
            w.Write(set.Count());
        }
        foreach (var r in ordered)
            w.Write(r.Number);
        foreach (var r in ordered)
            w.Write(Guid.Parse(r.Id).ToByteArray());
        if (names)
        {
            var cards = ordered.Select(r => r.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
            var at = cards.Index().ToDictionary(c => c.Item, c => c.Index);
            foreach (var c in cards)
                w.Write(c);
            foreach (var r in ordered)
                w.Write(at[r.Name]);
        }
        if (fingerprints)
        {
            var pictures = ordered.Select(r => r.Illustration).Distinct().ToArray();
            var at = pictures.Index().ToDictionary(p => p.Item, p => p.Index);
            Span<byte> print = stackalloc byte[32];
            foreach (var p in pictures)
            {
                // Stand-in fingerprint: as hard to compress as a real one.
                System.Security.Cryptography.SHA256.HashData(Guid.Parse(p).ToByteArray(), print);
                w.Write(print);
            }
            foreach (var r in ordered)
                w.Write(at[r.Illustration]);
        }
        w.Flush();
        return file.ToArray();
    }

    private static string Kb(byte[] raw)
    {
        using var packed = new MemoryStream();
        using (var brotli = new BrotliStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            brotli.Write(raw);
        return $"{raw.Length / 1024.0:N0} KB, {packed.Length / 1024.0:N0} KB with Brotli";
    }

    private static void Downloads(GeneratedBulk bulk)
    {
        Console.WriteLine($"download, ids + sets + numbers:                 {Kb(Pack(bulk.Rows, false, false))}");
        Console.WriteLine($"download, ids + sets + numbers + names:         {Kb(Pack(bulk.Rows, false, true))}");
        Console.WriteLine($"download, everything with fingerprints:         {Kb(Pack(bulk.Rows, true, true))}");
        // A change file: a new release of 300, 600 or 1,500 printings. Rows removed are 16-byte ids.
        foreach (var fresh in new[] { 50, 300, 600, 1500 })
            Console.WriteLine($"changes only, {fresh,5:N0} new or changed printings:    {Kb(Pack([.. bulk.Rows.TakeLast(fresh)], true, true))}");
    }
}

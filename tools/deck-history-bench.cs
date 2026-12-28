#:project ../MtgEngine.Api/MtgEngine.Api.csproj
#:property PublishAot=false

// From the repo root on either revision: dotnet run --file tools/deck-history-bench.cs
// Timings are independent medians, not additive. Production streams JSON into Brotli.
using System.Data.Common;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MtgEngine.Api.Data;
using MtgEngine.Domain.Models;

foreach (var size in new[] { 100, 250 })
{
    var file = Path.Combine(Path.GetTempPath(), $"deck-bench-{Guid.NewGuid():N}.db");
    try
    {
        var reads = new CaptureReads();
        var options = new DbContextOptionsBuilder<MtgEngineDbContext>()
            .UseSqlite($"Data Source={file};Pooling=False").AddInterceptors(reads).Options;
        await using var db = new MtgEngineDbContext(options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var deck = new Collection("bench", "Deck", isDeck: true);
        var category = new DeckCategory { DeckId = deck.Id, Name = "Ramp", NameKey = "RAMP" };
        for (var i = 0; i < size; i++)
            deck.Cards.Add(new(deck.Id, Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), notes: $"Row {i}") { CategoryIds = [category.Id] });
        db.AddRange(deck, category);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var pair = await db.CollectionCards.OrderBy(c => c.Id).Take(2).ToArrayAsync();
        pair[1].Quantity++;
        await db.SaveChangesAsync();

        // Use the API's actual private snapshot type on both revisions. Unpack once, outside timing.
        var bytes = await db.DeckHistory.OrderByDescending(h => h.Id).Select(h => h.Before).FirstAsync();
        var read = typeof(MtgEngineDbContext).Assembly.GetType("MtgEngine.Api.Data.DeckHistory", true)!
            .GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!;
        var state = read.Invoke(null, [bytes])!;
        var samples = new List<(double Load, double Json, double Brotli, double Lookup, double Join)>();
        for (var i = 0; i < 45; i++)
        {
            // Alternate rows to force a full capture, then edit the same row to force a join.
            var row = pair[i % 2];
            reads.Reset();
            row.Quantity++;
            await db.SaveChangesAsync();
            if (reads.Load == 0 || reads.Previous == 0 || reads.Blob)
                throw new InvalidOperationException("Expected a metadata lookup and a full deck load.");
            var load = reads.Load;
            var lookup = reads.Previous;
            reads.Reset();
            row.Quantity++;
            await db.SaveChangesAsync();
            if (reads.Load != 0 || !reads.Blob)
                throw new InvalidOperationException("Expected a joined edit with the previous snapshot.");

            var start = Stopwatch.GetTimestamp();
            var json = JsonSerializer.SerializeToUtf8Bytes(state, state.GetType());
            var serialise = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            using var buffer = new MemoryStream();
            using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(json);
            _ = buffer.ToArray();
            var compress = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (i >= 5)
                samples.Add((load, serialise, compress, lookup, reads.Previous));
        }

        static double Median(IEnumerable<double> values) => values.Order().Skip(19).Take(2).Average();
        Console.WriteLine($"{size} rows ({bytes.Length} stored bytes), median ms over {samples.Count} edits per path");
        Console.WriteLine($"load {Median(samples.Select(s => s.Load)):F3}, serialise {Median(samples.Select(s => s.Json)):F3}, " +
            $"compress {Median(samples.Select(s => s.Brotli)):F3}, previous metadata {Median(samples.Select(s => s.Lookup)):F3}, " +
            $"previous including blob {Median(samples.Select(s => s.Join)):F3}");
    }
    finally
    {
        File.Delete(file);
    }
}

// Time the real save hook's SELECTs through materialisation. Split query readers may overlap,
// so span the first execution to the last disposal instead of summing reader lifetimes.
sealed class CaptureReads : DbCommandInterceptor
{
    private long _loadStart, _previousStart;
    public double Load { get; private set; }
    public double Previous { get; private set; }
    public bool Blob { get; private set; }

    public void Reset()
    {
        _loadStart = _previousStart = 0;
        Load = Previous = 0;
        Blob = false;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        var sql = command.CommandText;
        if (sql.StartsWith("SELECT", StringComparison.Ordinal))
        {
            if (sql.Contains("FROM \"DeckHistory\"", StringComparison.Ordinal))
            {
                if (_previousStart == 0)
                    _previousStart = Stopwatch.GetTimestamp();
                Blob |= sql.Contains("\"Before\"", StringComparison.Ordinal);
            }
            else if (_loadStart == 0)
                _loadStart = Stopwatch.GetTimestamp();
        }
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        var sql = command.CommandText;
        if (sql.StartsWith("SELECT", StringComparison.Ordinal))
        {
            if (sql.Contains("FROM \"DeckHistory\"", StringComparison.Ordinal))
                Previous = Stopwatch.GetElapsedTime(_previousStart).TotalMilliseconds;
            else
                Load = Stopwatch.GetElapsedTime(_loadStart).TotalMilliseconds;
        }
        return result;
    }
}

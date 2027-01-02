using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Api.Services.PriceHistory;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The price backfill (#765) as the app registers it, over a real SQLite file and a real download
/// folder. Only the MTGJSON site, the card catalogue and the clock are stand-ins.
/// </summary>
internal sealed class PriceBackfillBench : IDisposable
{
    public static readonly DateTime Today = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
    public const string Owner = "owner";

    private readonly string _root = Directory.CreateTempSubdirectory("price-backfill-").FullName;
    private readonly ServiceProvider _provider;

    public PriceBackfillBench(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.Append(("Directory", Folder))
            .Select(s => KeyValuePair.Create("PriceBackfill:" + s.Item1, (string?)s.Item2))).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(Log));
        services.AddDbContext<MtgEngineDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(_root, "test.db")};Pooling=False"));
        services.AddSingleton<ICardLookup>(Cards);
        services.AddSingleton<TimeProvider>(Clock);
        services.AddPriceBackfill(configuration);
        services.AddHttpClient<MtgjsonFiles>().ConfigurePrimaryHttpMessageHandler(() => Site);
        _provider = services.BuildServiceProvider();
        Worker = _provider.GetServices<IHostedService>().OfType<PriceBackfillWorker>().Single();
        With(db => db.Database.EnsureCreated());
    }

    public CountingClock Clock { get; } = new(new DateTimeOffset(Today.AddHours(12)));
    public LogCapture Log { get; } = new();
    public Mtgjson Site { get; } = new();
    public Catalogue Cards { get; } = new();
    public PriceBackfillWorker Worker { get; }
    public string Folder => Path.Combine(_root, "price-history");

    public List<LogCapture.Entry> Errors => [.. Log.Entries.Where(e => e.Level == LogLevel.Error)];

    public T With<T>(Func<MtgEngineDbContext, T> use)
    {
        using var scope = _provider.CreateScope();
        return use(scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>());
    }

    public Task<int> RunAsync() => Worker.BackfillAsync(default);

    /// <summary>A collection made on <paramref name="created"/>, empty and never touched since.</summary>
    public Collection AddCollection(DateTime created, Action<Collection>? change = null)
    {
        var collection = new Collection(Owner, "Binder") { CreatedAt = created, UpdatedAt = created };
        change?.Invoke(collection);
        With(db =>
        {
            db.Add(collection);
            return db.SaveChanges();
        });
        return collection;
    }

    /// <summary>
    /// Changes what a collection holds as the app does: the row, one event with the difference
    /// (unless <paramref name="record"/> is false) and the collection's own time stamp.
    /// </summary>
    public void Change(Collection collection, DateTime at, string? printing, int regular = 0, int foil = 0, int etched = 0,
        bool record = true, string oracleId = "oracle", string board = "main", string language = "en") => With(db =>
        {
            var row = db.CollectionCards.SingleOrDefault(c => c.CollectionId == collection.Id && c.OracleId == oracleId
                && c.ScryfallId == printing && c.Board == board && c.Language == language);
            if (row is null)
                db.Add(row = new CollectionCard(collection.Id, oracleId, printing, 0, board: board) { AddedAt = at, Language = language });
            row.Quantity += regular;
            row.QuantityFoil += foil;
            row.QuantityEtched += etched;
            var emptied = row.Quantity + row.QuantityFoil + row.QuantityEtched == 0;
            if (emptied)
                db.Remove(row);
            if (record)
            {
                db.Add(new CollectionCardEvent
                {
                    UserId = Owner,
                    CollectionId = collection.Id,
                    OracleId = oracleId,
                    ScryfallId = printing,
                    Board = board,
                    EventType = emptied ? CollectionCardEventType.Removed : CollectionCardEventType.QuantityChanged,
                    QuantityDelta = regular,
                    QuantityFoilDelta = foil,
                    QuantityEtchedDelta = etched,
                    CreatedAt = at,
                });
            }
            db.Collections.IgnoreQueryFilters().Single(c => c.Id == collection.Id).UpdatedAt = at;
            return db.SaveChanges();
        });

    /// <summary>
    /// Saves a new printing, and a new regular count when given, through the app's own edit and undo
    /// services, so the events are the ones they write. Returns the undo token.
    /// </summary>
    public Task<Guid> EditPrintingAsync(Collection collection, DateTime at, string from, string to, int? regular = null, string language = "en") =>
        AsAppAsync(collection, at, async (db, history, undo) =>
        {
            var row = await db.CollectionCards.AsNoTracking().SingleAsync(c => c.CollectionId == collection.Id
                && c.ScryfallId == from && c.Board == "main" && c.Language == language);
            var request = new UpdateCollectionCardRequest(regular ?? row.Quantity, row.QuantityFoil, to);
            var edit = await new CollectionService(db, Cards, history).PrepareUpdateAsync(collection.Id, row.Id, Owner, request, default);
            return (await undo.RunAsync(Owner, [collection.Id], ["oracle"], edit, false, default)).Token;
        });

    public Task UndoAsync(Collection collection, DateTime at, Guid token) =>
        AsAppAsync(collection, at, (_, _, undo) => undo.TryUndoAsync(token, Owner, default));

    /// <summary>The services stamp events with the real time; this moves the new ones to <paramref name="at"/>, in the order written.</summary>
    private async Task<T> AsAppAsync<T>(Collection collection, DateTime at,
        Func<MtgEngineDbContext, CardHistoryService, CollectionMutationUndoService, Task<T>> act)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtgEngineDbContext>();
        var before = await db.CollectionCardEvents.Select(e => e.Id).ToListAsync();
        var history = new CardHistoryService(db);
        var result = await act(db, history, new CollectionMutationUndoService(db, Clock, history));
        var written = await db.CollectionCardEvents.Where(e => !before.Contains(e.Id)).OrderBy(e => e.CreatedAt).ToListAsync();
        var start = written.Min(e => e.CreatedAt);
        foreach (var change in written)
            change.CreatedAt = at + (change.CreatedAt - start);
        (await db.Collections.SingleAsync(c => c.Id == collection.Id)).UpdatedAt = at;
        await db.SaveChangesAsync();
        return result;
    }

    /// <summary>Points a row at another printing as the app recorded it before #772: with no counts and no old printing.</summary>
    public void Repin(Collection collection, DateTime at, string from, string to, string board = "main") => With(db =>
    {
        db.CollectionCards.Single(c => c.CollectionId == collection.Id && c.ScryfallId == from && c.Board == board).ScryfallId = to;
        db.Add(new CollectionCardEvent
        {
            UserId = Owner,
            CollectionId = collection.Id,
            OracleId = "oracle",
            ScryfallId = to,
            Board = board,
            EventType = CollectionCardEventType.PrintingChanged,
            CreatedAt = at,
        });
        db.Collections.Single(c => c.Id == collection.Id).UpdatedAt = at;
        return db.SaveChanges();
    });

    /// <summary>One regular copy added just now, in a collection made just now.</summary>
    public Collection Own(string printing)
    {
        var collection = AddCollection(Clock.GetUtcNow().UtcDateTime);
        Change(collection, collection.CreatedAt, printing, regular: 1);
        return collection;
    }

    /// <summary>A price row as the daily recorder leaves it.</summary>
    public void Record(string printing, DateTime day, decimal usd, PriceSource source = PriceSource.Scryfall) => With(db =>
    {
        db.Add(new CardPriceSnapshot { ScryfallId = printing, CapturedAt = day, Usd = usd, Source = source });
        return db.SaveChanges();
    });

    /// <summary>The printings <see cref="PriceGaps.FindAsync"/> wants filled, as the app resolves it.</summary>
    public async Task<HashSet<string>> GapsAsync(HashSet<string> owned, BackfillProgress progress, DateTime from, DateTime yesterday)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PriceGaps>().FindAsync(owned, progress, from, yesterday, default);
    }

    public List<CardPriceSnapshot> Prices(string printing) =>
        With(db => db.CardPriceSnapshots.AsNoTracking().Where(s => s.ScryfallId == printing).OrderBy(s => s.CapturedAt).ToList());

    public List<CollectionValueSnapshot> Values(Collection collection) =>
        With(db => db.CollectionValueSnapshots.AsNoTracking().Where(s => s.CollectionId == collection.Id).OrderBy(s => s.CapturedAt).ToList());

    public static IEnumerable<DateTime> Days(DateTime from, DateTime through) => PriceGaps.Days(from, through);

    public void Dispose()
    {
        _provider.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Fake time that also counts the timers asked for, so a test knows when the worker waits.</summary>
    public sealed class CountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    /// <summary>The printings the catalogue knows; the one the app shows is named in <see cref="Shown"/>.</summary>
    public sealed class Catalogue : StubScryfallService
    {
        public Dictionary<string, PrintingDto[]> Printings { get; } = [];
        public Dictionary<string, (string Set, string Number)> Shown { get; } = [];

        /// <summary>Cards whose live printing search fails.</summary>
        public HashSet<string> Failing { get; } = [];

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) =>
            Failing.Contains(oracleId)
                ? throw new PrintingLookupException()
                : Task.FromResult(Printings.GetValueOrDefault(oracleId) ?? []);

        /// <summary>No printing is known by its id, which an edit allows.</summary>
        public override Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) => Task.FromResult<CardDefinition?>(null);

        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult(Shown.TryGetValue(oracleId, out var shown)
                ? new CardDefinition { OracleId = oracleId, Name = "Card", SetCode = shown.Set, CollectorNumber = shown.Number }
                : null);
    }

    /// <summary>Stands in for mtgjson.com: two gzip files, each with an ETag, answering conditional requests.</summary>
    public sealed class Mtgjson : HttpMessageHandler
    {
        public const string PricesPath = "/api/v5/AllPrices.json.gz";
        public const string IdsPath = "/api/v5/csv/cardIdentifiers.csv.gz";

        private readonly Dictionary<string, (byte[] Body, string? ETag)> _files = [];
        private int _version;

        /// <summary>Path, the ETag the app said it has, and how it was answered.</summary>
        public List<(string Path, string? Has, HttpStatusCode Answer)> Requests { get; } = [];
        public HttpStatusCode? Fail { get; set; }
        public bool Stall { get; set; }
        public string? UserAgent { get; private set; }

        public void ServeIds(params (string Card, string Printing)[] ids) =>
            Serve(IdsPath, "name,scryfallId,uuid\n" + string.Concat(ids.Select(i => $"x,{i.Printing},{i.Card}\n")));

        public void ServePrices(DateTime built, params (string Card, object Prices)[] cards) =>
            Serve(PricesPath, JsonSerializer.Serialize(new
            {
                meta = new { date = Iso(built), version = "5.3.0" },
                data = cards.ToDictionary(c => c.Card, c => c.Prices),
            }));

        public void Serve(string path, string text, bool withTag = true)
        {
            var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest))
                gzip.Write(Encoding.UTF8.GetBytes(text));
            ServeRaw(path, packed.ToArray(), withTag);
        }

        public void ServeRaw(string path, byte[] body, bool withTag = true) =>
            _files[path] = (body, withTag ? $"\"v{++_version}\"" : null);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var has = request.Headers.IfNoneMatch.SingleOrDefault()?.ToString();
            UserAgent = request.Headers.UserAgent.ToString();
            if (Stall)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            var (body, tag) = _files[path];
            var answer = Fail ?? (has is not null && has == tag ? HttpStatusCode.NotModified : HttpStatusCode.OK);
            Requests.Add((path, has, answer));
            var response = new HttpResponseMessage(answer) { Content = new ByteArrayContent(answer == HttpStatusCode.OK ? body : []) };
            if (tag is not null)
                response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
            return response;
        }
    }

    /// <summary>
    /// One card as the price file has it: every seller, buy and sell prices. The decoy price of 777
    /// is under every key the backfill must not read.
    /// </summary>
    public static object Card(
        Dictionary<string, decimal>? usd = null, Dictionary<string, decimal>? usdFoil = null, Dictionary<string, decimal>? usdEtched = null,
        Dictionary<string, decimal>? eur = null, Dictionary<string, decimal>? eurFoil = null, Dictionary<string, decimal>? tix = null)
    {
        var decoy = Flat(777m);
        object Seller(string currency, params (string Finish, Dictionary<string, decimal>? Prices)[] retail) => new
        {
            buylist = new { normal = decoy, foil = decoy },
            currency,
            retail = retail.Where(r => r.Prices is not null).ToDictionary(r => r.Finish, r => r.Prices),
        };
        return new
        {
            mtgo = new { cardhoarder = Seller("USD", ("normal", tix), ("foil", decoy)) },
            paper = new
            {
                cardkingdom = Seller("USD", ("normal", decoy), ("foil", decoy), ("etched", decoy)),
                cardmarket = Seller("EUR", ("normal", eur), ("foil", eurFoil), ("etched", decoy)),
                manapool = Seller("USD", ("normal", decoy)),
                tcgplayer = Seller("USD", ("normal", usd), ("foil", usdFoil), ("etched", usdEtched)),
            },
        };
    }

    /// <summary>What a file built on <paramref name="built"/> holds: that day and the 90 before it, all at one price.</summary>
    public static Dictionary<string, decimal> Flat(decimal price, DateTime? built = null) =>
        Days((built ?? Today).AddDays(-90), built ?? Today).ToDictionary(Iso, _ => price);

    public static string Iso(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

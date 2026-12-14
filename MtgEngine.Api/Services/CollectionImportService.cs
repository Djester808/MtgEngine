using System.Text;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// Imports a CSV collection export from ManaBox, Moxfield, Archidekt or TCGplayer (#116) in two
/// steps: a preview that reads the file and matches each row to a printing without writing
/// anything, and a commit of the rows the user kept.
/// </summary>
/// <remarks>
/// Cards are matched against the local catalogue only, never the live Scryfall API, so an import
/// cannot stall other users' lookups (#28). Cell text from the file never reaches a log line or a
/// cache key; the log gets counts only.
/// </remarks>
public sealed class CollectionImportService(
    MtgEngineDbContext db, ICardLookup cards, ICardHistoryService history, TimeProvider clock, ILogger<CollectionImportService> logger)
{
    /// <summary>A commit's lines, checked against the catalogue and grouped by row key.</summary>
    public sealed record Plan(Guid CollectionId, Group[] Groups)
    {
        public string[] OracleIds => [.. Groups.Select(g => g.Card.OracleId).Distinct()];
    }

    /// <summary>Every line for one printing in one language, summed per finish.</summary>
    public sealed record Group(string ScryfallId, string Language, CardDefinition Card, Dictionary<string, (int Quantity, string? Condition)> Finishes);

    private const int MaxCell = 200;

    private async Task OwnCollectionAsync(Guid collectionId, string owner, CancellationToken ct)
    {
        // Decks are not collections here: an export lists what you own, not what a deck plays.
        if (!await db.Collections.AnyAsync(c => c.Id == collectionId && c.UserId == owner && !c.IsDeck, ct).ConfigureAwait(false))
            throw new ResourceNotFoundException("Collection not found.");
    }

    /// <summary>Reads <paramref name="file"/> and reports, row by row, what it would import.</summary>
    /// <param name="source">One of <see cref="CollectionImportFormat.Sources"/>, or null to tell it from the header.</param>
    public async Task<CollectionImportPreviewDto> PreviewAsync(
        Guid collectionId, string owner, Stream? file, long length, string? source, CancellationToken ct)
    {
        await OwnCollectionAsync(collectionId, owner, ct).ConfigureAwait(false);
        if (file is null || length == 0)
            throw new InvalidRequestException("Choose a CSV file to import.");
        if (length > CollectionImportLimits.MaxFileBytes)
            throw new InvalidRequestException("The file is larger than 2 MB. Split it and import each part.");

        List<CsvRecord> records;
        using (var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            records = CsvFile.Read(reader, CollectionImportLimits.MaxRows + 1, ct);
        if (records.Count == 0 || records[0].Error is not null)
            throw new InvalidRequestException("The file has no header row.");
        if (records.Count > CollectionImportLimits.MaxRows + 1)
            throw new InvalidRequestException("A file can have at most 5,000 card rows. Split it and import each part.");

        var format = CollectionImportFormat.For(records[0].Fields, source);
        var rows = new List<CollectionImportRowDto>(records.Count - 1);
        // A name the catalogue lacks costs a scan of every name (the front-face match), so each
        // distinct name is looked up once per file.
        var names = new Dictionary<string, CardDefinition?>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Skip(1))
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(await MatchAsync(format, record, names, ct).ConfigureAwait(false));
        }

        int Count(string status) => rows.Count(r => r.Status == status);
        var preview = new CollectionImportPreviewDto(format.Source, Count("matched"), Count("ambiguous"), Count("unmatched"), Count("invalid"), [.. rows]);
        logger.LogInformation("Import preview ({Source}): {Rows} rows, {Matched} matched, {Ambiguous} ambiguous, {Unmatched} unmatched, {Invalid} invalid",
            preview.Source, rows.Count, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid);
        return preview;
    }

    private static string Cap(string? value) => value is null ? "" : value.Length <= MaxCell ? value : value[..MaxCell];

    private static CollectionImportRowDto Invalid(int line, string reason, CollectionImportCells? cells = null) =>
        new(line, "invalid", reason, Cap(cells?.Name), cells?.SetCode is { } s ? Cap(s) : null, cells?.CollectorNumber is { } n ? Cap(n) : null,
            cells?.Finish ?? "nonfoil", cells?.Quantity ?? 0, cells?.Language ?? "en", cells?.Condition, null, null, []);

    private async Task<CollectionImportRowDto> MatchAsync(
        CollectionImportFormat format, CsvRecord record, Dictionary<string, CardDefinition?> names, CancellationToken ct)
    {
        if (record.Error is not null)
            return Invalid(record.Line, record.Error);
        if (record.Fields.Length != format.Width)
            return Invalid(record.Line, $"The row has {record.Fields.Length} columns; the header has {format.Width}.");
        var cells = format.Read(record.Fields, out var error);
        if (cells is null)
            return Invalid(record.Line, error!);

        CollectionImportRowDto Row(string status, string? reason, string? oracleId, CollectionImportPrintingDto? match, CollectionImportPrintingDto[] candidates) =>
            new(record.Line, status, reason, Cap(cells.Name), cells.SetCode is { } s ? Cap(s) : null, cells.CollectorNumber is { } n ? Cap(n) : null,
                cells.Finish, cells.Quantity, cells.Language, cells.Condition, oracleId, match, candidates);

        // The Scryfall id names one English printing. Other languages have ids of their own that
        // the catalogue does not hold, so those rows fall through to the name, set and number.
        if (CardId.TryParse(cells.ScryfallId, out var id)
            && await cards.GetLocalByScryfallIdAsync(CardId.Canonical(id)).WaitAsync(ct).ConfigureAwait(false) is { } pinned)
        {
            var printing = (await cards.GetPrintingsAsync(pinned.OracleId, ct).ConfigureAwait(false))
                .FirstOrDefault(p => p.ScryfallId == CardId.Canonical(id));
            return Row("matched", null, pinned.OracleId, Printing(pinned, printing, CardId.Canonical(id)), []);
        }

        if (cells.Name.Length > 0 && !names.ContainsKey(cells.Name))
            names[cells.Name] = await cards.GetLocalByNameAsync(cells.Name).WaitAsync(ct).ConfigureAwait(false);
        if (names.GetValueOrDefault(cells.Name) is not { } card)
            return Row("unmatched", "No card has this name.", null, null, []);

        var printings = await cards.GetPrintingsAsync(card.OracleId, ct).ConfigureAwait(false);
        var inSet = cells.SetCode is { } code
            ? printings.Where(p => string.Equals(p.SetCode, code, StringComparison.OrdinalIgnoreCase)).ToArray()
            : cells.SetName is { } setName
                ? printings.Where(p => string.Equals(p.SetName, setName, StringComparison.OrdinalIgnoreCase)).ToArray()
                : printings;
        var exact = cells.CollectorNumber is { } number
            ? inSet.Where(p => string.Equals(p.CollectorNumber, number, StringComparison.OrdinalIgnoreCase)).ToArray()
            : inSet;
        if (exact.Length == 1)
            return Row("matched", null, card.OracleId, Printing(card, exact[0], exact[0].ScryfallId), []);
        var options = exact.Length > 1 ? exact : inSet.Length > 0 ? inSet : printings;
        var reason = exact.Length > 1 || (inSet.Length > 0 && cells.CollectorNumber is null) ? "Choose which printing."
            : inSet.Length > 0 ? "No printing in that set has this collector number. Choose one."
            : cells.SetCode is not null || cells.SetName is not null ? "No printing in that set. Choose one."
            : "Choose which printing.";
        return Row("ambiguous", reason, card.OracleId, null,
            [.. options.Take(CollectionImportLimits.MaxCandidates).Select(p => Printing(card, p, p.ScryfallId))]);
    }

    private static CollectionImportPrintingDto Printing(CardDefinition card, PrintingDto? printing, string scryfallId) =>
        new(scryfallId, card.OracleId, card.Name, printing?.SetCode ?? card.SetCode ?? "", printing?.SetName ?? "",
            printing?.CollectorNumber ?? card.CollectorNumber, printing?.ImageUriSmall ?? card.ImageUriSmall);

    /// <summary>
    /// Checks a commit's lines against the catalogue and groups them by printing and language.
    /// Runs before the write so the Undo snapshot can cover exactly the cards the import touches.
    /// </summary>
    public async Task<Plan> PlanAsync(Guid collectionId, string owner, CollectionImportRequest request, CancellationToken ct)
    {
        await OwnCollectionAsync(collectionId, owner, ct).ConfigureAwait(false);
        var groups = new Dictionary<(string, string), Group>();
        foreach (var line in request.Lines)
        {
            ct.ThrowIfCancellationRequested();
            var scryfallId = CardId.Normalize(line.ScryfallId)!;
            var language = CollectionMetadataService.NormalizeLanguage(line.Language);
            if (!groups.TryGetValue((scryfallId, language), out var group))
            {
                var card = await cards.GetLocalByScryfallIdAsync(scryfallId).WaitAsync(ct).ConfigureAwait(false)
                    ?? throw new InvalidRequestException("A card in the import is not in the catalogue. Preview the file again.");
                groups[(scryfallId, language)] = group = new Group(scryfallId, language, card, []);
            }
            var (quantity, condition) = group.Finishes.GetValueOrDefault(line.Finish);
            quantity += line.Quantity;
            if (quantity > CollectionImportLimits.MaxCopies)
                throw new InvalidRequestException("One finish of a printing can hold at most 9,999 copies.");
            // The first row that states a condition decides it; a row holds one condition per finish.
            group.Finishes[line.Finish] = (quantity, condition ?? line.Condition);
        }
        return new Plan(collectionId, [.. groups.Values]);
    }

    /// <summary>
    /// Writes a plan in one save. Each printing, language and finish the plan names is set to the
    /// plan's count, which makes the import idempotent; finishes and cards the file does not name
    /// are left alone. Rows are created on the main board.
    /// </summary>
    public async Task<CollectionImportResultDto> ApplyAsync(Plan plan, string owner, CancellationToken ct)
    {
        var collection = await db.Collections.FirstAsync(c => c.Id == plan.CollectionId && c.UserId == owner, ct).ConfigureAwait(false);
        var ids = plan.Groups.Select(g => g.ScryfallId).Distinct().ToArray();
        var existing = (await db.CollectionCards
                .Where(c => c.CollectionId == plan.CollectionId && c.Board == "main" && c.ScryfallId != null && ids.Contains(c.ScryfallId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(c => (c.ScryfallId!, c.Language));
        var now = clock.GetUtcNow().UtcDateTime;
        int created = 0, updated = 0, unchanged = 0;
        foreach (var group in plan.Groups)
        {
            ct.ThrowIfCancellationRequested();
            var isNew = !existing.TryGetValue((group.ScryfallId, group.Language), out var row);
            row ??= new CollectionCard(plan.CollectionId, group.Card.OracleId, group.ScryfallId, quantity: 0)
            {
                Language = group.Language,
                AddedAt = now,
                PriceUsdAtAdd = group.Card.Prices.Usd,
                PriceUsdFoilAtAdd = group.Card.Prices.UsdFoil,
                PriceUsdEtchedAtAdd = group.Card.Prices.UsdEtched,
            };
            var before = CollectionFinishData.Finishes.ToDictionary(f => f, f => CollectionFinishData.Quantity(row, f));
            var metadataBefore = row.FinishMetadataJson;
            foreach (var (finish, (quantity, _)) in group.Finishes)
                CollectionFinishData.SetQuantity(row, finish, quantity);
            int Added(string finish) => before[finish] == 0 ? CollectionFinishData.Quantity(row, finish) : 0;
            CollectionFinishData.Initialize(row, Added("nonfoil"), Added("foil"), Added("etched"), group.Card, now);
            foreach (var (finish, (_, condition)) in group.Finishes)
                if (condition is not null)
                    CollectionFinishData.Write(row, finish, CollectionFinishData.Read(row, finish) with { Condition = condition });

            int Delta(string finish) => CollectionFinishData.Quantity(row, finish) - before[finish];
            if (isNew)
            {
                db.CollectionCards.Add(row);
                created++;
            }
            else if (Delta("nonfoil") == 0 && Delta("foil") == 0 && Delta("etched") == 0 && row.FinishMetadataJson == metadataBefore)
            {
                unchanged++;
                continue;
            }
            else
                updated++;
            if (Delta("nonfoil") != 0 || Delta("foil") != 0 || Delta("etched") != 0)
                history.RecordFinishes(collection, row, isNew ? CollectionCardEventType.Added : CollectionCardEventType.QuantityChanged,
                    Delta("nonfoil"), Delta("foil"), row.Quantity, row.QuantityFoil, setCode: group.Card.SetCode, priceUsd: group.Card.Prices.Usd,
                    quantityEtchedDelta: Delta("etched"), quantityEtchedAfter: row.QuantityEtched);
        }
        if (created + updated > 0)
            collection.UpdatedAt = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var copies = plan.Groups.Sum(g => g.Finishes.Values.Sum(f => f.Quantity));
        logger.LogInformation("Import committed: {Created} created, {Updated} updated, {Unchanged} unchanged, {Copies} copies", created, updated, unchanged, copies);
        return new CollectionImportResultDto(created, updated, unchanged, copies);
    }
}

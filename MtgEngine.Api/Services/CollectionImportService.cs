using System.Text;
using Microsoft.EntityFrameworkCore;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>
/// Imports a CSV collection export from ManaBox, Moxfield, Archidekt or TCGplayer (#116), or a text
/// list (#322: this app's text export, TCGplayer Mass Entry, deck text lines; see <see cref="CollectionTextList"/>), in two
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

    /// <summary>
    /// Every line for one printing in one language on one board, summed per finish, with the
    /// card's note built from the lines' notes.
    /// </summary>
    public sealed record Group(string ScryfallId, string Language, string Board, CardDefinition Card, Dictionary<string, Finish> Finishes)
    {
        // Several lines can name this row. Each supplied preview must match before any set.
        internal List<SeenCollectionCard> Seen { get; } = [];

        public string? Notes { get; set; }

        /// <summary>The storage location the file names for the row; the first line that states one decides it.</summary>
        public string? Location { get; set; }
    }

    /// <summary>
    /// One finish of a group: its copies, and the details the first line that states each one gave.
    /// A null detail leaves the row's own value alone.
    /// </summary>
    public sealed record Finish(int Quantity, string? Condition, decimal? PurchasePrice, string? Currency, string[]? Tags);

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
            throw new InvalidRequestException("Choose a file to import.");
        if (length > CollectionImportLimits.MaxFileBytes)
            throw new ContentTooLargeException("The file is larger than 2 MB. Split it and import each part.");

        string text;
        using (var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            // The declared length was checked above; the read is capped too, so a body longer than
            // its declared length is refused rather than read whole. A file never decodes to more
            // characters than it has bytes, so the buffer is sized to the body, not to the cap.
            var cap = (int)length;
            var buffer = new char[cap + 1];
            var read = await reader.ReadBlockAsync(buffer, ct).ConfigureAwait(false);
            if (read > cap)
                throw new ContentTooLargeException("The file is larger than 2 MB. Split it and import each part.");
            text = new string(buffer, 0, read);
        }

        // The text list is read when asked for, or when no source is named and the file starts
        // with a counted card line, which no CSV header does (#322).
        List<(int Line, CollectionImportCells? Cells, string? Error, string Name, bool FinishGiven)> lines;
        if (source == CollectionTextList.Source || (source is null && CollectionTextList.LooksLikeText(text)))
        {
            source = CollectionTextList.Source;
            lines = [.. CollectionTextList.Read(text, CollectionImportLimits.MaxRows, ct).Select(r => (r.Line, r.Cells, r.Error, r.Name, r.FinishGiven))];
            if (lines.Count == 0)
                throw new InvalidRequestException("The list has no card lines.");
        }
        else
        {
            List<CsvRecord> records;
            using (var reader = new StringReader(text))
                records = CsvFile.Read(reader, CollectionImportLimits.MaxRows + 1, ct);
            if (records.Count == 0 || records[0].Error is not null)
                throw new InvalidRequestException("The file has no header row.");
            var format = CollectionImportFormat.For(records[0].Fields, source);
            source = format.Source;
            lines = [.. records.Skip(1).Select(record => Read(format, record))];
        }
        if (lines.Count > CollectionImportLimits.MaxRows)
            throw new InvalidRequestException("A file can have at most 5,000 card rows. Split it and import each part.");

        var rows = new List<CollectionImportRowDto>(lines.Count);
        // A name the catalogue lacks costs a scan of every name (the front-face match), so each
        // distinct name is looked up once per file.
        var names = new Dictionary<string, CardDefinition?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (line, cells, error, name, finishGiven) in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (cells is null)
            {
                rows.Add(Invalid(line, error!, name));
                continue;
            }
            var row = await MatchAsync(line, cells, finishGiven, names, ct).ConfigureAwait(false);
            if (!finishGiven)
            {
                var note = row.Finish == "nonfoil" ? CollectionTextList.NoFinish : $"Finish not given; counted as {row.Finish}.";
                row = row with
                {
                    FinishAssumed = true,
                    Reason = row.Status == "invalid" ? row.Reason
                        : row.Reason is null ? note : $"{row.Reason} {note}"
                };
            }
            rows.Add(row);
        }

        var newLocations = await FlagLocationsAsync(collectionId, owner, rows, ct).ConfigureAwait(false);
        var owned = await IncludeOwnedAsync(collectionId, rows, ct).ConfigureAwait(false);
        FlagTags(rows, owned);
        int Count(string status) => rows.Count(r => r.Status == status);
        var preview = new CollectionImportPreviewDto(source, Count("matched"), Count("ambiguous"), Count("unmatched"), Count("invalid"), [.. rows], newLocations);
        logger.LogInformation("Import preview ({Source}): {Rows} rows, {Matched} matched, {Ambiguous} ambiguous, {Unmatched} unmatched, {Invalid} invalid",
            preview.Source, rows.Count, preview.Matched, preview.Ambiguous, preview.Unmatched, preview.Invalid);
        return preview;
    }

    // What the commit would refuse for tags is refused here, on its line: a join past 20, and a new
    // finish that no line gives tags to on a row whose own list is past 20. An ambiguous row has no
    // printing to join by yet.
    private static void FlagTags(List<CollectionImportRowDto> rows, Dictionary<(string, string, string), CollectionCard> owned)
    {
        var held = new Dictionary<(string, string, string, string), string[]>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Status != "matched" || row.Tags is null)
                continue;
            var key = (row.Match!.ScryfallId, row.Language, row.Board, row.Finish);
            if (CollectionFinishData.JoinTags(held.GetValueOrDefault(key), row.Tags) is { } joined)
                held[key] = joined;
            else
                rows[i] = row with { Status = "invalid", Reason = $"With the lines above, this card would have more than 20 {row.Finish} tags. Remove some from this line." };
        }

        // A line awaiting its printing may be given any candidate, and its tags go with it.
        var retagged = held.Keys.ToHashSet();
        foreach (var row in rows.Where(r => r.Status == "ambiguous" && r.Tags is not null))
            retagged.UnionWith(row.Candidates.Select(c => (c.ScryfallId, row.Language, row.Board, row.Finish)));

        // A later line can be the one that states the tags, so this waits for every line.
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Status == "matched" && owned.TryGetValue((row.Match!.ScryfallId, row.Language, row.Board), out var card)
                && CollectionFinishData.Quantity(card, row.Finish) == 0
                && CollectionFinishData.InheritsTooMany(card, row.Finish, retagged.Contains((row.Match.ScryfallId, row.Language, row.Board, row.Finish))))
                rows[i] = row with
                {
                    Status = "invalid",
                    Reason = CollectionMetadataService.NewFinishTooManyTags(row.Match.Name, row.Finish, CollectionMetadataService.Tags(card.TagsJson).Length).Message,
                };
        }
    }

    // Use the commit's row identity. The user can still skip lines and change printings, so each
    // occurrence sees the same starting quantities, independent of other lines in the file.
    private async Task<Dictionary<(string, string, string), CollectionCard>> IncludeOwnedAsync(
        Guid collectionId, List<CollectionImportRowDto> rows, CancellationToken ct)
    {
        var offered = rows.Where(r => r.Status is "matched" or "ambiguous")
            .SelectMany(r => r.Match is { } match ? [match] : r.Candidates)
            .Select(p => p.ScryfallId).Distinct();
        var owned = new Dictionary<(string, string, string), CollectionCard>();
        // A preview can offer 12 times as many distinct printings as a commit. Keep each SQLite
        // parameter list within the same bound as the commit query.
        foreach (var ids in offered.Chunk(CollectionImportLimits.MaxRows))
        {
            var cards = await db.CollectionCards.AsNoTracking()
                .Where(c => c.CollectionId == collectionId && c.ScryfallId != null && ids.Contains(c.ScryfallId))
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var card in cards)
                owned.Add((card.ScryfallId!, card.Language, card.Board), card);
        }

        var none = new CollectionImportCounts(0, 0, 0);
        for (var i = 0; i < rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows[i];
            CollectionImportPrintingDto WithCounts(CollectionImportPrintingDto p) =>
                p with
                {
                    Owned = owned.TryGetValue((p.ScryfallId, row.Language, row.Board), out var held)
                        ? new(held.Quantity, held.QuantityFoil, held.QuantityEtched)
                        : none,
                };
            if (row.Status == "matched")
                rows[i] = row with { Match = WithCounts(row.Match!) };
            else if (row.Status == "ambiguous")
                rows[i] = row with { Candidates = [.. row.Candidates.Select(WithCounts)] };
        }
        return owned;
    }

    /// <summary>
    /// The location names this file would create, in the order the file first names them. A name that
    /// would take the owner past <see cref="StorageLocation.MaxPerUser"/> turns its rows invalid, so the
    /// user sees the limit before the commit refuses it.
    /// </summary>
    private async Task<string[]> FlagLocationsAsync(Guid collectionId, string owner, List<CollectionImportRowDto> rows, CancellationToken ct)
    {
        if (rows.Any(r => !string.IsNullOrWhiteSpace(r.Location)) && await IsWishlistAsync(collectionId, ct).ConfigureAwait(false))
        {
            for (var i = 0; i < rows.Count; i++)
                if (!string.IsNullOrWhiteSpace(rows[i].Location))
                    rows[i] = rows[i] with { Status = "invalid", Reason = StorageLocationService.WishlistDetail };
            return [];
        }
        // Like PlanAsync, take the first nonblank location per printing, language and board.
        // An unresolved printing cannot claim a slot until the user chooses it.
        if (!rows.Any(r => r.Match is not null && !string.IsNullOrWhiteSpace(r.Location)))
            return [];
        var known = (await db.StorageLocations.AsNoTracking().Where(l => l.UserId == owner).Select(l => l.Name).ToListAsync(ct).ConfigureAwait(false)).ToHashSet(StorageLocationNames.Comparer);
        var created = new List<string>();
        var assigned = new HashSet<(string, string, string)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Match is null || string.IsNullOrWhiteSpace(row.Location))
                continue;
            var key = (row.Match.ScryfallId, row.Language, row.Board);
            var name = row.Location.Trim();
            if (assigned.Contains(key))
                continue;
            if (!known.Contains(name))
            {
                if (known.Count >= StorageLocation.MaxPerUser)
                {
                    rows[i] = row with { Status = "invalid", Reason = StorageLocationNames.CapDetail };
                    continue;
                }
                known.Add(name);
                created.Add(name);
            }
            assigned.Add(key);
        }
        return [.. created];
    }

    private Task<bool> IsWishlistAsync(Guid collectionId, CancellationToken ct) =>
        db.Collections.AnyAsync(c => c.Id == collectionId && c.Kind == CollectionKinds.Wishlist, ct);

    private static string Cap(string? value) => value is null ? "" : value.Length <= MaxCell ? value : value[..MaxCell];

    private static CollectionImportRowDto Invalid(int line, string reason, string name = "") =>
        new(line, "invalid", reason, Cap(name), null, null, "nonfoil", 0, "en", null, null, null, []);

    // One CSV row read through its source's columns: its cells, or why it cannot be imported.
    private static (int Line, CollectionImportCells? Cells, string? Error, string Name, bool FinishGiven) Read(CollectionImportFormat format, CsvRecord record)
    {
        if (record.Error is not null)
            return (record.Line, null, record.Error, "", true);
        if (record.Fields.Length != format.Width)
            return (record.Line, null, $"The row has {record.Fields.Length} columns; the header has {format.Width}.", "", true);
        var cells = format.Read(record.Fields, out var error);
        return (record.Line, cells, error, cells is null ? format.Name(record.Fields) : "", format.HasFinishColumn);
    }

    private async Task<CollectionImportRowDto> MatchAsync(
        int line, CollectionImportCells cells, bool finishGiven, Dictionary<string, CardDefinition?> names, CancellationToken ct)
    {
        CollectionImportRowDto Row(
            string status,
            string? reason,
            string finish,
            string? oracleId,
            CollectionImportPrintingDto? match,
            CollectionImportPrintingDto[] candidates) =>
            new(
                line,
                status,
                reason,
                Cap(cells.Name),
                cells.SetCode is { } s ? Cap(s) : null,
                cells.CollectorNumber is { } n ? Cap(n) : null,
                finish,
                cells.Quantity,
                cells.Language,
                cells.Condition,
                oracleId,
                match,
                candidates,
                cells.Board,
                cells.PurchasePrice,
                cells.Currency,
                cells.Tags,
                cells.Notes,
                cells.Location);

        // Only an omitted finish follows the collection order (nonfoil, foil, etched): the first one
        // any of the printings has. With none, keep the parser's default so an empty list still fails.
        string FinishAmong(params IReadOnlyList<string>?[] offered) =>
            finishGiven
                ? cells.Finish
                : CollectionFinishData.Finishes.FirstOrDefault(f => offered.Any(o => CollectionService.PrintingFinishError(o, f) is null)) ?? cells.Finish;

        // Check a resolved printing against its own finishes, never the name's default.
        CollectionImportRowDto Matched(CardDefinition definition, PrintingDto? printing, string scryfallId, IReadOnlyList<string>? finishes)
        {
            var finish = FinishAmong(finishes);
            return CollectionService.PrintingFinishError(finishes, finish) is { } error
                ? Invalid(line, error, cells.Name)
                : Row("matched", null, finish, definition.OracleId, Printing(definition, printing, scryfallId), []);
        }

        // The Scryfall id names one English printing. Other languages have ids of their own that
        // the catalogue does not hold, so those rows fall through to the name, set and number.
        // A digital printing is found here too, though no printing list offers it (#529).
        if (CardId.TryParse(cells.ScryfallId, out var id)
            && await cards.GetLocalByScryfallIdAsync(CardId.Canonical(id), ct).ConfigureAwait(false) is { } pinned)
        {
            var printing = await cards.GetLocalPrintingAsync(CardId.Canonical(id), ct).ConfigureAwait(false);
            return Matched(pinned, printing, CardId.Canonical(id), pinned.Finishes);
        }

        if (cells.Name.Length > 0 && !names.ContainsKey(cells.Name))
            names[cells.Name] = await cards.GetLocalByNameAsync(cells.Name, ct).ConfigureAwait(false);
        if (names.GetValueOrDefault(cells.Name) is not { } card)
            return Row("unmatched", "No card has this name.", cells.Finish, null, null, []);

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
            return Matched(card, exact[0], exact[0].ScryfallId, exact[0].Finishes);
        var options = exact.Length > 1 ? exact : inSet.Length > 0 ? inSet : printings;
        // Without a collector number exact is inSet, so more than one in the set lands here too.
        var reason = exact.Length > 1 ? "Choose which printing."
            : inSet.Length > 0 ? "No printing in that set has this collector number. Choose one."
            : cells.SetCode is not null || cells.SetName is not null ? "No printing in that set. Choose one."
            : "Choose which printing.";
        // Offer only printings the commit accepts with the row's finish, and filter before the cap so
        // a fitting printing past it is still offered.
        var offeredFinish = FinishAmong([.. options.Select(p => p.Finishes)]);
        var fitting = options.Where(p => CollectionService.PrintingFinishError(p.Finishes, offeredFinish) is null).ToArray();
        if (fitting.Length == 0 && options.Length > 0)
            return Invalid(line, CollectionService.PrintingFinishError(options[0].Finishes, offeredFinish)!, cells.Name);
        var candidates = fitting.Take(CollectionImportLimits.MaxCandidates).Select(p => Printing(card, p, p.ScryfallId));
        return Row("ambiguous", reason, offeredFinish, card.OracleId, null, [.. candidates]);
    }

    private static CollectionImportPrintingDto Printing(CardDefinition card, PrintingDto? printing, string scryfallId) =>
        new(scryfallId, card.OracleId, card.Name, printing?.SetCode ?? card.SetCode ?? "", printing?.SetName ?? "",
            printing?.CollectorNumber ?? card.CollectorNumber, printing?.ImageUriSmall ?? card.ImageUriSmall);

    // A commit line's tags are stored the way the metadata path stores them: trimmed, no blanks, no
    // case-insensitive duplicates, sorted. No tags left means the file stated none.
    private static string[]? FileTags(string[]? tags) =>
        tags is null || CollectionMetadataService.NormalizeTags(tags) is not { Length: > 0 } normalised ? null : normalised;

    /// <summary>
    /// Checks a commit's lines against the catalogue and groups them by printing and language.
    /// Runs before the write so the Undo snapshot can cover exactly the cards the import touches.
    /// </summary>
    public async Task<Plan> PlanAsync(Guid collectionId, string owner, CollectionImportRequest request, CancellationToken ct)
    {
        await OwnCollectionAsync(collectionId, owner, ct).ConfigureAwait(false);
        var groups = new Dictionary<(string, string, string), Group>();
        var refused = new List<(RefusedImportLine Line, string Message)>();
        // The lines behind each finish of each group, for the tag check, which needs them all.
        var sent = new Dictionary<((string, string, string) Key, string Finish), List<int>>();
        foreach (var (index, line) in request.Lines.Index())
        {
            ct.ThrowIfCancellationRequested();
            var scryfallId = CardId.Normalize(line.ScryfallId)!;
            var language = CollectionMetadataService.NormalizeLanguage(line.Language);
            if (!groups.TryGetValue((scryfallId, language, line.Board), out var group))
            {
                var card = await cards.GetLocalByScryfallIdAsync(scryfallId, ct).ConfigureAwait(false)
                    ?? throw new InvalidRequestException("A card in the import is not in the catalogue. Preview the file again.");
                groups[(scryfallId, language, line.Board)] = group = new Group(scryfallId, language, line.Board, card, []);
            }
            // Every line is checked before the refusal, so one answer names them all (#1023).
            if (CollectionService.PrintingFinishError(group.Card.Finishes, line.Finish) is not null)
            {
                // A commit covers many cards, so the refusal names this one, from the catalogue.
                refused.Add((new(index, scryfallId, line.Finish, group.Card.Finishes!, RefusedImportReasons.Finish),
                    $"{group.Card.Name} ({group.Card.SetCode?.ToUpperInvariant()} {group.Card.CollectorNumber}) doesn't come in {line.Finish}."));
                continue;
            }
            var slot = ((scryfallId, language, line.Board), line.Finish);
            if (!sent.TryGetValue(slot, out var lines))
                sent[slot] = lines = [];
            lines.Add(index);
            if (line.Seen is { } seen)
                group.Seen.Add(new(line.Board, seen.Nonfoil, seen.Foil, seen.Etched));
            var finish = group.Finishes.GetValueOrDefault(line.Finish) ?? new Finish(0, null, null, null, null);
            if (finish.Quantity + line.Quantity > CollectionImportLimits.MaxCopies)
                throw new InvalidRequestException("One finish of a printing can hold at most 9,999 copies.");
            // The tags of every line join (#1055); of each other detail the first one stated wins,
            // as a row holds one of each per finish.
            var tags = FileTags(line.Tags) is not { } stated ? finish.Tags
                : CollectionFinishData.JoinTags(finish.Tags, stated)
                    ?? throw CollectionMetadataService.TooManyFileTags(group.Card.Name, line.Finish);
            group.Finishes[line.Finish] = new Finish(finish.Quantity + line.Quantity, finish.Condition ?? line.Condition,
                finish.PurchasePrice ?? line.PurchasePrice, finish.Currency ?? line.Currency, tags);
            // The full CSV writes the card's one note on every finish line; the line rule (#972)
            // keeps it once, and the new lines of a different note join it.
            group.Notes = JoinNote(group.Notes, line.Notes, group.Card);
            group.Location ??= string.IsNullOrWhiteSpace(line.Location) ? null : line.Location.Trim();
        }
        refused.AddRange(await TagRefusalsAsync(collectionId, groups, sent, ct).ConfigureAwait(false));
        // One line keeps the sentence the client already reads.
        if (refused.Count != 0)
        {
            var inOrder = refused.OrderBy(r => r.Line.Index).ToArray();
            throw new RefusedImportLinesException(
                inOrder.Length == 1 ? inOrder[0].Message : $"{inOrder.Length} lines can't be imported. First: {inOrder[0].Message}",
                [.. inOrder.Take(CollectionImportLimits.MaxRefusedLines).Select(r => r.Line)], inOrder.Length);
        }
        if (groups.Values.Any(g => g.Seen.Count != 0))
            CollectionService.ForgetStoredRows(db, collectionId);
        return new Plan(collectionId, [.. groups.Values]);
    }

    // Every line of a finish the write would refuse for the row's tags (#1070), by the rule
    // ApplyOnceAsync checks again inside the transaction. A row that does not exist has no tags.
    private async Task<List<(RefusedImportLine Line, string Message)>> TagRefusalsAsync(
        Guid collectionId, Dictionary<(string, string, string), Group> groups,
        Dictionary<((string, string, string) Key, string Finish), List<int>> sent, CancellationToken ct)
    {
        var ids = groups.Values.Select(g => g.ScryfallId).Distinct().ToArray();
        var existing = (await db.CollectionCards.AsNoTracking()
                .Where(c => c.CollectionId == collectionId && c.ScryfallId != null && ids.Contains(c.ScryfallId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(c => (c.ScryfallId!, c.Language, c.Board));
        var refused = new List<(RefusedImportLine, string)>();
        foreach (var ((key, finish), lines) in sent)
        {
            var group = groups[key];
            if (!existing.TryGetValue(key, out var row) || CollectionFinishData.Quantity(row, finish) != 0
                || !CollectionFinishData.InheritsTooMany(row, finish, group.Finishes[finish].Tags is not null))
                continue;
            var message = CollectionMetadataService.NewFinishTooManyTags(group.Card.Name, finish, CollectionMetadataService.Tags(row.TagsJson).Length).Message;
            refused.AddRange(lines.Select(index =>
                (new RefusedImportLine(index, group.ScryfallId, finish, group.Card.Finishes ?? [], RefusedImportReasons.Tags), message)));
        }
        return refused;
    }

    private static string? JoinNote(string? note, string? addition, CardDefinition card) =>
        CollectionMetadataService.TryMergeNote(note, addition, out var merged) ? merged : throw CollectionMetadataService.NoteTooLong(card.Name);

    // The owner's location for each name the plan states, matched without case. A name that is new
    // is added to the context here and saved with the rows, so a failed import leaves no location.
    private async Task<Dictionary<string, Guid>> ResolveLocationsAsync(string owner, Group[] groups, DateTime now, CancellationToken ct)
    {
        var named = groups.Select(g => g.Location).OfType<string>().Distinct(StorageLocationNames.Comparer).ToArray();
        var known = new Dictionary<string, Guid>(StorageLocationNames.Comparer);
        if (named.Length == 0)
            return known;
        foreach (var location in await db.StorageLocations.AsNoTracking().Where(l => l.UserId == owner).ToListAsync(ct).ConfigureAwait(false))
            known[location.Name] = location.Id;
        var fresh = named.Where(n => !known.ContainsKey(n)).ToArray();
        if (known.Count + fresh.Length > StorageLocation.MaxPerUser)
            throw new InvalidResourceStateException(StorageLocationNames.CapDetail);
        foreach (var name in fresh)
        {
            var location = new StorageLocation { UserId = owner, Name = name, CreatedAt = now };
            db.StorageLocations.Add(location);
            known[name] = location.Id;
        }
        return known;
    }

    /// <summary>
    /// Writes a plan in one save. Each printing, language and finish the plan names is set to the
    /// plan's count, which makes the import idempotent; finishes and cards the file does not name
    /// are left alone. Rows are created on the line's board (main unless the full CSV names one).
    /// The plan's note joins the row's note by the line rule (#972), so a retry adds nothing.
    /// </summary>
    public async Task<CollectionImportResultDto> ApplyAsync(Plan plan, string owner, CancellationToken ct)
    {
        try
        {
            return await ApplyOnceAsync(plan, owner, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException) when (db.ChangeTracker.Entries<StorageLocation>().Any(e => e.State == EntityState.Added))
        {
            // Another request made one of the new names first and won the unique index. Nothing was
            // saved, so read again: the name is now the winner's, and the rows go to it.
            db.ChangeTracker.Clear();
            return await ApplyOnceAsync(plan, owner, ct).ConfigureAwait(false);
        }
    }

    private async Task<CollectionImportResultDto> ApplyOnceAsync(Plan plan, string owner, CancellationToken ct)
    {
        var collection = await db.Collections.FirstAsync(c => c.Id == plan.CollectionId && c.UserId == owner, ct).ConfigureAwait(false);
        if (collection.Kind == CollectionKinds.Wishlist && plan.Groups.Any(g => g.Location is not null))
            throw new InvalidRequestException(StorageLocationService.WishlistDetail);
        var ids = plan.Groups.Select(g => g.ScryfallId).Distinct().ToArray();
        var existing = (await db.CollectionCards
                .Where(c => c.CollectionId == plan.CollectionId && c.ScryfallId != null && ids.Contains(c.ScryfallId))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(c => (c.ScryfallId!, c.Language, c.Board));
        // Check the entire file inside the Undo transaction before staging even a location.
        // As in IncludeOwnedAsync, an absent printing on this board has zero of every finish.
        foreach (var group in plan.Groups)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var seen in group.Seen)
            {
                var current = existing.GetValueOrDefault((group.ScryfallId, group.Language, group.Board))
                    ?? new CollectionCard { Board = group.Board, Quantity = 0 };
                CollectionService.CheckSeen(current, seen, "Preview the file again.");
            }
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var locations = await ResolveLocationsAsync(owner, plan.Groups, now, ct).ConfigureAwait(false);
        int created = 0, updated = 0, unchanged = 0;
        foreach (var group in plan.Groups)
        {
            ct.ThrowIfCancellationRequested();
            var isNew = !existing.TryGetValue((group.ScryfallId, group.Language, group.Board), out var row);
            row ??= new CollectionCard(plan.CollectionId, group.Card.OracleId, group.ScryfallId, quantity: 0)
            {
                Language = group.Language,
                Board = group.Board,
                AddedAt = now,
                PriceUsdAtAdd = group.Card.Prices.Usd,
                PriceUsdFoilAtAdd = group.Card.Prices.UsdFoil,
                PriceUsdEtchedAtAdd = group.Card.Prices.UsdEtched,
            };
            var before = CollectionFinishData.Finishes.ToDictionary(f => f, f => CollectionFinishData.Quantity(row, f));
            var (metadataBefore, notesBefore, locationBefore) = (row.FinishMetadataJson, row.Notes, row.StorageLocationId);
            if (group.Location is { } locationName)
                row.StorageLocationId = locations[locationName];
            foreach (var (finish, value) in group.Finishes)
                CollectionFinishData.SetQuantity(row, finish, value.Quantity);
            int Added(string finish) => before[finish] == 0 ? CollectionFinishData.Quantity(row, finish) : 0;
            var retagged = group.Finishes.Where(f => f.Value.Tags is not null).Select(f => f.Key).ToArray();
            if (CollectionFinishData.Initialize(row, Added("nonfoil"), Added("foil"), Added("etched"), group.Card, now, retagged) is { } full)
                throw CollectionMetadataService.NewFinishTooManyTags(group.Card.Name, full, CollectionMetadataService.Tags(row.TagsJson).Length);
            // A detail the file states sets that finish's value, as the count does; one it leaves
            // empty keeps the row's own. Price and date at add stay the import's own.
            foreach (var (finish, value) in group.Finishes)
            {
                var stored = CollectionFinishData.Read(row, finish);
                var tags = value.Tags is { } fileTags && !fileTags.SequenceEqual(stored.Tags ?? []) ? fileTags : stored.Tags;
                var stated = stored with
                {
                    Condition = value.Condition ?? stored.Condition,
                    PurchasePrice = value.PurchasePrice ?? stored.PurchasePrice,
                    Currency = value.Currency ?? stored.Currency,
                    Tags = tags,
                };
                if (stated != stored)
                    CollectionFinishData.Write(row, finish, stated);
            }
            row.Notes = JoinNote(row.Notes, group.Notes, group.Card);

            int Delta(string finish) => CollectionFinishData.Quantity(row, finish) - before[finish];
            if (isNew)
            {
                db.CollectionCards.Add(row);
                created++;
            }
            else if (Delta("nonfoil") == 0 && Delta("foil") == 0 && Delta("etched") == 0 && row.FinishMetadataJson == metadataBefore && row.Notes == notesBefore
                && row.StorageLocationId == locationBefore)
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

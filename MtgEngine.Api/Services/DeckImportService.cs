using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

public sealed class DeckImportService(
    ICardLookup cards,
    ICollectionService decks,
    MtgEngineDbContext db,
    DeckImportLookupBudget liveLookups)
{
    /// <summary>
    /// Copies one import may add, summed over its lines. A cube is 720; anything past this
    /// is not a deck list (#28).
    /// </summary>
    internal const int MaxCopies = 1_000;

    public Task<ImportDeckResult> ImportAsync(string userId, ImportDeckRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new InvalidRequestException(string.IsNullOrWhiteSpace(request.Url)
                ? "Paste the list or choose a file."
                : "Paste the list or choose a file. Importing from a web address was removed.");
        var format = Normalize(request.Format);
        return ImportAsync(userId, request.Name, format, DeckListParser.Parse(request.Text, GuessSideboard(format), ct), ct);
    }

    public async Task<ImportDeckResult> ImportFileAsync(
        string userId, Stream? file, long length, string? fileName, string? name, string? format, CancellationToken ct)
    {
        var text = await ImportFile.ReadAsync(file, length, ct);
        format = Normalize(format);
        var list = Path.GetExtension(fileName)?.ToLowerInvariant() switch
        {
            ".dek" => DeckListParser.Mtgo(text, ct),
            ".csv" => DeckListParser.Csv(text, ct),
            ".txt" or "" or null => DeckListParser.Parse(text, GuessSideboard(format), ct),
            _ => throw new InvalidRequestException("Choose a text, .dek or .csv file."),
        };
        return await ImportAsync(userId, name, format, list, ct);
    }

    // A format key in any case is the same format; a blank one is none.
    private static string? Normalize(string? format) =>
        string.IsNullOrWhiteSpace(format) ? null : format.Trim().ToLowerInvariant();

    private static bool GuessSideboard(string? format) => !CollectionService.HasCommanders(format);

    // The usual printing with the line's finish, else the usual one. A line that names no finish
    // asks for nonfoil, so a foil-only promo does not turn a plain list into foil copies.
    private static PrintingDto? Choose(PrintingDto[] choices, string finish) =>
        UsualPrinting.Order([.. choices.Where(p => CollectionService.PrintingFinishError(p.Finishes, finish) is null)])
            .FirstOrDefault() ?? UsualPrinting.Order(choices).FirstOrDefault();

    private async Task<ImportDeckResult> ImportAsync(
        string userId, string? name, string? format, DeckListParser.ParseResult list, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (list.Lines.Count == 0)
            throw new InvalidRequestException("The list has no card lines.");
        if (list.Lines.Where(l => l.Error is null).Sum(l => l.Cells!.Quantity) > MaxCopies)
            throw new InvalidRequestException("A deck import is limited to 1,000 cards.");
        await cards.RequireReadyAsync(ct);

        var deckFormat = format ?? list.DetectedFormat;
        var issues = new List<DeckImportIssue>();
        var unresolved = new List<string>();
        var commanders = new List<string>(2);
        var adds = new List<PreparedCardAdd>();
        var display = new Dictionary<(string Oracle, string? Printing), CardDefinition?>();
        var names = new Dictionary<string, (CardDefinition? Card, string? Suggestion, bool Failed)>(StringComparer.OrdinalIgnoreCase);
        // Also remembers that a live call failed.
        var editions = new ImportFile.PrintingSearch(cards);
        var remaining = liveLookups.PerImport;
        foreach (var line in list.Lines)
        {
            ct.ThrowIfCancellationRequested();
            void Report(string reason, string? suggestion = null) => issues.Add(new(line.Number, line.Text, reason, suggestion));
            void Skip(string reason, string? suggestion = null)
            {
                Report(reason, suggestion);
                unresolved.Add(reason is "unmatched" or "nameUnchecked" && line.Cells is { } c
                    ? DeckHistory.Label($"{c.Quantity}x {c.Name}")! : line.Text);
            }

            if (line.Error is { } error)
            {
                Skip(error);
                continue;
            }

            var cells = line.Cells!;
            // "Hazmat Suit (Used)": where the whole text is a card's name, the parenthesis is no set code.
            if (cells is { SetCode: { } code, CollectorNumber: null }
                && await cards.GetLocalByNameAsync($"{cells.Name} ({code})", ct) is { } whole)
                cells = cells with { Name = whole.Name, SetCode = null };
            string? pin = CardId.TryParse(cells.ScryfallId, out var id) ? CardId.Canonical(id) : null;
            var pinned = pin is null ? null : await cards.GetLocalByScryfallIdAsync(pin, ct);
            var card = pinned;
            var finishes = pinned?.Finishes;
            var searchFailed = false;
            var namesPrinting = false;
            if (card is null)
            {
                // Only a local miss spends either allowance. Never send a file-sized name
                // to the live API, and look up each distinct name at most once per list.
                if (cells.Name.Length is 0 or > 200)
                {
                    Skip("invalid");
                    continue;
                }
                if (!names.TryGetValue(cells.Name, out var match))
                {
                    card = await cards.GetLocalByNameAsync(cells.Name, ct);
                    ct.ThrowIfCancellationRequested();
                    match = (card, null, false);
                    if (card is null && CardQuery.HasLetterOrDigit(cells.Name))
                    {
                        if (editions.Failed)
                        {
                            match = await cards.ResolveNameAsync(cells.Name, ct, storedOnly: true);
                        }
                        else if (remaining > 0 && liveLookups.TryTake())
                        {
                            remaining--;
                            match = await cards.ResolveNameAsync(cells.Name, ct);
                            editions.Failed = match.Failed;
                        }
                        else
                        {
                            // Past an allowance nobody asked, so it is no miss. It is no failure either.
                            match = (null, null, true);
                        }
                    }
                    names.Add(cells.Name, match);
                }
                card = match.Card;
                if (card is null)
                {
                    Skip(match is { Failed: true, Suggestion: null } ? "nameUnchecked" : "unmatched", match.Suggestion);
                    continue;
                }

                var printings = await editions.GetAsync(card.OracleId, ct);
                var requested = cells.SetCode is not null || cells.SetName is not null || cells.CollectorNumber is not null;
                // With the search failed the card is still added, without a printing: it is known.
                searchFailed = printings is null;
                namesPrinting = requested || line.CatId is not null || cells.ScryfallId is not null;
                printings ??= [];
                var choices = requested ? ImportFile.Match(cells, printings).Exact : printings;
                // A partial specification leaves a choice, and so does the default for a printing
                // that does not exist. Both prefer a printing that has the line's finish.
                var printing = line.CatId is { } catId
                    ? printings.FirstOrDefault(p => p.Prices?.MtgoId == catId)
                    : cells.ScryfallId is not null && !requested ? null : Choose(choices, cells.Finish);
                if (!searchFailed && printing is null && namesPrinting)
                    Report("printingFallback");
                printing ??= Choose(printings, cells.Finish);
                pin = printing?.ScryfallId;
                // Even a live-only printing carries its own price and pictures in this answer.
                pinned = printing is null ? null : CardParser.WithPrinting(card, printing);
                finishes = pinned?.Finishes ?? card.Finishes;
            }

            var finish = ImportFile.FinishAmong(cells, line.FinishGiven, finishes);
            if (CollectionService.PrintingFinishError(finishes, finish) is not null)
            {
                // With the search failed, another printing may well have this finish.
                Skip(searchFailed ? "finishUnchecked" : RefusedImportReasons.Finish);
                continue;
            }
            // Said only of a line that is added: a skipped line has its own code.
            if (searchFailed && namesPrinting)
                Report(ImportFile.PrintingUnavailable);

            var commander = cells.Board == "commander";
            if (commander && !CollectionService.HasCommanders(deckFormat))
                Report("commanderNotAllowed");
            else if (commander && !commanders.Contains(card.OracleId))
            {
                if (commanders.Count < 2)
                    commanders.Add(card.OracleId);
                else
                    Report("extraCommander");
            }
            var request = new AddCardToCollectionRequest(
                card.OracleId,
                pin,
                finish == "nonfoil" ? cells.Quantity : 0,
                finish == "foil" ? cells.Quantity : 0,
                Board: commander ? "main" : cells.Board,
                Language: cells.Language,
                QuantityEtched: finish == "etched" ? cells.Quantity : 0);
            if (line.Guessed)
                Report("sideboardGuess");
            adds.Add(new PreparedCardAdd(request, pinned, pinned ?? card));
            display[(card.OracleId, pin)] = pinned ?? card;
        }

        // Everything is resolved, so the write lock covers the inserts and the response read.
        var create = new CreateDeckRequest(
            string.IsNullOrWhiteSpace(name) ? list.DeckName ?? "Imported Deck" : name.Trim(),
            Format: deckFormat,
            CommanderOracleId: commanders.ElementAtOrDefault(0),
            SecondaryCommanderOracleId: commanders.ElementAtOrDefault(1));
        ct.ThrowIfCancellationRequested();
        using var action = new DeckHistory(DeckChange.Import);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var deckId = await decks.CreateDeckWithCardsAsync(userId, create, adds, ct);
        var full = await CollectionService.ReadDeckAsync(
            db,
            deckId,
            userId,
            (row, _) => Task.FromResult(display[(row.OracleId, row.ScryfallId)]),
            ct) ?? throw new ResourceNotFoundException("Deck not found");
        await tx.CommitAsync(ct);
        return new ImportDeckResult(full, adds.Count, list.Lines.Count, unresolved, issues);
    }
}

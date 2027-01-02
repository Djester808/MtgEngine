using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Mapping;
using MtgEngine.Domain.Models;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Services;

/// <summary>A fallback supplies display details, never a missing pin's price. Category ids belong to the new deck.</summary>
public sealed record PreparedCardAdd(AddCardToCollectionRequest Request, CardDefinition? Pinned, CardDefinition? Display, Guid[]? CategoryIds = null);

/// <summary>Server-generated identity and categories for a public copy. Never bound from a request.</summary>
public sealed record DeckCopySeed(Guid Id, IReadOnlyCollection<DeckCategory> Categories);

// The token is required on these interfaces, not optional: CA2016 cannot see a call inside a
// lambda that has no token of its own (the undo runner's), so only the compiler catches an omission.
public interface ICollectionReader
{
    Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct);
}

public interface ICollectionService : ICollectionReader
{
    // Collections (IsDeck = false only)
    Task<CollectionDto[]> GetUserCollectionsAsync(string userId, CancellationToken ct);

    /// <summary>
    /// Every oracle id the user owns a copy of, across all their collections. Decks are
    /// excluded: a card being *in* a deck is not evidence of owning it, which is the
    /// whole point of the caller's question.
    /// </summary>
    Task<string[]> GetOwnedOracleIdsAsync(string userId, CancellationToken ct);
    Task<CollectionDetailDto> CreateCollectionAsync(string userId, CreateCollectionRequest request, CancellationToken ct);
    Task<CollectionDetailDto> UpdateCollectionAsync(Guid collectionId, string userId, UpdateCollectionRequest request, CancellationToken ct);
    Task<bool> DeleteCollectionAsync(Guid collectionId, string userId, CancellationToken ct);

    // Shared card management (used by both collections and decks).
    // Created distinguishes a new row (201) from an increment of an existing one (200).
    Task<(CollectionCardDto Card, bool Created)> AddCardToCollectionAsync(
        Guid collectionId,
        string userId,
        AddCardToCollectionRequest request,
        CancellationToken ct);
    Task<PreparedCardAdd> PrepareAddAsync(AddCardToCollectionRequest request, CancellationToken ct);
    /// <summary>For a deck add the caller must already have an open write transaction.</summary>
    Task<(CollectionCardDto Card, bool Created)> AddPreparedCardAsync(
        Guid collectionId, string userId, PreparedCardAdd add, CancellationToken ct);
    // Resolve catalogue data first. The returned write re-reads the rows inside the caller's undo transaction.
    Task<Func<Task<CardUpdateDto>>> PrepareUpdateAsync(
        Guid collectionId, Guid cardId, string userId, UpdateCollectionCardRequest request, CancellationToken ct);
    Task<Func<Task<DeckBulkResultDto>>> PrepareDeckEditAsync(Guid deckId, string userId, DeckBulkRequest request, CancellationToken ct);
    Task<Func<Task<MoveCardResultDto>>> PrepareMoveAsync(
        Guid collectionId, Guid cardId, string userId, MoveCardRequest request, CancellationToken ct);
    Task<bool> RemoveCardFromCollectionAsync(Guid collectionId, Guid cardId, string userId, SeenCollectionCard? seen, CancellationToken ct);

    /// <summary>Atomically exchanges one main-board copy, preserving the remaining copies.</summary>
    Task<bool> ReplaceCardCopiesAsync(Guid deckId, string userId, string outOracleId,
        AddCardToCollectionRequest incoming, CancellationToken ct) =>
        throw new NotSupportedException("This collection provider does not support atomic swaps.");

    /// <summary>Moves several whole card rows to another collection in one request.</summary>
    Task<MoveCardsResultDto> MoveCardsAsync(
        Guid collectionId, string userId, MoveCardsRequest request, CancellationToken ct);

    /// <summary>Folds every card of one collection into another, optionally deleting the emptied source.</summary>
    Task<MergeCollectionsResultDto> MergeCollectionsAsync(
        Guid targetCollectionId, string userId, MergeCollectionsRequest request, CancellationToken ct);

    // Decks (IsDeck = true)
    Task<DeckDto[]> GetUserDecksAsync(string userId, CancellationToken ct);
    Task<DeckDetailDto?> GetDeckAsync(Guid deckId, string userId, CancellationToken ct);
    Task<DeckDetailDto> CreateDeckAsync(string userId, CreateDeckRequest request, CancellationToken ct);
    /// <summary>A new deck and its rows, events and one history entry, written in one save (#128).</summary>
    Task<Guid> CreateDeckWithCardsAsync(string userId, CreateDeckRequest request, IReadOnlyList<PreparedCardAdd> adds, DeckCopySeed? copy, CancellationToken ct);
    Task<DeckDetailDto> UpdateDeckAsync(Guid deckId, string userId, UpdateDeckRequest request, CancellationToken ct);
    Task<bool> DeleteDeckAsync(Guid deckId, string userId, CancellationToken ct);

    /// <summary>
    /// Recheck <see cref="DeckDetailDto.Legality"/> after a card edit without returning every card.
    /// Null for an absent or unsupported format. Oathbreaker checks only the card pool.
    /// An unknown or unowned deck throws <see cref="ResourceNotFoundException"/>.
    /// </summary>
    Task<DeckLegalityDto?> GetDeckLegalityAsync(Guid deckId, string userId, CancellationToken ct);
}

public sealed class CollectionService : ICollectionService
{
    private const string PrintingConflict = "That printing is already saved under a different card.";
    private const string BulkRemovalConflict = "Some cards changed. Reload and try again.";
    private readonly MtgEngineDbContext _context;
    private readonly ICardLookup _scryfallService;
    private readonly ICardHistoryService _history;
    private readonly string _imageHost;

    public CollectionService(
        MtgEngineDbContext context,
        ICardLookup scryfallService,
        ICardHistoryService history,
        IOptions<ScryfallImageOptions>? images = null)
    {
        _imageHost = images?.Value.ImageHost ?? ScryfallImageOptions.DefaultHost;
        _context = context;
        _scryfallService = scryfallService;
        _history = history;
    }

    /// <summary>
    /// The client sends the stored cover back with a rename, and it may predate the host rule,
    /// so only a changed address has to be on the image host.
    /// </summary>
    private void RequireCover(string? requested, string? stored)
    {
        if (requested != stored && !HttpUrlAttribute.IsCover(requested, _imageHost))
            throw new InvalidRequestException("CoverUri must be an HTTPS URL on the Scryfall image host.");
    }

    // ---- Collections ----

    public async Task<CollectionDto[]> GetUserCollectionsAsync(string userId, CancellationToken ct = default)
    {
        var collections = await _context.Collections
            .Where(c => c.UserId == userId && !c.IsDeck)
            .OrderByDescending(c => c.UpdatedAt)
            .Select(c => new CollectionDto
            {
                Id = c.Id,
                Name = c.Name,
                Description = c.Description,
                CoverUri = c.CoverUri,
                CardCount = c.Cards.Sum(cc => cc.Quantity + cc.QuantityFoil + cc.QuantityEtched),
                Kind = c.Kind,
                CreatedAt = c.CreatedAt,
                UpdatedAt = c.UpdatedAt
            })
            .ToArrayAsync(ct);

        return collections;
    }

    public async Task<string[]> GetOwnedOracleIdsAsync(string userId, CancellationToken ct = default)
    {
        // A row with no copies left (quantity and foil both zero) is a placeholder, not
        // ownership — the deck grid would otherwise show those cards as owned.
        return await _context.CollectionCards
            .Where(cc => cc.Collection.UserId == userId
                && !cc.Collection.IsDeck
                && cc.Collection.Kind != CollectionKinds.Wishlist
                && cc.Quantity + cc.QuantityFoil + cc.QuantityEtched > 0)
            .Select(cc => cc.OracleId)
            .Distinct()
            .ToArrayAsync(ct);
    }

    public async Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct = default)
    {
        var collection = await _context.Collections
            .AsNoTracking()
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .Include(c => c.Cards)
            .FirstOrDefaultAsync(ct);

        if (collection == null)
            return null;

        var cards = new List<CollectionCardDto>();
        foreach (var card in collection.Cards)
        {
            var cardDef = await _scryfallService.ResolveForEntryAsync(card, ct);
            cards.Add(DomainMapper.ToDto(card, cardDef));
        }

        return new CollectionDetailDto
        {
            Id = collection.Id,
            Name = collection.Name,
            Description = collection.Description,
            CoverUri = collection.CoverUri,
            Kind = collection.Kind,
            CreatedAt = collection.CreatedAt,
            UpdatedAt = collection.UpdatedAt,
            Cards = [.. cards]
        };
    }

    public async Task<CollectionDetailDto> CreateCollectionAsync(string userId, CreateCollectionRequest request, CancellationToken ct = default)
    {
        var collection = new Collection(userId, request.Name, request.Description, isDeck: false, coverUri: request.CoverUri)
        {
            Kind = request.Kind ?? CollectionKinds.Collection
        };
        _context.Collections.Add(collection);
        await _context.SaveChangesAsync(ct);

        return Header(collection);
    }

    /// <summary>
    /// A collection's details without its cards. Rename and merge answer with this: the client
    /// refetches the page it shows, so resolving every card again would be a second full read
    /// whose result is thrown away (issue #27).
    /// </summary>
    private static CollectionDetailDto Header(Collection collection) => new()
    {
        Id = collection.Id,
        Name = collection.Name,
        Description = collection.Description,
        CoverUri = collection.CoverUri,
        Kind = collection.Kind,
        CreatedAt = collection.CreatedAt,
        UpdatedAt = collection.UpdatedAt,
        Cards = []
    };

    public async Task<CollectionDetailDto> UpdateCollectionAsync(
        Guid collectionId,
        string userId,
        UpdateCollectionRequest request,
        CancellationToken ct = default)
    {
        var collection = await _context.Collections
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Collection not found");

        collection.Name = request.Name;
        collection.Description = request.Description;
        RequireCover(request.CoverUri, collection.CoverUri);
        collection.CoverUri = request.CoverUri;
        collection.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(ct);

        return Header(collection);
    }

    public async Task<bool> DeleteCollectionAsync(Guid collectionId, string userId, CancellationToken ct = default)
    {
        var collection = await _context.Collections
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .FirstOrDefaultAsync(ct);

        if (collection == null)
            return false;

        await SoftDeleteAsync(collection, ct);
        return true;
    }

    /// <summary>
    /// Hides a collection or deck with its cards and forum discussion (the query filters in
    /// <see cref="MtgEngineDbContext"/>); nothing is removed until <see cref="DeletedCollectionPurge"/>
    /// runs. The cards are recorded as removed now, because that is what the owner did.
    /// </summary>
    private async Task SoftDeleteAsync(Collection collection, CancellationToken ct)
    {
        // The undo runner opens the transaction when it wraps this call; standing alone, this opens its own.
        await using var transaction = _context.Database.CurrentTransaction is null ? await _context.Database.BeginTransactionAsync(ct) : null;
        await RecordCardsLostWithCollectionAsync(collection, ct);
        collection.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Records a Removed event for every card in a collection that is about to be deleted.
    /// The cards go with it via cascade, so without this the copies simply vanish from
    /// history — and "which collection did I delete this out of" is the question the tab
    /// exists to answer. Events carry no foreign key to the collection precisely so they
    /// outlive it.
    /// </summary>
    private async Task RecordCardsLostWithCollectionAsync(Collection collection, CancellationToken ct)
    {
        var cards = await _context.CollectionCards
            .AsNoTracking()
            .Where(cc => cc.CollectionId == collection.Id)
            .ToListAsync(ct);

        foreach (var card in cards)
            _history.RecordFinishes(
                collection, card, CollectionCardEventType.Removed,
                -card.Quantity, -card.QuantityFoil, 0, 0, quantityEtchedDelta: -card.QuantityEtched, quantityEtchedAfter: 0);
    }

    // ---- Collection Cards ----

    /// <summary>
    /// The only board values the schema means. Anything else is normalized to main on
    /// write — the previous pass-through let values like "Main" or "commander" create
    /// rows that bypassed the per-printing unique index and every board filter (a data
    /// migration already had to repair such rows once).
    /// </summary>
    internal static string NormalizeBoard(string? board)
    {
        var b = board?.Trim().ToLowerInvariant();
        return b is "side" or "maybe" ? b : "main";
    }

    /// <summary>
    /// Refuses a write that puts copies in a finish the printing was never made in (#633). A write
    /// with no printing, or one the catalogue cannot read finishes for, is not checked. Nor is a
    /// deck: it lists cards to play, and every way a deck gets cards (search, suggestions, AI build,
    /// deck import, copies of shared decks) pins a default printing chosen without the finish in mind.
    /// </summary>
    private static void EnsurePrintingHasFinishes(CardDefinition? printing, int nonfoil, int foil, int etched)
    {
        foreach (var (finish, added) in new[] { ("nonfoil", nonfoil), ("foil", foil), ("etched", etched) })
        {
            if (added > 0 && PrintingFinishError(printing?.Finishes, finish) is { } error)
                throw new InvalidRequestException(error);
        }
    }

    // Add, edit and import share the same reason. Only null means the finishes are unknown.
    internal static string? PrintingFinishError(IReadOnlyList<string>? finishes, string finish) =>
        finishes is not null && !finishes.Contains(finish) ? $"This printing doesn't come in {finish}." : null;

    public async Task<(CollectionCardDto Card, bool Created)> AddCardToCollectionAsync(
        Guid collectionId,
        string userId,
        AddCardToCollectionRequest request, CancellationToken ct = default)
    {
        var isDeck = await _context.Collections.Where(c => c.Id == collectionId && c.UserId == userId)
            .Select(c => (bool?)c.IsDeck).SingleOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Collection not found");
        await StorageLocationService.EnsureCanFileAsync(_context, userId, collectionId, request.StorageLocationId, ct);
        var add = await PrepareAddAsync(request, ct);
        // A note that does not fit is refused after the counts are written, so it needs a transaction too.
        await using var addTx = (isDeck || !string.IsNullOrWhiteSpace(request.Notes)) && _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(ct) : null;
        using var step = addTx is null ? null : new DeckHistory.BatchStep(_context);
        var result = await AddPreparedCardAsync(collectionId, userId, add, ct);
        if (addTx is not null)
            await addTx.CommitAsync(ct);
        step?.Committed();
        return result;
    }

    public async Task<PreparedCardAdd> PrepareAddAsync(AddCardToCollectionRequest request, CancellationToken ct)
    {
        // Stored rows and catalog keys use one spelling, so any Guid form finds the same row.
        request = request with { OracleId = CardId.Normalize(request.OracleId), ScryfallId = CardId.Normalize(request.ScryfallId) };
        var pinned = request.ScryfallId is { } printing
            ? await _scryfallService.GetByScryfallIdAsync(printing, ct) : null;
        return new(request, pinned, await PrepareDisplayAsync(request.OracleId, pinned, null, ct));
    }

    // Keep the actual pin for finish and price checks. Only display data can fall back.
    private async Task<CardDefinition?> PrepareDisplayAsync(string oracle, CardDefinition? pinned,
        Dictionary<string, CardDefinition?>? defaults, CancellationToken ct)
    {
        if (pinned is not null && string.Equals(pinned.OracleId, oracle, StringComparison.OrdinalIgnoreCase))
            return pinned;
        if (defaults is not null && defaults.TryGetValue(oracle, out var cached))
            return cached;
        var fallback = await _scryfallService.GetByOracleIdAsync(oracle, ct);
        if (defaults is not null)
            defaults[oracle] = fallback;
        return fallback;
    }

    public async Task<(CollectionCardDto Card, bool Created)> AddPreparedCardAsync(
        Guid collectionId, string userId, PreparedCardAdd add, CancellationToken ct)
    {
        var (request, pinned, cardDef, _) = add;
        // Query under the writer lock even if an import still tracks the deck it created.
        var collection = await _context.Collections
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Collection not found");
        await StorageLocationService.EnsureCanFileAsync(_context, userId, collectionId, request.StorageLocationId, ct);
        if (!collection.IsDeck)
            EnsurePrintingHasFinishes(pinned, request.Quantity, request.QuantityFoil, request.QuantityEtched ?? 0);

        var board = NormalizeBoard(request.Board);
        var language = CollectionMetadataService.NormalizeLanguage(request.Language);

        // Increment in SQL, not read-modify-write: two simultaneous adds of the same
        // printing both computed quantity+1 from the same read and one increment was
        // silently lost.
        async Task<bool> TryIncrementAsync()
        {
            var n = await _context.CollectionCards
                .Where(cc => cc.CollectionId == collectionId
                          && cc.OracleId == request.OracleId
                          && cc.ScryfallId == request.ScryfallId
                          && cc.Board == board && cc.Language == language)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Quantity, c => c.Quantity + request.Quantity)
                    .SetProperty(c => c.QuantityFoil, c => c.QuantityFoil + request.QuantityFoil)
                    .SetProperty(c => c.QuantityEtched, c => c.QuantityEtched + (request.QuantityEtched ?? 0)), ct);
            return n > 0;
        }

        // No row pins this printing yet, but an unpinned row for the same card may exist —
        // "owned, printing unspecified". Adopt it (pinning the printing) instead of adding
        // a sibling: the two are not two printings, and as separate rows they rendered as
        // duplicate tiles with the count split between them.
        async Task<bool> TryAdoptUnpinnedAsync()
        {
            if (request.ScryfallId is null)
                return false;
            var n = await _context.CollectionCards
                .Where(cc => cc.CollectionId == collectionId
                          && cc.OracleId == request.OracleId
                          && cc.ScryfallId == null
                          && cc.Board == board && cc.Language == language)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.ScryfallId, request.ScryfallId)
                    .SetProperty(c => c.Quantity, c => c.Quantity + request.Quantity)
                    .SetProperty(c => c.QuantityFoil, c => c.QuantityFoil + request.QuantityFoil)
                    .SetProperty(c => c.QuantityEtched, c => c.QuantityEtched + (request.QuantityEtched ?? 0)), ct);
            return n > 0;
        }

        var entry = collection.IsDeck ? await DeckHistory.CaptureAsync(_context, new()
        {
            DeckId = collectionId,
            Kind = DeckChange.Add,
            OracleId = request.OracleId,
            Count = request.Quantity + request.QuantityFoil + (request.QuantityEtched ?? 0),
            To = board,
        }, ct) : null;
        var created = false;
        var adopted = false;
        if (!await TryIncrementAsync() && !(adopted = await TryAdoptUnpinnedAsync()))
        {
            var fresh = new CollectionCard(
                collectionId,
                request.OracleId,
                request.ScryfallId,
                request.Quantity,
                request.QuantityFoil,
                request.Notes,
                board)
            { Language = language, QuantityEtched = request.QuantityEtched ?? 0, StorageLocationId = request.StorageLocationId };
            // Baseline for the price-change display: snapshot today's market price once,
            // on the row's creation. Increments to an existing row keep the original.
            var defAtAdd = request.ScryfallId is null ? cardDef : pinned;
            fresh.PriceUsdAtAdd = defAtAdd?.Prices.Usd;
            fresh.PriceUsdFoilAtAdd = defAtAdd?.Prices.UsdFoil;
            fresh.PriceUsdEtchedAtAdd = defAtAdd?.Prices.UsdEtched;
            _context.CollectionCards.Add(fresh);
            collection.UpdatedAt = DateTime.UtcNow;
            try
            {
                await _context.SaveChangesAsync(ct);
                created = true;
            }
            catch (DbUpdateException)
            {
                // The unique index (CollectionId, ScryfallId, Board, Language) rejected the insert.
                // Usual cause: a concurrent add of the same printing — fold into the winner.
                _context.Entry(fresh).State = EntityState.Detached;
                if (!await TryIncrementAsync())
                    // The index collided but our (OracleId-scoped) increment still matches
                    // nothing: the printing is saved under a *different* oracle id. That is a
                    // bad request, not a race — surface it instead of NRE-ing on FirstAsync.
                    throw new InvalidResourceStateException(PrintingConflict);
                // Persist the collection's UpdatedAt bump the failed SaveChanges rolled back
                // (fresh is detached, so this writes only the timestamp).
                await _context.SaveChangesAsync(ct);
            }
        }
        else
        {
            collection.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);
        }

        var cardRecord = await _context.CollectionCards
            .AsNoTracking()
            .FirstAsync(cc => cc.CollectionId == collectionId
                           && cc.OracleId == request.OracleId
                           && cc.ScryfallId == request.ScryfallId
                           && cc.Board == board && cc.Language == language, ct);

        // Copies that join a row bring their note with them, by the rule a move uses.
        if (!created)
        {
            if (!CollectionMetadataService.TryMergeNote(cardRecord.Notes, request.Notes, out var notes))
                throw CollectionMetadataService.NoteTooLong(cardDef?.Name);
            cardRecord.Notes = notes;
        }
        // A deck has no tag editor to shorten a list with, so a new finish there takes it whole (#1057).
        if (CollectionFinishData.Initialize(cardRecord, request.Quantity, request.QuantityFoil, request.QuantityEtched ?? 0, cardDef, DateTime.UtcNow, keepAll: collection.IsDeck) is { } full)
            throw CollectionMetadataService.NewFinishTooManyTags(cardDef?.Name, full, CollectionMetadataService.Tags(cardRecord.TagsJson).Length);
        cardRecord.StorageLocationId = request.StorageLocationId ?? cardRecord.StorageLocationId;
        await _context.CollectionCards.Where(c => c.Id == cardRecord.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(c => c.Notes, cardRecord.Notes)
            .SetProperty(c => c.FinishMetadataJson, cardRecord.FinishMetadataJson)
            .SetProperty(c => c.StorageLocationId, cardRecord.StorageLocationId), ct);

        // Recorded here rather than beside each branch above: the increment paths run as
        // ExecuteUpdate, which bypasses the change tracker, so the post-write row read is
        // the first point where the resulting copy counts are known for every path. Costs
        // one extra save on add; the alternative is a log that guesses at its own numbers.
        if (entry is { Kind: DeckChange.Add })
        {
            _context.DeckHistory.Attach(entry);
            entry.RowId = cardRecord.Id;
            entry.CardName = DeckHistory.Label(cardDef?.Name);
            await DeckHistory.JoinAsync(_context, entry, ct);
            await DeckHistory.TrimAsync(_context, entry, ct);
        }
        // The copies the row had before changed printing too, and Undo takes that back.
        if (adopted)
            _history.RecordFinishes(
                collection, cardRecord, CollectionCardEventType.PrintingChanged,
                0, 0, cardRecord.Quantity - request.Quantity, cardRecord.QuantityFoil - request.QuantityFoil,
                quantityEtchedAfter: cardRecord.QuantityEtched - (request.QuantityEtched ?? 0));
        _history.RecordFinishes(
            collection,
            cardRecord,
            created ? CollectionCardEventType.Added : CollectionCardEventType.QuantityChanged,
            request.Quantity,
            request.QuantityFoil,
            cardRecord.Quantity,
            cardRecord.QuantityFoil,
            setCode: cardDef?.SetCode,
            priceUsd: cardDef?.Prices.Usd, quantityEtchedDelta: request.QuantityEtched ?? 0, quantityEtchedAfter: cardRecord.QuantityEtched);
        await _context.SaveChangesAsync(ct);

        return (DomainMapper.ToDto(cardRecord, cardDef, collection.IsDeck), created);
    }

    // A tracking query does not refresh an entity loaded earlier in this context. Forget clean
    // copies at both ends, including possible fold targets, before the undo runner loads them.
    internal static void ForgetStoredRows(MtgEngineDbContext db, params Guid[] ids)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Unchanged).ToArray())
        {
            if (entry.Entity is CollectionCard row && ids.Contains(row.CollectionId)
                || entry.Entity is Collection collection && ids.Contains(collection.Id))
                entry.State = EntityState.Detached;
        }
    }

    public async Task<Func<Task<CardUpdateDto>>> PrepareUpdateAsync(
        Guid collectionId, Guid cardId, string userId, UpdateCollectionCardRequest request, CancellationToken ct)
    {
        request = request with { ScryfallId = CardId.Normalize(request.ScryfallId) };
        var (collection, card) = await ReadEditAsync(collectionId, cardId, userId, QueryTrackingBehavior.NoTracking, ct);
        var edit = CheckEdit(collection, card, request);
        var pinned = edit.Printing is null ? null : await _scryfallService.GetByScryfallIdAsync(edit.Printing, ct);
        CheckPrinting(collection, card, request, edit, pinned);
        var definition = await PrepareDisplayAsync(card.OracleId, pinned, null, ct);
        await StorageLocationService.EnsureCanFileAsync(_context, userId, collectionId, request.StorageLocationId, ct);
        var remainder = definition;
        if (!edit.Whole && edit.RePinned)
        {
            await CheckFoldAsync(collectionId, card, edit.Printing, edit.Board, ct);
            remainder = await _scryfallService.ResolveForEntryAsync(card, ct);
        }

        var selection = (card.OracleId, card.ScryfallId);
        ForgetStoredRows(_context, collectionId);
        return () => UpdatePreparedCardAsync(collectionId, cardId, userId, request, selection, pinned, definition, remainder, ct);
    }

    private async Task<(Collection Collection, CollectionCard Card)> ReadEditAsync(
        Guid collectionId, Guid cardId, string userId, QueryTrackingBehavior tracking, CancellationToken ct)
    {
        var card = await _context.CollectionCards.AsTracking(tracking)
            .Where(cc => cc.Id == cardId && cc.CollectionId == collectionId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Collection card not found");

        // Verify collection belongs to user
        var collection = await _context.Collections.AsTracking(tracking)
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Collection not found");
        return (collection, card);
    }

    private sealed record CardEdit(string ShownBoard, string Board, bool Moving, string? Printing, bool RePinned,
        int Etched, int QtyDelta, int FoilDelta, int EtchedDelta, bool Whole);

    private static void CheckSelection(CollectionCard card, (string, string?) selection, bool checkedRemoval = false)
    {
        if ((card.OracleId, card.ScryfallId) != selection)
            throw new InvalidResourceStateException(checkedRemoval ? BulkRemovalConflict : "This card changed. Reload and try again.");
    }

    internal static string CheckSeen(CollectionCard card, SeenCollectionCard? seen, string detail = "This card changed. Reload and try again.")
    {
        var shownBoard = NormalizeBoard(card.Board);
        if (seen is not null && (seen.Board != shownBoard || seen.Quantity != card.Quantity
            || seen.QuantityFoil != card.QuantityFoil || seen.QuantityEtched != card.QuantityEtched))
            throw new InvalidResourceStateException(detail);
        return shownBoard;
    }

    // Both writers have already verified that every distinct id exists under the write lock.
    // SQLite need not return rows in request order. Check even repeated ids against each snapshot.
    internal static void CheckBulkSeen(IEnumerable<CollectionCard> rows, Guid[] ids, SeenCollectionCard[] seen)
    {
        if (seen.Length != ids.Length || seen.Any(s => s is null))
            throw new InvalidRequestException("Include one snapshot per selected card.");
        var byId = rows.ToDictionary(c => c.Id);
        for (var i = 0; i < ids.Length; i++)
            CheckSeen(byId[ids[i]], seen[i], BulkRemovalConflict);
    }

    private static CardEdit CheckEdit(Collection collection, CollectionCard card, UpdateCollectionCardRequest request)
    {
        // Every board but side and maybe is shown as main (seeded "commander" rows), so asking for
        // the board a row is shown on is a plain edit and keeps the stored board.
        if (request.Board is not null && request.Seen is null)
            throw new InvalidRequestException("Include the board and counts you saw in 'seen'.");
        var shownBoard = CheckSeen(card, request.Seen);

        var board = request.Board is null || request.Board == shownBoard ? card.Board : request.Board;
        var moving = board != card.Board;
        var printing = request.ScryfallId ?? card.ScryfallId;
        var rePinned = printing != card.ScryfallId;
        var etched = request.QuantityEtched ?? (moving ? 0 : card.QuantityEtched);
        if (request.Quantity < 0 || request.QuantityFoil < 0 || etched < 0 || request.Quantity + request.QuantityFoil + etched < 1)
            throw new InvalidRequestException("Total quantity must be at least one and no finish may be negative.");
        if (moving && !collection.IsDeck)
            throw new InvalidRequestException("Only deck cards can change boards.");
        var etchedDelta = etched - card.QuantityEtched;
        var qtyDelta = request.Quantity - card.Quantity;
        var foilDelta = request.QuantityFoil - card.QuantityFoil;
        if (moving && (qtyDelta > 0 || foilDelta > 0 || etchedDelta > 0))
            throw new InvalidResourceStateException("Cannot move more copies than the collection holds.");

        var whole = !moving || (qtyDelta == 0 && foilDelta == 0 && etchedDelta == 0);
        return new(shownBoard, board, moving, printing, rePinned, etched, qtyDelta, foilDelta, etchedDelta, whole);
    }

    private static void CheckPrinting(Collection collection, CollectionCard card, UpdateCollectionCardRequest request,
        CardEdit edit, CardDefinition? definition)
    {
        var wrongCard = definition is not null && !string.Equals(definition.OracleId, card.OracleId, StringComparison.OrdinalIgnoreCase);
        if (edit.RePinned && wrongCard)
            throw new InvalidRequestException("That printing belongs to a different card.");

        // A new printing must come in every finish the row holds; on the same printing only the
        // finishes this edit raises are checked, so a count saved before the rule is left alone.
        if (!collection.IsDeck)
            EnsurePrintingHasFinishes(definition, edit.RePinned ? request.Quantity : edit.QtyDelta,
                edit.RePinned ? request.QuantityFoil : edit.FoilDelta, edit.RePinned ? edit.Etched : edit.EtchedDelta);
    }

    private async Task<CardUpdateDto> UpdatePreparedCardAsync(Guid collectionId, Guid cardId, string userId,
        UpdateCollectionCardRequest request, (string, string?) selection, CardDefinition? pinned,
        CardDefinition? definition, CardDefinition? remainder, CancellationToken ct)
    {
        var (collection, card) = await ReadEditAsync(collectionId, cardId, userId, QueryTrackingBehavior.TrackAll, ct);
        CheckSelection(card, selection);
        var current = CheckEdit(collection, card, request);
        CheckPrinting(collection, card, request, current, pinned);
        await StorageLocationService.EnsureCanFileAsync(_context, userId, collectionId, request.StorageLocationId, ct);
        var (shownBoard, board, moving, printing, rePinned, etched, qtyDelta, foilDelta, etchedDelta, whole) = current;
        var updateNotes = request.Notes is not null || request.UpdateNotes;
        var updateLocation = request.StorageLocationId is not null || request.UpdateLocation;

        // One edit can do both, and they are different questions later ("when did I get the
        // third copy" vs "when did this become the foil printing"), so they are two events.
        // A notes-only edit records neither — nothing about the card itself moved.
        if (!moving)
        {
            card.Quantity = request.Quantity;
            card.QuantityFoil = request.QuantityFoil;
            card.QuantityEtched = etched;
            if (CollectionFinishData.Initialize(card, qtyDelta, foilDelta, etchedDelta, definition, DateTime.UtcNow, keepAll: collection.IsDeck) is { } full)
                throw CollectionMetadataService.NewFinishTooManyTags(definition?.Name, full, CollectionMetadataService.Tags(card.TagsJson).Length);
            CollectionFinishData.ClearEmpty(card);
        }

        string[] cleared = moving && whole
            ? await ClearDepartingCommandersAsync(collection, [card], ct) : [];
        var target = card;
        if (moving || rePinned)
            target = await TransferCopiesAsync(
                collection,
                card,
                (printing, board, updateNotes),
                request.Quantity,
                request.QuantityFoil,
                etched,
                null,
                ct);

        // Explicit edits override the merge defaults on the survivor and also apply to any remainder.
        void ApplyMetadata(CollectionCard row)
        {
            if (updateNotes)
                row.Notes = request.Notes;
            if (updateLocation)
                row.StorageLocationId = request.StorageLocationId;
        }
        ApplyMetadata(target);
        if (!whole)
            ApplyMetadata(card);

        var recounted = !moving && target == card && (qtyDelta != 0 || foilDelta != 0 || etchedDelta != 0);
        if (rePinned)
        {
            // The new count is the next event, so this one holds the copies that changed printing.
            var (normal, foil, etchedCopies) = recounted ? (qtyDelta, foilDelta, etchedDelta) : default;
            _history.RecordFinishes(
                collection, target, CollectionCardEventType.PrintingChanged,
                0, 0, target.Quantity - normal, target.QuantityFoil - foil, quantityEtchedAfter: target.QuantityEtched - etchedCopies,
                previousScryfallId: selection.Item2);
        }
        if (recounted)
            _history.RecordFinishes(
                collection, card, CollectionCardEventType.QuantityChanged,
                qtyDelta, foilDelta, card.Quantity, card.QuantityFoil, quantityEtchedDelta: etchedDelta, quantityEtchedAfter: card.QuantityEtched);

        collection.UpdatedAt = DateTime.UtcNow;
        using var edit = new DeckHistory(moving ? DeckChange.Move : DeckChange.Edit, cardId, definition?.Name, shownBoard, board);
        await _context.SaveChangesAsync(ct);
        return new CardUpdateDto(DomainMapper.ToDto(target, definition, collection.IsDeck))
        {
            Remainder = whole ? null : DomainMapper.ToDto(card, remainder, collection.IsDeck),
            RemovedIds = whole && target != card ? [card.Id] : [],
            ClearedCommanders = cleared,
        };
    }

    // Only whole rows leaving both commander-bearing boards count. A saved designation
    // with no matching row is valid while building a deck, so never clear an untouched one.
    private async Task<string[]> ClearDepartingCommandersAsync(Collection deck, CollectionCard[] leaving, CancellationToken ct)
    {
        var departing = leaving.Where(c => c.Board is "main" or "commander").ToArray();
        var candidates = departing.Select(c => c.OracleId)
            .Where(id => id == deck.CommanderOracleId || id == deck.SecondaryCommanderOracleId).Distinct().ToArray();
        if (candidates.Length == 0)
            return [];

        var ids = departing.Select(c => c.Id).ToArray();
        var remaining = await _context.CollectionCards
            .Where(c => c.CollectionId == deck.Id && candidates.Contains(c.OracleId) && !ids.Contains(c.Id)
                && (c.Board == "main" || c.Board == "commander"))
            .Select(c => c.OracleId).ToArrayAsync(ct);
        var cleared = candidates.Except(remaining).ToArray();
        foreach (var id in cleared)
        {
            if (deck.CommanderOracleId == id)
                deck.CommanderOracleId = null;
            if (deck.SecondaryCommanderOracleId == id)
                deck.SecondaryCommanderOracleId = null;
        }
        return cleared;
    }

    private async Task<CollectionCard> TransferCopiesAsync(
        Collection collection,
        CollectionCard source,
        (string? Printing, string Board, bool ReplaceNotes) destination,
        int normal,
        int foil,
        int etched,
        FoldTargets? targets,
        CancellationToken ct)
    {
        var (target, created) = await FoldIntoAsync(collection, source, normal, foil, ct, etched, targets, destination);
        if (target == source)
            return target;

        if (normal == source.Quantity && foil == source.QuantityFoil && etched == source.QuantityEtched)
            RemoveRow(collection, source);
        else
        {
            source.Quantity -= normal;
            source.QuantityFoil -= foil;
            source.QuantityEtched -= etched;
            CollectionFinishData.ClearEmpty(source);
            _history.RecordFinishes(collection, source, CollectionCardEventType.QuantityChanged,
                -normal, -foil, source.Quantity, source.QuantityFoil, quantityEtchedDelta: -etched, quantityEtchedAfter: source.QuantityEtched);
        }
        _history.RecordFinishes(collection, target, created ? CollectionCardEventType.Added : CollectionCardEventType.QuantityChanged,
            normal, foil, target.Quantity, target.QuantityFoil, quantityEtchedDelta: etched, quantityEtchedAfter: target.QuantityEtched);
        return target;
    }

    public async Task<Func<Task<DeckBulkResultDto>>> PrepareDeckEditAsync(
        Guid deckId, string userId, DeckBulkRequest request, CancellationToken ct)
    {
        var (_, cards) = await ReadDeckEditAsync(deckId, userId, request, QueryTrackingBehavior.NoTracking, ct);
        var selections = cards.ToDictionary(c => c.Id, c => (c.OracleId, c.ScryfallId));
        var definitions = new Dictionary<(string, string?), CardDefinition?>();
        if (request.Action == "move")
        {
            var board = request.Board!;
            var moving = cards.Where(c => NormalizeBoard(c.Board) != board).ToArray();
            // Check conflicts with the board and between selected rows before looking up any art.
            var targets = new FoldTargets(await _context.CollectionCards.AsNoTracking()
                .Where(c => c.CollectionId == deckId && c.Board == board).ToListAsync(ct), ct);
            foreach (var card in moving)
            {
                if (targets.Find(card.OracleId, card.ScryfallId, board, card.Language) is null)
                    targets.Add(card, board);
            }

            // Several languages and boards can share a printing. Missing pins also share the
            // oracle default, including a missing default, with unpinned rows.
            var defaults = new Dictionary<string, CardDefinition?>();
            var pins = new Dictionary<string, CardDefinition?>();
            foreach (var (oracle, printing) in moving.Select(c => selections[c.Id]).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                CardDefinition? pinned = null;
                if (!string.IsNullOrWhiteSpace(printing) && !pins.TryGetValue(printing, out pinned))
                    pins[printing] = pinned = await _scryfallService.GetByScryfallIdAsync(printing, ct);
                definitions[(oracle, printing)] = await PrepareDisplayAsync(oracle, pinned, defaults, ct);
            }
        }
        ForgetStoredRows(_context, deckId);
        return () => EditPreparedDeckCardsAsync(deckId, userId, request, selections, definitions, ct);
    }

    private async Task<(Collection Deck, CollectionCard[] Cards)> ReadDeckEditAsync(
        Guid deckId, string userId, DeckBulkRequest request, QueryTrackingBehavior tracking, CancellationToken ct)
    {
        var deck = await _context.Collections.AsTracking(tracking).FirstOrDefaultAsync(c => c.Id == deckId && c.UserId == userId && c.IsDeck, ct)
            ?? throw new ResourceNotFoundException("Deck not found");
        var ids = request.CardIds.Distinct().ToArray();
        var selected = await _context.CollectionCards.AsTracking(tracking).Where(c => c.CollectionId == deckId && ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, ct);
        if (selected.Count != ids.Length)
            throw new ResourceNotFoundException("One or more cards no longer exist.");
        return (deck, ids.Select(id => selected[id]).ToArray());
    }

    private async Task<DeckBulkResultDto> EditPreparedDeckCardsAsync(Guid deckId, string userId, DeckBulkRequest request,
        Dictionary<Guid, (string, string?)> selections, Dictionary<(string, string?), CardDefinition?> definitions, CancellationToken ct)
    {
        var (deck, cards) = await ReadDeckEditAsync(deckId, userId, request, QueryTrackingBehavior.TrackAll, ct);
        var seen = request.Action == "remove" ? request.Seen : null;
        if (seen is not null)
            CheckBulkSeen(cards, request.CardIds, seen);
        foreach (var card in cards)
            CheckSelection(card, selections[card.Id], checkedRemoval: seen is not null);
        // A row that left the target board during the lookup has no details resolved for it.
        if (request.Action == "move"
            && cards.Any(c => NormalizeBoard(c.Board) != request.Board && !definitions.ContainsKey(selections[c.Id])))
            throw new InvalidResourceStateException("This card changed. Reload and try again.");

        var removed = new List<Guid>();
        var changed = new Dictionary<Guid, CollectionCard>();
        string[] cleared = request.Action == "move" && request.Board is "side" or "maybe"
            ? await ClearDepartingCommandersAsync(deck, cards, ct) : [];
        if (request.Action == "remove")
        {
            foreach (var card in cards)
            {
                ct.ThrowIfCancellationRequested();
                RemoveRow(deck, card);
                removed.Add(card.Id);
            }
        }
        else
        {
            var board = request.Board!;
            var targets = new FoldTargets(await _context.CollectionCards
                .Where(c => c.CollectionId == deckId && c.Board == board).ToListAsync(ct), ct);
            foreach (var card in cards)
            {
                ct.ThrowIfCancellationRequested();
                if (NormalizeBoard(card.Board) == board)
                    continue;
                var target = await TransferCopiesAsync(
                    deck,
                    card,
                    (card.ScryfallId, board, ReplaceNotes: false),
                    card.Quantity,
                    card.QuantityFoil,
                    card.QuantityEtched,
                    targets,
                    ct);
                changed[target.Id] = target;
                if (target != card)
                    removed.Add(card.Id);
            }
        }

        using var bulk = new DeckHistory(DeckChange.Bulk, to: request.Board);
        if (changed.Count > 0 || removed.Count > 0)
            deck.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        var rows = new List<CollectionCardDto>();
        foreach (var row in changed.Values)
            rows.Add(DomainMapper.ToDto(row, definitions[(row.OracleId, row.ScryfallId)], isDeck: true));
        return new DeckBulkResultDto([.. rows], [.. removed], cleared);
    }

    public async Task<bool> RemoveCardFromCollectionAsync(
        Guid collectionId, Guid cardId, string userId, SeenCollectionCard? seen, CancellationToken ct)
    {
        if (seen is not null)
            ForgetStoredRows(_context, collectionId);
        var collection = await _context.Collections
            .Where(c => c.Id == collectionId && c.UserId == userId)
            .FirstOrDefaultAsync(ct);

        if (collection == null)
            return false;

        var card = await _context.CollectionCards
            .Where(cc => cc.Id == cardId && cc.CollectionId == collectionId)
            .FirstOrDefaultAsync(ct);

        if (card == null)
            return false;

        CheckSeen(card, seen);
        RemoveRow(collection, card);
        collection.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        return true;
    }

    private void RemoveRow(Collection collection, CollectionCard card)
    {
        // A re-pin may also have edited the counts. Undo brings back the original copies,
        // while the destination's positive event already includes the edited counts.
        var entry = _context.Entry(card);
        _history.RecordFinishes(
            collection, card, CollectionCardEventType.Removed,
            -entry.Property(c => c.Quantity).OriginalValue, -entry.Property(c => c.QuantityFoil).OriginalValue,
            0, 0, quantityEtchedDelta: -entry.Property(c => c.QuantityEtched).OriginalValue, quantityEtchedAfter: 0);

        _context.CollectionCards.Remove(card);
    }

    // ---- Moving and merging ----

    public async Task<bool> ReplaceCardCopiesAsync(Guid deckId, string userId, string outOracleId,
        AddCardToCollectionRequest incoming, CancellationToken ct = default)
    {
        if (incoming.Quantity + incoming.QuantityFoil + (incoming.QuantityEtched ?? 0) != 1
            || incoming.Quantity < 0 || incoming.QuantityFoil < 0 || incoming.QuantityEtched < 0
            || NormalizeBoard(incoming.Board) != "main" || incoming.OracleId == outOracleId)
            throw new InvalidRequestException("A swap must add one different main-board card.");

        async Task<Collection> CheckDeckAsync()
        {
            var deck = await _context.Collections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == deckId && c.UserId == userId && c.IsDeck, ct)
                ?? throw new ResourceNotFoundException("Deck not found.");
            if (outOracleId == deck.CommanderOracleId || outOracleId == deck.SecondaryCommanderOracleId)
                throw new InvalidRequestException("A swap cannot remove a commander.");
            return deck;
        }

        var outgoing = _context.CollectionCards.Where(c => c.CollectionId == deckId && c.OracleId == outOracleId
            && c.Board == "main" && c.Quantity + c.QuantityFoil + c.QuantityEtched > 0);
        await CheckDeckAsync();
        if (!await outgoing.AnyAsync(ct))
            return false;
        await StorageLocationService.EnsureCanFileAsync(_context, userId, deckId, incoming.StorageLocationId, ct);
        var add = await PrepareAddAsync(incoming, ct);
        using var swap = DeckHistory.SingleSwap();
        await using var transaction = await _context.Database.BeginTransactionAsync(ct);
        try
        {
            var deck = await CheckDeckAsync();
            var row = await outgoing.OrderBy(c => c.AddedAt).ThenBy(c => c.Id).FirstOrDefaultAsync(ct);
            if (row is null)
                return false;
            // A previous swap can still be tracking this row. A tracking query selects
            // the right id but does not refresh its counts after another writer's edit.
            await _context.Entry(row).ReloadAsync(ct);
            var normal = row.Quantity > 0 ? 1 : 0;
            var foil = normal == 0 && row.QuantityFoil > 0 ? 1 : 0;
            var etched = normal + foil == 0 ? 1 : 0;
            using var step = new DeckHistory.BatchStep(_context);
            await AddPreparedCardAsync(deckId, userId, add, ct);
            ct.ThrowIfCancellationRequested();
            row.Quantity -= normal;
            row.QuantityFoil -= foil;
            row.QuantityEtched -= etched;
            var empty = row.Quantity + row.QuantityFoil + row.QuantityEtched == 0;
            CollectionFinishData.ClearEmpty(row);
            _history.RecordFinishes(deck, row, empty ? CollectionCardEventType.Removed : CollectionCardEventType.QuantityChanged,
                -normal, -foil, row.Quantity, row.QuantityFoil, quantityEtchedDelta: -etched, quantityEtchedAfter: row.QuantityEtched);
            if (empty)
                _context.CollectionCards.Remove(row);
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            step.Committed();
            return true;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            _context.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// Loads a collection the caller owns, or throws. Decks and collections share the
    /// table, so moves work between either — what matters is ownership.
    /// </summary>
    private Task<Collection> OwnedCollectionAsync(Guid collectionId, string userId, string label, CancellationToken ct)
        => OwnedCollectionAsync(collectionId, userId, label, QueryTrackingBehavior.TrackAll, ct);

    private async Task<Collection> OwnedCollectionAsync(Guid collectionId, string userId, string label, QueryTrackingBehavior tracking, CancellationToken ct)
        => await _context.Collections.AsTracking(tracking)
               .Where(c => c.Id == collectionId && c.UserId == userId)
               .FirstOrDefaultAsync(ct)
           ?? throw new ResourceNotFoundException($"{label} collection not found");

    private async Task CheckFoldAsync(Guid targetId, CollectionCard card, string? printing, string board, CancellationToken ct)
    {
        if (printing is not null && await _context.CollectionCards.AnyAsync(c => c.CollectionId == targetId
            && c.ScryfallId == printing && c.Board == board && c.Language == card.Language && c.OracleId != card.OracleId, ct))
            throw new InvalidResourceStateException(PrintingConflict);
    }

    /// <summary>Indexes both stored rows and rows added earlier in the same batch.</summary>
    private sealed class FoldTargets
    {
        private readonly Dictionary<(string Oracle, string? Printing, string Board, string Language), CollectionCard> _rows = [];
        private readonly HashSet<(string Printing, string Board, string Language)> _pinned = [];

        public FoldTargets(IEnumerable<CollectionCard> rows, CancellationToken ct)
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                Add(row);
            }
        }

        public void Add(CollectionCard row, string? destination = null)
        {
            var board = destination ?? row.Board;
            _rows.Add((row.OracleId, row.ScryfallId, board, row.Language), row);
            if (row.ScryfallId is { } printing)
                _pinned.Add((printing, board, row.Language));
        }

        public CollectionCard? Find(string oracle, string? printing, string board, string language)
        {
            if (_rows.TryGetValue((oracle, printing, board, language), out var row))
                return row;
            // After an exact miss, a matching pinned key belongs to another card.
            if (printing is not null && _pinned.Contains((printing, board, language)))
                throw new InvalidResourceStateException(PrintingConflict);
            return null;
        }
    }

    /// <summary>
    /// What a refused note or tag join calls the card: its name, with the printing when the two
    /// collections hold more than one printing of it, so the reader knows which copies to change.
    /// </summary>
    private async Task<string?> JoinSubjectAsync(CollectionCard source, Guid targetId, string? printing, CancellationToken ct)
    {
        var name = (await _scryfallService.GetLocalByOracleIdAsync(source.OracleId, ct))?.Name;
        var printings = await _context.CollectionCards
            .Where(c => c.OracleId == source.OracleId && (c.CollectionId == source.CollectionId || c.CollectionId == targetId))
            .Select(c => c.ScryfallId).Distinct().CountAsync(ct);
        if (printings < 2 || printing is null)
            return name;
        var card = await _scryfallService.GetLocalByScryfallIdAsync(printing, ct);
        return card is null ? name : $"{card.Name} ({card.SetCode?.ToUpperInvariant()} {card.CollectorNumber})";
    }

    /// <summary>
    /// Folds copies into <paramref name="targetCollection"/>, reusing the row for the
    /// same printing, board and language when one exists. Acquisition data rides with the copies: a moved
    /// row keeps its original <see cref="CollectionCard.AddedAt"/> and price-at-add,
    /// because it is the same physical card — resetting them would silently restate when
    /// it was acquired and wipe the baseline the price-change display compares against.
    /// When two rows fold together the earlier acquisition wins, so the surviving row
    /// still describes the oldest copy in it. A card edit supplies a new printing or
    /// board and can reuse the source row when all its copies move together.
    /// </summary>
    /// <returns>The destination row, and whether it had to be created.</returns>
    private async Task<(CollectionCard Row, bool Created)> FoldIntoAsync(
        Collection targetCollection, CollectionCard source, int quantity, int quantityFoil, CancellationToken ct, int quantityEtched = 0,
        FoldTargets? targets = null,
        (string? Printing, string Board, bool ReplaceNotes)? destination = null)
    {
        var (printing, board, replaceNotes) = destination ?? (source.ScryfallId, source.Board, false);
        // The same physical copies stay in their box unless they move to a wishlist (#122).
        var location = targetCollection.Kind == CollectionKinds.Wishlist ? null : source.StorageLocationId;
        // Only the unpinned unique index includes OracleId. A pinned row can occupy the
        // destination even when the catalogue cannot identify the printing.
        var existing = targets is not null
            ? targets.Find(source.OracleId, printing, board, source.Language)
            : await _context.CollectionCards
                .Where(cc => cc.CollectionId == targetCollection.Id
                          && cc.ScryfallId == printing
                          && cc.Language == source.Language
                          && (printing != null || cc.OracleId == source.OracleId)
                          && cc.Board == board)
                .FirstOrDefaultAsync(ct);

        if (existing is not null)
        {
            if (existing.OracleId != source.OracleId)
                throw new InvalidResourceStateException(PrintingConflict);

            // An explicit edit replaces or clears the survivor's note, so there is no join to validate.
            if (!replaceNotes)
            {
                if (!CollectionMetadataService.TryMergeNote(existing.Notes, source.Notes, out var notes))
                    throw CollectionMetadataService.NoteTooLong(await JoinSubjectAsync(source, targetCollection.Id, printing, ct));
                existing.Notes = notes;
            }
            // A deck has no tag editor, and a move inside it adds no tag: it keeps them all (#1057).
            var keepAll = targetCollection.IsDeck && targetCollection.Id == source.CollectionId;
            if (CollectionFinishData.CopyInto(source, existing, quantity, quantityFoil, quantityEtched, keepAll) is { } full)
                throw CollectionMetadataService.TooManyTags(await JoinSubjectAsync(source, targetCollection.Id, printing, ct), full);
            existing.Quantity += quantity;
            existing.QuantityFoil += quantityFoil;
            existing.QuantityEtched += quantityEtched;
            if (source.AddedAt < existing.AddedAt)
            {
                existing.PurchasePrice = source.PurchasePrice;
                existing.PurchaseCurrency = source.PurchaseCurrency;
                existing.AddedAt = source.AddedAt;
                existing.PriceUsdAtAdd = source.PriceUsdAtAdd;
                existing.PriceUsdFoilAtAdd = source.PriceUsdFoilAtAdd;
                existing.PriceUsdEtchedAtAdd = source.PriceUsdEtchedAtAdd;
            }
            existing.Condition ??= source.Condition;
            existing.StorageLocationId ??= location;
            if (targetCollection.Id == source.CollectionId)
                existing.CategoryIds = DeckCategoryService.Combine(existing.CategoryIds, source.CategoryIds);
            existing.TagsJson = System.Text.Json.JsonSerializer.Serialize(CollectionMetadataService.Tags(existing.TagsJson).Concat(CollectionMetadataService.Tags(source.TagsJson)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            return (existing, false);
        }

        if (destination is not null && quantity == source.Quantity && quantityFoil == source.QuantityFoil && quantityEtched == source.QuantityEtched)
        {
            source.ScryfallId = printing;
            source.Board = board;
            targets?.Add(source);
            // mutation-gate equivalent `true`: a destination is given only by TransferCopiesAsync, which returns on target == source before reading this
            return (source, false);
        }

        var moved = new CollectionCard(
            targetCollection.Id, source.OracleId, printing,
            quantity, quantityFoil, source.Notes, board)
        {
            QuantityEtched = quantityEtched,
            FinishMetadataJson = CollectionFinishData.Subset(source, quantity, quantityFoil, quantityEtched),
            Language = source.Language,
            Condition = source.Condition,
            PurchasePrice = source.PurchasePrice,
            PurchaseCurrency = source.PurchaseCurrency,
            TagsJson = source.TagsJson,
            CategoryIds = targetCollection.Id == source.CollectionId ? source.CategoryIds : [],
            StorageLocationId = location,
            AddedAt = source.AddedAt,
            PriceUsdAtAdd = source.PriceUsdAtAdd,
            PriceUsdFoilAtAdd = source.PriceUsdFoilAtAdd,
            PriceUsdEtchedAtAdd = source.PriceUsdEtchedAtAdd,
        };
        _context.CollectionCards.Add(moved);
        targets?.Add(moved);
        return (moved, true);
    }

    public async Task<Func<Task<MoveCardResultDto>>> PrepareMoveAsync(
        Guid collectionId, Guid cardId, string userId, MoveCardRequest request, CancellationToken ct)
    {
        var (_, target, card, _, _, _) = await ReadMoveAsync(collectionId, cardId, userId, request, null, ct);
        await CheckFoldAsync(target.Id, card, card.ScryfallId, card.Board, ct);
        var definition = await _scryfallService.ResolveForEntryAsync(card, ct);
        var selection = (card.OracleId, card.ScryfallId);
        ForgetStoredRows(_context, collectionId, request.TargetCollectionId);
        return () => MovePreparedCardAsync(collectionId, cardId, userId, request, selection, definition, ct);
    }

    private async Task<(Collection Source, Collection Target, CollectionCard Card, int Normal, int Foil, int Etched)> ReadMoveAsync(
        Guid collectionId, Guid cardId, string userId, MoveCardRequest request, (string, string?)? selection, CancellationToken ct)
    {
        if (request.TargetCollectionId == collectionId)
            throw new InvalidResourceStateException("A card cannot be moved into the collection it is already in.");

        // mutation-gate equivalent `(false?QueryTrackingBehavior.NoTracking :QueryTrackingBehavior.TrackAll)`: PrepareMoveAsync forgets these rows again before the write.
        var tracking = selection is null ? QueryTrackingBehavior.NoTracking : QueryTrackingBehavior.TrackAll;
        var source = await OwnedCollectionAsync(collectionId, userId, "Source", tracking, ct);
        var target = await OwnedCollectionAsync(request.TargetCollectionId, userId, "Target", tracking, ct);

        var card = await _context.CollectionCards.AsTracking(tracking)
            .Where(cc => cc.Id == cardId && cc.CollectionId == collectionId)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Card not found in the source collection");

        if (selection is { } original)
            CheckSelection(card, original);
        CheckSeen(card, request.Seen);

        // Omitted quantities mean "move the whole row".
        var moveQty = request.Quantity ?? card.Quantity;
        var moveFoil = request.QuantityFoil ?? card.QuantityFoil;
        var moveEtched = request.QuantityEtched ?? card.QuantityEtched;
        if (moveQty < 0 || moveFoil < 0 || moveEtched < 0)
            throw new InvalidRequestException("Copy quantities cannot be negative.");

        if (moveQty > card.Quantity || moveFoil > card.QuantityFoil || moveEtched > card.QuantityEtched)
            throw new InvalidResourceStateException("Cannot move more copies than the collection holds.");
        if (moveQty <= 0 && moveFoil <= 0 && moveEtched <= 0)
            throw new InvalidResourceStateException("Nothing to move — specify at least one copy.");

        return (source, target, card, moveQty, moveFoil, moveEtched);
    }

    private async Task<MoveCardResultDto> MovePreparedCardAsync(Guid collectionId, Guid cardId, string userId,
        MoveCardRequest request, (string, string?) selection, CardDefinition? def, CancellationToken ct)
    {
        var (source, target, card, moveQty, moveFoil, moveEtched) =
            await ReadMoveAsync(collectionId, cardId, userId, request, selection, ct);

        var (targetRow, _) = await FoldIntoAsync(target, card, moveQty, moveFoil, ct, moveEtched);

        card.Quantity -= moveQty;
        card.QuantityFoil -= moveFoil;
        card.QuantityEtched -= moveEtched;
        CollectionFinishData.ClearEmpty(card);
        var emptied = card.Quantity <= 0 && card.QuantityFoil <= 0 && card.QuantityEtched <= 0;
        if (emptied)
            _context.CollectionCards.Remove(card);

        // Both halves, each naming the other end — the source's history should read "moved
        // to X" and the target's "moved from Y", and neither can be inferred from the other.
        _history.RecordFinishes(
            source, card, CollectionCardEventType.MovedOut,
            -moveQty, -moveFoil, card.Quantity, card.QuantityFoil, counterpart: target, quantityEtchedDelta: -moveEtched, quantityEtchedAfter: card.QuantityEtched);
        _history.RecordFinishes(
            target, targetRow, CollectionCardEventType.MovedIn,
            moveQty, moveFoil, targetRow.Quantity, targetRow.QuantityFoil, counterpart: source, quantityEtchedDelta: moveEtched, quantityEtchedAfter: targetRow.QuantityEtched);

        var now = DateTime.UtcNow;
        // A transfer always lands on a different row. Its labels can even be identical,
        // so never offer the source id as a continuing board move.
        using var transfer = new DeckHistory(DeckChange.Move, from: source.Name, to: target.Name);
        source.UpdatedAt = now;
        target.UpdatedAt = now;
        await _context.SaveChangesAsync(ct);

        return new MoveCardResultDto
        {
            Target = DomainMapper.ToDto(targetRow, def, target.IsDeck),
            SourceRemainder = emptied ? null : DomainMapper.ToDto(card, def, source.IsDeck),
        };
    }

    public async Task<MoveCardsResultDto> MoveCardsAsync(
        Guid collectionId, string userId, MoveCardsRequest request, CancellationToken ct = default)
    {
        if (request.TargetCollectionId == collectionId)
            throw new InvalidResourceStateException("A card cannot be moved into the collection it is already in.");
        if (request.CardIds.Length == 0)
            throw new InvalidResourceStateException("Select at least one card to move.");
        // Before the source is read: forgetting it later would lose its new date.
        if (request.Seen is not null)
            ForgetStoredRows(_context, collectionId);

        var source = await OwnedCollectionAsync(collectionId, userId, "Source", ct);
        var target = await OwnedCollectionAsync(request.TargetCollectionId, userId, "Target", ct);

        var ids = request.CardIds.Distinct().ToArray();
        var cards = await _context.CollectionCards
            .Where(cc => cc.CollectionId == collectionId && ids.Contains(cc.Id))
            .ToListAsync(ct);

        // Silence here would move some cards and quietly skip others — say which are gone.
        if (cards.Count != ids.Length)
            throw new ResourceNotFoundException("One or more selected cards are no longer in this collection.");
        if (request.Seen is { } seen)
            CheckBulkSeen(cards, request.CardIds, seen);

        var targets = new FoldTargets(await _context.CollectionCards.Where(c => c.CollectionId == target.Id).ToListAsync(ct), ct);
        var moved = 0;
        var folded = 0;
        var copies = 0;
        foreach (var card in cards)
        {
            ct.ThrowIfCancellationRequested();
            var (targetRow, created) = await FoldIntoAsync(
                target, card, card.Quantity, card.QuantityFoil, ct, card.QuantityEtched, targets);
            if (created)
                moved++;
            else
                folded++;
            copies += card.Quantity + card.QuantityFoil + card.QuantityEtched;

            _history.RecordFinishes(
                source, card, CollectionCardEventType.MovedOut,
                -card.Quantity, -card.QuantityFoil, 0, 0, counterpart: target, quantityEtchedDelta: -card.QuantityEtched, quantityEtchedAfter: 0);
            _history.RecordFinishes(
                target, targetRow, CollectionCardEventType.MovedIn,
                card.Quantity, card.QuantityFoil,
                targetRow.Quantity, targetRow.QuantityFoil, counterpart: source, quantityEtchedDelta: card.QuantityEtched, quantityEtchedAfter: targetRow.QuantityEtched);
        }

        _context.CollectionCards.RemoveRange(cards);

        var now = DateTime.UtcNow;
        using var transfer = new DeckHistory(DeckChange.Bulk, from: source.Name, to: target.Name);
        source.UpdatedAt = now;
        target.UpdatedAt = now;
        await _context.SaveChangesAsync(ct);

        return new MoveCardsResultDto
        {
            CardsMoved = moved,
            CardsFolded = folded,
            CopiesTransferred = copies,
            RemovedCardIds = [.. cards.Select(c => c.Id)],
        };
    }

    public async Task<MergeCollectionsResultDto> MergeCollectionsAsync(
        Guid targetCollectionId, string userId, MergeCollectionsRequest request, CancellationToken ct = default)
    {
        if (request.SourceCollectionId == targetCollectionId)
            throw new InvalidResourceStateException("A collection cannot be merged into itself.");

        var target = await OwnedCollectionAsync(targetCollectionId, userId, "Target", ct);
        await using var transaction = _context.Database.CurrentTransaction is null ? await _context.Database.BeginTransactionAsync(ct) : null;
        var source = await OwnedCollectionAsync(request.SourceCollectionId, userId, "Source", ct);

        var sourceCards = await _context.CollectionCards
            .Where(cc => cc.CollectionId == request.SourceCollectionId)
            .ToListAsync(ct);

        var targets = new FoldTargets(await _context.CollectionCards.Where(c => c.CollectionId == target.Id).ToListAsync(ct), ct);
        var moved = 0;
        var folded = 0;
        var copies = 0;
        foreach (var card in sourceCards)
        {
            ct.ThrowIfCancellationRequested();
            var (targetRow, created) = await FoldIntoAsync(target, card, card.Quantity, card.QuantityFoil, ct, card.QuantityEtched, targets);
            if (created)
                moved++;
            else
                folded++;
            copies += card.Quantity + card.QuantityFoil + card.QuantityEtched;

            _history.RecordFinishes(
                source, card, CollectionCardEventType.MovedOut,
                -card.Quantity, -card.QuantityFoil, 0, 0, counterpart: target, quantityEtchedDelta: -card.QuantityEtched, quantityEtchedAfter: 0);
            _history.RecordFinishes(
                target, targetRow, CollectionCardEventType.MovedIn,
                card.Quantity, card.QuantityFoil,
                targetRow.Quantity, targetRow.QuantityFoil, counterpart: source, quantityEtchedDelta: card.QuantityEtched, quantityEtchedAfter: targetRow.QuantityEtched);
        }

        // The source rows are gone either way — the copies now live in the target.
        _context.CollectionCards.RemoveRange(sourceCards);

        var now = DateTime.UtcNow;
        using var bulk = new DeckHistory(DeckChange.Bulk, from: source.Name, to: target.Name);
        target.UpdatedAt = now;
        source.UpdatedAt = now;
        if (request.DeleteSource)
            source.DeletedAt = now;

        await _context.SaveChangesAsync(ct);

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return new MergeCollectionsResultDto
        {
            CardsMoved = moved,
            CardsFolded = folded,
            CopiesTransferred = copies,
            SourceDeleted = request.DeleteSource,
            Target = Header(target),
        };
    }

    // ---- Deck methods ----

    public Task<DeckDto[]> GetUserDecksAsync(string userId, CancellationToken ct = default) =>
        DeckList.ReadAsync(_context, _scryfallService, userId, _imageHost, ct);

    public Task<DeckDetailDto?> GetDeckAsync(Guid deckId, string userId, CancellationToken ct = default) =>
        ReadDeckAsync(_context, deckId, userId, _scryfallService.ResolveForEntryAsync, ct);

    internal static async Task<DeckDetailDto?> ReadDeckAsync(MtgEngineDbContext db, Guid deckId, string userId,
        Func<CollectionCard, CancellationToken, Task<CardDefinition?>> resolve, CancellationToken ct)
    {
        var deck = await DeckCategoryService.ReadWithCardsAsync(db,
            db.Collections.Where(c => c.Id == deckId && c.UserId == userId && c.IsDeck), ct);

        if (deck == null)
            return null;

        var isPublished = await db.ForumPosts.AnyAsync(p => p.DeckId == deckId, ct);

        var cards = new List<CollectionCardDto>();
        var resolved = new List<(CollectionCard Row, CardDefinition? Card)>();
        foreach (var card in deck.Cards)
        {
            var cardDef = await resolve(card, ct);
            cards.Add(DomainMapper.ToDto(card, cardDef, isDeck: true) with
            {
                SuggestedCategory = card.CategoryIds.Length == 0 && cardDef is not null ? DeckCategoryRules.Suggest(cardDef) : null,
            });
            resolved.Add((card, cardDef));
        }

        return new DeckDetailDto
        {
            Id = deck.Id,
            Categories = DeckCategoryService.Ordered(deck),
            SuggestedCategories = DeckCategoryRules.Names,
            FolderId = deck.FolderId,
            Name = deck.Name,
            CoverUri = deck.CoverUri,
            Format = deck.Format,
            CommanderOracleId = deck.CommanderOracleId,
            SecondaryCommanderOracleId = deck.SecondaryCommanderOracleId,
            Tags = [.. deck.Tags],
            Notes = deck.Notes,
            IsPublished = isPublished,
            CreatedAt = deck.CreatedAt,
            UpdatedAt = deck.UpdatedAt,
            Cards = [.. cards],
            Legality = DeckLegality.ForFormat(deck.Format)?.Evaluate(deck, resolved),
        };
    }

    public async Task<DeckLegalityDto?> GetDeckLegalityAsync(Guid deckId, string userId, CancellationToken ct)
    {
        var deck = await _context.Collections
            .AsNoTracking()
            .Where(c => c.Id == deckId && c.UserId == userId && c.IsDeck)
            .Include(c => c.Cards.Where(card => card.Board != "maybe"))
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Deck not found");
        var rules = DeckLegality.ForFormat(deck.Format);
        if (rules is null)
            return null;

        var resolved = new List<(CollectionCard Row, CardDefinition? Card)>();
        foreach (var card in deck.Cards)
            resolved.Add((card, rules.NeedsDefinition(card) ? await _scryfallService.ResolveForEntryAsync(card, ct) : null));
        return rules.Evaluate(deck, resolved);
    }

    private const string CommanderFormat = "commander";
    private const string BrawlFormat = "brawl";

    internal static bool HasCommanders(string? format) => format is CommanderFormat or BrawlFormat;

    /// <summary>
    /// One rule for every screen that sets a format: a deck has commanders only in Commander
    /// (CR 903.3) and in its Brawl option (CR 903.12c), which keeps the Commander rules for partners
    /// (CR 903.12a, 702.124a). Any other format, or none, clears both.
    /// </summary>
    private static void KeepCommandersOnlyWhereTheFormatHasThem(Collection deck)
    {
        if (HasCommanders(deck.Format))
            return;
        deck.CommanderOracleId = null;
        deck.SecondaryCommanderOracleId = null;
    }

    public async Task<DeckDetailDto> CreateDeckAsync(string userId, CreateDeckRequest request, CancellationToken ct = default)
    {
        await using var tx = request.FolderId.HasValue && _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(ct) : null;
        await DeckLibraryService.EnsureFolderAsync(_context, userId, request.FolderId, ct);
        var deck = NewDeck(userId, request);
        _context.Collections.Add(deck);
        await _context.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        return new DeckDetailDto
        {
            Id = deck.Id,
            SuggestedCategories = DeckCategoryRules.Names,
            FolderId = deck.FolderId,
            Name = deck.Name,
            CoverUri = deck.CoverUri,
            Format = deck.Format,
            CommanderOracleId = deck.CommanderOracleId,
            SecondaryCommanderOracleId = deck.SecondaryCommanderOracleId,
            CreatedAt = deck.CreatedAt,
            UpdatedAt = deck.UpdatedAt,
            Cards = [],
            Legality = DeckLegality.ForFormat(deck.Format)?.Evaluate(deck, []),
        };
    }

    private static Collection NewDeck(string userId, CreateDeckRequest request)
    {
        var deck = new Collection(userId, request.Name, isDeck: true, coverUri: request.CoverUri)
        {
            FolderId = request.FolderId,
            Format = request.Format,
            CommanderOracleId = CardId.Normalize(request.CommanderOracleId),
            SecondaryCommanderOracleId = CardId.Normalize(request.SecondaryCommanderOracleId),
        };
        KeepCommandersOnlyWhereTheFormatHasThem(deck);
        return deck;
    }

    // Rows are merged in memory and nothing is read, so the write lock is held for the inserts
    // alone. The history entry is what adding card by card leaves: the empty deck before, and
    // every copy counted.
    public async Task<Guid> CreateDeckWithCardsAsync(
        string userId, CreateDeckRequest request, IReadOnlyList<PreparedCardAdd> adds, DeckCopySeed? copy, CancellationToken ct)
    {
        await DeckLibraryService.EnsureFolderAsync(_context, userId, request.FolderId, ct);
        var deck = NewDeck(userId, request);
        if (copy is not null)
        {
            deck.Id = copy.Id;
            deck.Categories = [.. copy.Categories];
        }
        _context.Collections.Add(deck);
        var now = DateTime.UtcNow;
        var rows = new Dictionary<(string, string?, string, string), CollectionCard>();
        foreach (var (add, pinned, display, categoryIds) in adds)
        {
            ct.ThrowIfCancellationRequested();
            var board = NormalizeBoard(add.Board);
            var language = CollectionMetadataService.NormalizeLanguage(add.Language);
            var key = (add.OracleId, add.ScryfallId, board, language);
            var created = !rows.TryGetValue(key, out var row);
            if (created)
            {
                var priced = add.ScryfallId is null ? display : pinned;
                row = new CollectionCard(deck.Id, add.OracleId, add.ScryfallId, quantity: 0, board: board)
                {
                    Language = language,
                    PriceUsdAtAdd = priced?.Prices.Usd,
                    PriceUsdFoilAtAdd = priced?.Prices.UsdFoil,
                    PriceUsdEtchedAtAdd = priced?.Prices.UsdEtched,
                };
                rows.Add(key, row);
                _context.CollectionCards.Add(row);
            }
            row!.Quantity += add.Quantity;
            row.QuantityFoil += add.QuantityFoil;
            row.QuantityEtched += add.QuantityEtched ?? 0;
            if (categoryIds is not null)
                row.CategoryIds = [.. row.CategoryIds.Union(categoryIds).Take(DeckCategory.MaxPerCard)];
            CollectionFinishData.Initialize(row, add.Quantity, add.QuantityFoil, add.QuantityEtched ?? 0, display, now, keepAll: true);
            _history.RecordFinishes(deck, row,
                created ? CollectionCardEventType.Added : CollectionCardEventType.QuantityChanged,
                add.Quantity, add.QuantityFoil, row.Quantity, row.QuantityFoil,
                setCode: display?.SetCode, priceUsd: display?.Prices.Usd,
                quantityEtchedDelta: add.QuantityEtched ?? 0, quantityEtchedAfter: row.QuantityEtched);
        }
        var entry = await DeckHistory.CaptureAsync(_context, new()
        {
            DeckId = deck.Id,
            Kind = DeckChange.Create,
            To = deck.Name,
            Count = rows.Values.Sum(r => r.Quantity + r.QuantityFoil + r.QuantityEtched),
        }, ct);
        if (rows.Count > 0)
            entry!.To = null;
        await _context.SaveChangesAsync(ct);
        return deck.Id;
    }

    /// <summary>
    /// Merge patch: only the fields present in the request change (see <see cref="UpdateDeckRequest"/>).
    /// A deck always keeps a name, and a format change keeps commanders only where the format has them.
    /// </summary>
    public async Task<DeckDetailDto> UpdateDeckAsync(Guid deckId, string userId, UpdateDeckRequest request, CancellationToken ct = default)
    {
        if (request.HasName && string.IsNullOrWhiteSpace(request.Name))
            throw new InvalidRequestException("Deck name is required");

        await using var tx = request.HasFolderId && _context.Database.CurrentTransaction is null
            ? await _context.Database.BeginTransactionAsync(ct) : null;
        var deck = await _context.Collections
            .Where(c => c.Id == deckId && c.UserId == userId && c.IsDeck)
            .FirstOrDefaultAsync(ct)
            ?? throw new ResourceNotFoundException("Deck not found");

        if (request.HasFolderId && request.FolderId != deck.FolderId)
        {
            await DeckLibraryService.EnsureFolderAsync(_context, userId, request.FolderId, ct);
            deck.FolderId = request.FolderId;
            deck.DeckOrder = null;
        }
        if (request.HasName)
            deck.Name = request.Name!;
        if (request.HasCoverUri)
        {
            RequireCover(request.CoverUri, deck.CoverUri);
            deck.CoverUri = request.CoverUri;
        }
        if (request.HasFormat)
            deck.Format = request.Format;
        if (request.HasCommanderOracleId)
            deck.CommanderOracleId = CardId.Normalize(request.CommanderOracleId);
        if (request.HasSecondaryCommanderOracleId)
            deck.SecondaryCommanderOracleId = CardId.Normalize(request.SecondaryCommanderOracleId);
        // Only a format change applies the rule: a rename or tag edit never touches the
        // commanders a deck already stores.
        if (request.HasFormat)
            KeepCommandersOnlyWhereTheFormatHasThem(deck);
        if (request.HasTags)
            // Normalize: the DTO caps the count; bound each tag's length here so one giant
            // tag can't slip past a per-element gap in model validation.
            deck.Tags = [.. (request.Tags ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim().Length > 60 ? t.Trim()[..60] : t.Trim())
                .Take(50)];
        if (request.HasNotes)
            deck.Notes = request.Notes;
        if (!request.HasFolderId || request.HasName || request.HasCoverUri || request.HasFormat ||
            request.HasCommanderOracleId || request.HasSecondaryCommanderOracleId || request.HasTags || request.HasNotes)
            deck.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);

        return await GetDeckAsync(deckId, userId, ct)
            ?? throw new InvalidOperationException("Failed to retrieve updated deck");
    }

    public async Task<bool> DeleteDeckAsync(Guid deckId, string userId, CancellationToken ct = default)
    {
        var deck = await _context.Collections
            .Where(c => c.Id == deckId && c.UserId == userId && c.IsDeck)
            .FirstOrDefaultAsync(ct);

        if (deck == null)
            return false;

        await SoftDeleteAsync(deck, ct);
        return true;
    }

}

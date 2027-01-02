using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Overridable no-op implementations of the wide service interfaces, so a test can supply
/// only the one or two methods it exercises.
/// </summary>
/// <remarks>
/// Every member throws by default rather than returning empty. A test that reaches an
/// unstubbed call has wandered outside what it meant to cover, and should say so loudly
/// instead of quietly asserting against a blank result.
/// </remarks>
public abstract class StubScryfallService : IScryfallService
{
    private static T NotStubbed<T>(string member) =>
        throw new NotSupportedException($"{member} was called but this test did not stub it.");

    public virtual Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
        NotStubbed<Task<CardDefinition?>>(nameof(GetByOracleIdAsync));

    public virtual Task<CardDefinition?> GetByNameAsync(string name) =>
        NotStubbed<Task<CardDefinition?>>(nameof(GetByNameAsync));

    public virtual Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId) =>
        NotStubbed<Task<CardDefinition?>>(nameof(GetByScryfallIdAsync));

    public virtual Task<PrintingDto[]> GetPrintingsAsync(string oracleId) =>
        NotStubbed<Task<PrintingDto[]>>(nameof(GetPrintingsAsync));

    public virtual Task<RulingDto[]> GetRulingsAsync(string oracleId) =>
        NotStubbed<Task<RulingDto[]>>(nameof(GetRulingsAsync));

    public virtual Task<SetSummaryDto[]> GetSetsAsync(string? filterQuery = null, string? colorMode = null, bool matchCase = false, bool matchWord = false, bool useRegex = false) =>
        NotStubbed<Task<SetSummaryDto[]>>(nameof(GetSetsAsync));

    public virtual Task<CardDefinition[]> SearchAsync(
        string query, int limit = 20, int offset = 0, string sortBy = "name", string sortDir = "asc",
        bool matchCase = false, bool matchWord = false, bool useRegex = false) =>
        NotStubbed<Task<CardDefinition[]>>(nameof(SearchAsync));

    public virtual Task<IReadOnlySet<string>> GetRecentSetCodesAsync(int monthsBack = 6, int? maxSets = null) =>
        NotStubbed<Task<IReadOnlySet<string>>>(nameof(GetRecentSetCodesAsync));

    public virtual Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null) =>
        NotStubbed<Task<IReadOnlyList<RecentSetDto>>>(nameof(GetRecentSetsAsync));

    public virtual Task<string[]> GetRecentCardNamesAsync(
        IReadOnlySet<string> setCodes, IReadOnlySet<ManaColor> commanderColors,
        IReadOnlySet<string>? allowedRarities = null, bool debutOnly = false) =>
        NotStubbed<Task<string[]>>(nameof(GetRecentCardNamesAsync));

    public virtual Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
        IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
        IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
        CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
        int limit = 50, int offset = 0) =>
        NotStubbed<Task<(CardDefinition[], int)>>(nameof(GetCandidatePoolAsync));

    public virtual Task<IReadOnlyDictionary<CardRole, string[]>> GetLegalCardsByRoleAsync(
        IReadOnlySet<ManaColor> commanderColors, int perRoleLimit, decimal? maxUsd = null) =>
        NotStubbed<Task<IReadOnlyDictionary<CardRole, string[]>>>(nameof(GetLegalCardsByRoleAsync));

    public virtual Task<CardDefinition[]> SearchCommandersAsync(
        string? nameQuery, int limit = 100, string? setCode = null) =>
        NotStubbed<Task<CardDefinition[]>>(nameof(SearchCommandersAsync));

    // The service takes a token; a stub's answer is immediate, so it honours one that is
    // already cancelled and hands the rest to the override above. A test about cancelling
    // mid-call writes its own fake.
    private static Task<T> Honour<T>(Func<Task<T>> answer, CancellationToken ct) =>
        ct.IsCancellationRequested ? Task.FromCanceled<T>(ct) : answer();

    Task<CardDefinition?> ICardLookup.GetByOracleIdAsync(string oracleId, CancellationToken ct) =>
        Honour(() => GetByOracleIdAsync(oracleId), ct);

    Task<CardDefinition?> ICardLookup.GetByNameAsync(string name, CancellationToken ct) =>
        Honour(() => GetByNameAsync(name), ct);

    Task<CardDefinition?> ICardLookup.GetByScryfallIdAsync(string scryfallId, CancellationToken ct) =>
        Honour(() => GetByScryfallIdAsync(scryfallId), ct);

    Task<PrintingDto[]> ICardLookup.GetPrintingsAsync(string oracleId, CancellationToken ct) =>
        Honour(() => GetPrintingsAsync(oracleId), ct);

    Task<RulingDto[]> ICardLookup.GetRulingsAsync(string oracleId, CancellationToken ct) =>
        Honour(() => GetRulingsAsync(oracleId), ct);

    Task<SetSummaryDto[]> IScryfallService.GetSetsAsync(string? filterQuery, string? colorMode, bool matchCase, bool matchWord, bool useRegex, CancellationToken ct) =>
        Honour(() => GetSetsAsync(filterQuery, colorMode, matchCase, matchWord, useRegex), ct);

    Task<CardDefinition[]> IScryfallService.SearchAsync(string query, int limit, int offset, string sortBy,
        string sortDir, bool matchCase, bool matchWord, bool useRegex, string? colorMode, bool literalName, CancellationToken ct) =>
        Honour(() => SearchAsync(query, limit, offset, sortBy, sortDir, matchCase, matchWord, useRegex), ct);

    Task<IReadOnlySet<string>> IScryfallService.GetRecentSetCodesAsync(int monthsBack, int? maxSets, CancellationToken ct) =>
        Honour(() => GetRecentSetCodesAsync(monthsBack, maxSets), ct);

    Task<IReadOnlyList<RecentSetDto>> IScryfallService.GetRecentSetsAsync(int monthsBack, int? maxSets, CancellationToken ct) =>
        Honour(() => GetRecentSetsAsync(monthsBack, maxSets), ct);

    Task<string[]> IScryfallService.GetRecentCardNamesAsync(IReadOnlySet<string> setCodes, IReadOnlySet<ManaColor> commanderColors,
        IReadOnlySet<string>? allowedRarities, bool debutOnly, CancellationToken ct) =>
        Honour(() => GetRecentCardNamesAsync(setCodes, commanderColors, allowedRarities, debutOnly), ct);

    Task<(CardDefinition[] Cards, int Total)> IScryfallService.GetCandidatePoolAsync(IReadOnlySet<ManaColor> commanderColors,
        CardDefinition? commander, string? query, IReadOnlySet<string>? setCodes, bool gameChangersOnly, CardType types,
        int? cmcMin, int? cmcMax, int limit, int offset, CancellationToken ct) =>
        Honour(() => GetCandidatePoolAsync(commanderColors, commander, query, setCodes, gameChangersOnly, types, cmcMin, cmcMax, limit, offset), ct);

    Task<IReadOnlyDictionary<CardRole, string[]>> IScryfallService.GetLegalCardsByRoleAsync(
        IReadOnlySet<ManaColor> commanderColors, int bracket, decimal? maxUsd, CancellationToken ct) =>
        Honour(() => GetLegalCardsByRoleAsync(commanderColors, bracket, maxUsd), ct);

    Task<CardDefinition[]> IScryfallService.SearchCommandersAsync(string? nameQuery, int limit, string? setCode, CancellationToken ct) =>
        Honour(() => SearchCommandersAsync(nameQuery, limit, setCode), ct);
}

/// <inheritdoc cref="StubScryfallService"/>
public abstract class StubSynergyService : ISynergyService
{
    private static T NotStubbed<T>(string member) =>
        throw new NotSupportedException($"{member} was called but this test did not stub it.");

    public virtual Task<SynergyResultDto> GetSynergyAsync(SynergyRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<SynergyResultDto>>(nameof(GetSynergyAsync));

    public virtual Task<DeckScoreDto> ScoreDeckAsync(Guid deckId, string userId, CancellationToken ct = default) =>
        NotStubbed<Task<DeckScoreDto>>(nameof(ScoreDeckAsync));

    public virtual Task<ScoredCardDto[]> ScoreCardsAsync(
        string commanderOracleId, IReadOnlyList<string> cardOracleIds,
        ScoringMode mode = ScoringMode.Ideal, DeckProfile? profile = null,
        IReadOnlyList<string>? focus = null, CancellationToken ct = default) =>
        NotStubbed<Task<ScoredCardDto[]>>(nameof(ScoreCardsAsync));
}

/// <inheritdoc cref="StubScryfallService"/>
public abstract class StubCollectionService : ICollectionService
{
    public virtual Task<bool> ReplaceCardCopiesAsync(Guid deckId, string userId, string outOracleId,
        AddCardToCollectionRequest incoming, CancellationToken ct = default) =>
        throw new NotSupportedException("Atomic replacement was not stubbed.");

    private static T NotStubbed<T>(string member) =>
        throw new NotSupportedException($"{member} was called but this test did not stub it.");

    public virtual Task<CollectionDto[]> GetUserCollectionsAsync(string userId, CancellationToken ct = default) =>
        NotStubbed<Task<CollectionDto[]>>(nameof(GetUserCollectionsAsync));

    public virtual Task<CollectionDetailDto?> GetCollectionAsync(Guid collectionId, string userId, CancellationToken ct = default) =>
        NotStubbed<Task<CollectionDetailDto?>>(nameof(GetCollectionAsync));

    public virtual Task<string[]> GetOwnedOracleIdsAsync(string userId, CancellationToken ct = default) =>
        NotStubbed<Task<string[]>>(nameof(GetOwnedOracleIdsAsync));

    public virtual Task<CollectionDetailDto> CreateCollectionAsync(string userId, CreateCollectionRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<CollectionDetailDto>>(nameof(CreateCollectionAsync));

    public virtual Task<CollectionDetailDto> UpdateCollectionAsync(
        Guid collectionId, string userId, UpdateCollectionRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<CollectionDetailDto>>(nameof(UpdateCollectionAsync));

    public virtual Task<bool> DeleteCollectionAsync(Guid collectionId, string userId, CancellationToken ct = default) =>
        NotStubbed<Task<bool>>(nameof(DeleteCollectionAsync));

    public virtual Task<(CollectionCardDto Card, bool Created)> AddCardToCollectionAsync(
        Guid collectionId, string userId, AddCardToCollectionRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<(CollectionCardDto, bool)>>(nameof(AddCardToCollectionAsync));

    public virtual Task<PreparedCardAdd> PrepareAddAsync(AddCardToCollectionRequest request, CancellationToken ct) =>
        NotStubbed<Task<PreparedCardAdd>>(nameof(PrepareAddAsync));

    public virtual Task<(CollectionCardDto Card, bool Created)> AddPreparedCardAsync(
        Guid collectionId, string userId, PreparedCardAdd add, CancellationToken ct) =>
        NotStubbed<Task<(CollectionCardDto, bool)>>(nameof(AddPreparedCardAsync));

    public virtual Task<Func<Task<CardUpdateDto>>> PrepareUpdateAsync(
        Guid collectionId, Guid cardId, string userId, UpdateCollectionCardRequest request, CancellationToken ct) =>
        NotStubbed<Task<Func<Task<CardUpdateDto>>>>(nameof(PrepareUpdateAsync));

    public virtual Task<Func<Task<DeckBulkResultDto>>> PrepareDeckEditAsync(Guid deckId, string userId, DeckBulkRequest request, CancellationToken ct) =>
        NotStubbed<Task<Func<Task<DeckBulkResultDto>>>>(nameof(PrepareDeckEditAsync));

    public virtual Task<Func<Task<MoveCardResultDto>>> PrepareMoveAsync(
        Guid collectionId, Guid cardId, string userId, MoveCardRequest request, CancellationToken ct) =>
        NotStubbed<Task<Func<Task<MoveCardResultDto>>>>(nameof(PrepareMoveAsync));

    public virtual Task<bool> RemoveCardFromCollectionAsync(Guid collectionId, Guid cardId, string userId, SeenCollectionCard? seen, CancellationToken ct) =>
        NotStubbed<Task<bool>>(nameof(RemoveCardFromCollectionAsync));

    public virtual Task<MoveCardsResultDto> MoveCardsAsync(
        Guid collectionId, string userId, MoveCardsRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<MoveCardsResultDto>>(nameof(MoveCardsAsync));

    public virtual Task<MergeCollectionsResultDto> MergeCollectionsAsync(
        Guid targetCollectionId, string userId, MergeCollectionsRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<MergeCollectionsResultDto>>(nameof(MergeCollectionsAsync));

    public virtual Task<DeckDto[]> GetUserDecksAsync(string userId, CancellationToken ct = default) =>
        NotStubbed<Task<DeckDto[]>>(nameof(GetUserDecksAsync));

    public virtual Task<DeckDetailDto?> GetDeckAsync(Guid deckId, string userId, CancellationToken ct = default) =>
        NotStubbed<Task<DeckDetailDto?>>(nameof(GetDeckAsync));

    public virtual Task<Guid> CreateDeckWithCardsAsync(string userId, CreateDeckRequest request, IReadOnlyList<PreparedCardAdd> adds, DeckCopySeed? copy, CancellationToken ct = default) =>
        NotStubbed<Task<Guid>>(nameof(CreateDeckWithCardsAsync));

    public virtual Task<DeckDetailDto> CreateDeckAsync(string userId, CreateDeckRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<DeckDetailDto>>(nameof(CreateDeckAsync));

    public virtual Task<DeckDetailDto> UpdateDeckAsync(Guid deckId, string userId, UpdateDeckRequest request, CancellationToken ct = default) =>
        NotStubbed<Task<DeckDetailDto>>(nameof(UpdateDeckAsync));

    public virtual Task<bool> DeleteDeckAsync(Guid deckId, string userId, CancellationToken ct = default) =>
        NotStubbed<Task<bool>>(nameof(DeleteDeckAsync));

    public virtual Task<DeckLegalityDto?> GetDeckLegalityAsync(Guid deckId, string userId, CancellationToken ct) =>
        NotStubbed<Task<DeckLegalityDto?>>(nameof(GetDeckLegalityAsync));
}

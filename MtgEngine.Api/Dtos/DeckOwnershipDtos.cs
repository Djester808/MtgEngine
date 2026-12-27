namespace MtgEngine.Api.Dtos;

/// <summary>Private inventory and replacement costs for one saved deck.</summary>
public sealed record DeckOwnershipDto(Guid DeckId, DeckOwnershipCardDto[] Cards, DeckOwnershipTotalsDto Totals);

public sealed record DeckOwnershipCardDto(
    string OracleId, string Name, int Needed, int Maybe, int Owned, int Assumed, int Missing, bool? ExactPrintingOwned,
    decimal? PriceUsd, decimal? MissingPriceUsd, int UnpricedCopies, int UnpricedMissingCopies,
    DeckMissingCopiesDto[] MissingCopies, DeckOwnershipLocationDto[] Locations, DeckOwnershipOtherDeckDto[] OtherDecks);

/// <summary>PriceUsd is per copy. Set and collector number describe the printing used for pricing.</summary>
public sealed record DeckMissingCopiesDto(
    string? ScryfallId, string? SetCode, string? CollectorNumber, string Finish, int Copies, decimal? PriceUsd);

public sealed record DeckOwnershipLocationDto(
    Guid CollectionId, string CollectionName, Guid? StorageLocationId, string? StorageLocationName, int Copies);

public sealed record DeckOwnershipOtherDeckDto(Guid DeckId, string Name, int Copies);

public sealed record DeckOwnershipTotalsDto(
    int Needed, int Maybe, int Owned, int Assumed, int Missing, decimal? PriceUsd, decimal? MissingPriceUsd,
    int UnpricedCopies, int UnpricedMissingCopies, string[] UnpricedCards);

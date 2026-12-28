using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// Want at least <paramref name="Quantity"/> copies of a card (#119). The count is raised to the
/// request's, never added to it and never lowered, so a retried request changes nothing.
/// </summary>
public sealed record AddToWishlistRequest(
    [CardId] string OracleId,
    [Range(1, 99)] int Quantity = 1);

/// <summary>Use the deck ownership read's default assumption for basic lands unless opted in.</summary>
public sealed record AddMissingFromDeckRequest(bool IncludeBasicLands = false);

/// <summary>What a wishlist add changed: cards whose wanted count rose, and cards already wanted enough.</summary>
public sealed record WishlistAddResultDto(Guid WishlistId, int CardsAdded, int CardsUnchanged);

/// <summary>
/// A card the caller's decks need more copies of than the caller owns (#119). <c>Missing</c> is
/// the largest single deck's need less the owned copies; <c>Decks</c> are the decks that need more
/// than are owned, by name.
/// </summary>
public sealed record WantedCardDto(string OracleId, string Name, int Missing, string[] Decks);

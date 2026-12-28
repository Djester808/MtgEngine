using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>The caller's wishlist and what their decks still want (#119).</summary>
[Authorize]
[ApiController]
[Route("api/wishlist")]
public sealed class WishlistController(WishlistService wishlist) : ControllerBase
{
    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    /// <summary>Want at least this many copies of one card. A retry changes nothing.</summary>
    [HttpPost("cards")]
    public Task<WishlistAddResultDto> Add([FromBody] AddToWishlistRequest request, CancellationToken ct) =>
        wishlist.AddAsync(UserId, request, ct);

    /// <summary>Want the missing copies reported by deck ownership, assuming basic lands unless requested.</summary>
    [HttpPost("from-deck/{deckId:guid}")]
    public Task<WishlistAddResultDto> AddMissingFromDeck(Guid deckId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AddMissingFromDeckRequest? request, CancellationToken ct) =>
        wishlist.AddMissingFromDeckAsync(UserId, deckId, request?.IncludeBasicLands ?? false, ct);

    /// <summary>Cards the caller's decks need more copies of than the caller owns.</summary>
    [HttpGet("wanted-by-decks")]
    public Task<WantedCardDto[]> WantedByDecks(CancellationToken ct) => wishlist.WantedByDecksAsync(UserId, ct);
}

using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/decks/{deckId:guid}/ownership")]
public sealed class DeckOwnershipController(DeckOwnershipService ownership) : ControllerBase
{
    private const string InvalidOption = "includeBasicLands must be true or false.";

    /// <summary>What the caller owns of their deck, where it is, and what the missing copies cost.</summary>
    [HttpGet]
    [ProducesResponseType<DeckOwnershipDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeckOwnershipDto>> Get(Guid deckId, CancellationToken ct,
        [FromQuery, StringLength(5, ErrorMessage = InvalidOption), RegularExpression("^(?i:true|false)$", ErrorMessage = InvalidOption)]
        string? includeBasicLands = null)
    {
        Response.Headers.CacheControl = "no-store";
        return await ownership.GetAsync(User.RequiredClaim(ClaimTypes.NameIdentifier), deckId,
            string.Equals(includeBasicLands, "true", StringComparison.OrdinalIgnoreCase), ct);
    }
}

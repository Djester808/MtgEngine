using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/decks/{deckId:guid}/arrangement")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
public sealed class DeckArrangementController(DeckArrangementService arrangements) : ControllerBase
{
    private string Owner => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [HttpGet]
    [ProducesResponseType<DeckArrangementDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<DeckArrangementDto>> Get(Guid deckId, CancellationToken ct) =>
        Ok(await arrangements.GetAsync(Owner, deckId, ct));

    [HttpPut]
    [RequestSizeLimit(DeckArrangement.MaxBodyBytes)]
    [ProducesResponseType<DeckArrangementVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult<DeckArrangementVersionDto>> Save(Guid deckId, SaveArrangementRequest request, CancellationToken ct) =>
        Ok(await arrangements.SaveAsync(Owner, deckId, request, ct));
}

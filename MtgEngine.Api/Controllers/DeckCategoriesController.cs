using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/decks/{deckId:guid}/categories")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
public sealed class DeckCategoriesController(DeckCategoryService categories) : ControllerBase
{
    private string Owner => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [HttpGet]
    [ProducesResponseType<DeckCategoryDto[]>(StatusCodes.Status200OK)]
    public async Task<ActionResult<DeckCategoryDto[]>> List(Guid deckId, CancellationToken ct) =>
        Ok(await categories.ListAsync(Owner, deckId, ct));

    [HttpPost]
    [ProducesResponseType<DeckCategoryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeckCategoryDto>> Create(Guid deckId, DeckCategoryRequest request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await categories.SaveAsync(Owner, deckId, null, request, ct));

    [HttpPut("{categoryId:guid}")]
    [ProducesResponseType<DeckCategoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DeckCategoryDto>> Rename(Guid deckId, Guid categoryId, DeckCategoryRequest request, CancellationToken ct) =>
        Ok(await categories.SaveAsync(Owner, deckId, categoryId, request, ct));

    [HttpPut("order")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Order(Guid deckId, CategoryOrderRequest request, CancellationToken ct)
    {
        await categories.OrderAsync(Owner, deckId, request.CategoryIds, ct);
        return NoContent();
    }

    [HttpDelete("{categoryId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid deckId, Guid categoryId, CancellationToken ct)
    {
        await categories.DeleteAsync(Owner, deckId, categoryId, ct);
        return NoContent();
    }

    [HttpPut("cards")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Assign(Guid deckId, CardCategoriesRequest request, CancellationToken ct)
    {
        await categories.AssignAsync(Owner, deckId, request, ct);
        return NoContent();
    }
}

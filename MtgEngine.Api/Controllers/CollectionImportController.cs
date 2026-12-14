using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Imports a CSV collection export from ManaBox, Moxfield, Archidekt or TCGplayer (#116): a
/// preview that writes nothing, then a commit of the rows the user kept, which offers Undo.
/// </summary>
/// <remarks>
/// The upload rides the 2 MB request body cap every endpoint has (#67); a real export of 5,000
/// card rows is well under it, so the import does not raise the cap with its own
/// <c>[RequestSizeLimit]</c>.
/// </remarks>
[Authorize]
[ApiController]
[Route("api/collections/{collectionId:guid}/import")]
[EnableRateLimiting(RateLimitPolicies.Import)]
public sealed class CollectionImportController(CollectionImportService importer, UndoableCollectionChanges changes) : ControllerBase
{
    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [HttpPost("preview")]
    public async Task<ActionResult<CollectionImportPreviewDto>> Preview(Guid collectionId, IFormFile? file,
        [FromQuery, AllowedValues(null, CollectionImportFormat.ManaBox, CollectionImportFormat.Moxfield, CollectionImportFormat.Archidekt, CollectionImportFormat.Tcgplayer)] string? source,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        await using var stream = file?.OpenReadStream();
        return Ok(await importer.PreviewAsync(collectionId, UserId, stream, file?.Length ?? 0, source, ct));
    }

    [HttpPost]
    public async Task<ActionResult<CollectionImportResultDto>> Import(Guid collectionId, [FromBody] CollectionImportRequest request, CancellationToken ct) =>
        Ok(CollectionUndoHeaders.Apply(Response, await changes.ImportAsync(collectionId, UserId, request, ct)));
}

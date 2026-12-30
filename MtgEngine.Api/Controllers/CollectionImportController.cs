using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Errors;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Imports a CSV collection export from ManaBox, Moxfield, Archidekt or TCGplayer (#116): a
/// preview that writes nothing, then a commit of the rows the user kept, which offers Undo.
/// </summary>
/// <remarks>
/// The preview takes a file of up to 2 MB, the figure the import sheet states, so its body limit
/// is 2 MB plus the multipart envelope rather than the 2 MB global cap (#67), which refused a
/// file a few hundred bytes under 2 MB. Too large is a 413 either way: from Kestrel past the
/// body limit (<see cref="ReadFormFirstAttribute"/> keeps the form reader from turning that
/// into a 400), and from the service past 2 MB of file.
/// </remarks>
[Authorize]
[ApiController]
[Route("api/collections/{collectionId:guid}/import")]
[EnableRateLimiting(RateLimitPolicies.Import)]
public sealed class CollectionImportController(CollectionImportService importer, UndoableCollectionChanges changes) : ControllerBase
{
    private string UserId => User.RequiredClaim(ClaimTypes.NameIdentifier);

    [HttpPost("preview")]
    [RequestSizeLimit(CollectionImportLimits.MaxPreviewBodyBytes)]
    [ReadFormFirst]
    public async Task<ActionResult<CollectionImportPreviewDto>> Preview(Guid collectionId, IFormFile? file,
        [FromQuery, AllowedValues(null, CollectionImportFormat.FullCsv, CollectionImportFormat.ManaBox, CollectionImportFormat.Moxfield, CollectionImportFormat.Archidekt, CollectionImportFormat.Tcgplayer, CollectionTextList.Source)] string? source,
        [FromForm] CollectionImportSelection selection,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        await using var stream = file?.OpenReadStream();
        return Ok(await importer.PreviewAsync(collectionId, UserId, stream, file?.Length ?? 0, source, ct, selection.Lines()));
    }

    [HttpPost]
    public async Task<ActionResult<CollectionImportResultDto>> Import(Guid collectionId, [FromBody] CollectionImportRequest request, CancellationToken ct) =>
        Ok(CollectionUndoHeaders.Apply(Response, await changes.ImportAsync(collectionId, UserId, request, ct)));
}

using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>The caller's storage locations (#122).</summary>
[ApiController, Authorize, Route("api/storage-locations")]
public sealed class StorageLocationsController(StorageLocationService locations) : ControllerBase
{
    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet]
    public Task<StorageLocationDto[]> List(CancellationToken ct) => locations.ListAsync(Me, ct);

    /// <summary>201 for a new location, 200 with the existing one when the name is already taken.</summary>
    [HttpPost]
    public async Task<ActionResult<StorageLocationDto>> Create(StorageLocationRequest request, CancellationToken ct)
    {
        var result = await locations.CreateAsync(Me, request, ct).ConfigureAwait(false);
        return result.Created ? StatusCode(StatusCodes.Status201Created, result.Location) : Ok(result.Location);
    }

    [HttpPut("{locationId:guid}")]
    public Task<StorageLocationDto> Rename(Guid locationId, StorageLocationRequest request, CancellationToken ct) =>
        locations.RenameAsync(Me, locationId, request, ct);

    [HttpGet("{locationId:guid}/usage")]
    public Task<StorageLocationUsageDto> Usage(Guid locationId, CancellationToken ct) =>
        locations.UsageAsync(Me, locationId, ct);

    [HttpDelete("{locationId:guid}")]
    public async Task<IActionResult> Delete(Guid locationId, CancellationToken ct)
    {
        await locations.DeleteAsync(Me, locationId, ct).ConfigureAwait(false);
        return NoContent();
    }
}

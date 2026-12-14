using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class VisionController : ControllerBase
{
    private readonly CardVisionService _vision;

    public VisionController(CardVisionService vision) => _vision = vision;

    /// <remarks>
    /// The only JSON endpoint allowed past the global body limit: a camera frame is sent as
    /// base64. <see cref="IdentifyCardRequest"/> bounds the image and its media type.
    /// </remarks>
    [EnableRateLimiting(RateLimitPolicies.Ai)]
    [RequestSizeLimit(IdentifyCardRequest.MaxBodyBytes)]
    [HttpPost("identify-card")]
    public async Task<IActionResult> IdentifyCard([FromBody] IdentifyCardRequest request, CancellationToken ct)
    {
        // Returned as-is: cardName/setName are Scryfall-verified, and setName is null
        // when the printing could not be determined rather than a model guess.
        var result = await _vision.IdentifyCardAsync(request.ImageBase64, request.MediaType ?? "image/jpeg", ct);
        return Ok(result);
    }
}

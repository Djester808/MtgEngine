using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/preferences")]
public sealed class PreferencesController : ControllerBase
{
    private readonly IPreferencesService _preferences;

    // TryParse, not Parse: a token whose subject claim is not a Guid is an auth
    // problem (401), not a FormatException 500.
    private Guid? UserId =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public PreferencesController(IPreferencesService preferences) => _preferences = preferences;

    [HttpGet]
    public async Task<ActionResult<UserPreferencesDto>> GetPreferences(CancellationToken ct)
    {
        if (UserId is not { } userId)
            return Unauthorized();
        var prefs = await _preferences.GetAsync(userId, ct);
        return prefs is null ? NotFound() : Ok(prefs);
    }

    [HttpPut]
    public async Task<ActionResult<UserPreferencesDto>> UpdatePreferences([FromBody] UserPreferencesDto request, CancellationToken ct)
    {
        if (UserId is not { } userId)
            return Unauthorized();
        var prefs = await _preferences.ReplaceAsync(userId, request, ct);
        return prefs is null ? NotFound() : Ok(prefs);
    }
}

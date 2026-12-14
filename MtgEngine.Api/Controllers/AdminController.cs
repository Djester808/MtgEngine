using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// Development-only seeding tools. These endpoints delete data and launch scraping
/// jobs, so outside Development they answer 404 as if they did not exist — and they
/// additionally require a signed-in user, so a misconfigured environment name alone
/// never leaves them anonymous.
/// </summary>
[ApiController]
[Authorize]
[Route("api/admin")]
public sealed class AdminController : ControllerBase
{
    private readonly CommanderSeedJobs _jobs;
    private readonly IHostEnvironment _env;

    public AdminController(CommanderSeedJobs jobs, IHostEnvironment env)
    {
        _jobs = jobs;
        _env = env;
    }

    /// <summary>Deletes all seed data created by CommunityBot so you can re-seed cleanly.</summary>
    [HttpDelete("clear-seed")]
    public async Task<IActionResult> ClearSeed()
    {
        if (!_env.IsDevelopment())
            return NotFound();
        var result = await _jobs.TryClearAsync(HttpContext.RequestAborted);
        return result is null
            ? Conflict(new { message = "Seeding in progress — wait for it to finish first." })
            : Ok(new { message = result });
    }

    /// <summary>
    /// Seeds the database with community commander decks pulled from EDHREC + Scryfall.
    /// Runs in the background — poll logs or re-check commander list to confirm completion.
    /// </summary>
    [HttpPost("seed-commanders")]
    public IActionResult SeedCommanders(
        [FromQuery] int commanders = 50,
        [FromQuery] int decksEach = 10)
    {
        if (!_env.IsDevelopment())
            return NotFound();
        if (_jobs.TryQueueSeed(commanders, decksEach) is not { } seed)
            return Conflict(new { message = "Seeding already in progress." });

        return Accepted(new
        {
            message = $"Seeding {seed.Commanders} commanders × {seed.DecksEach} decks started in background.",
            hint = "Check API logs or GET /api/commanders for progress.",
        });
    }
}

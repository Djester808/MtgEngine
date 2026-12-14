using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services.Community;

namespace MtgEngine.Api.Controllers;

[ApiController, AllowAnonymous, EnableRateLimiting(RateLimitPolicies.PublicRead), Route("api/explore")]
public sealed class ExploreController(ExploreService service) : ControllerBase
{
    [HttpGet("search")]
    public Task<ExploreEntry[]> Search([FromQuery] string q = "", [FromQuery] string kind = "commander", CancellationToken ct = default) => service.Search(q, kind, ct);

    [HttpGet("directory")]
    public Task<ExploreDirectory> SearchDirectory([FromServices] ExploreDirectoryService directory, [FromQuery] string q = "", [FromQuery] string? identity = null, [FromQuery] string mode = "within", [FromQuery] string window = "all", [FromQuery] string sort = "decks", [FromQuery] string dir = "desc", [FromQuery] int page = 1, [FromQuery] int pageSize = 40, CancellationToken ct = default) => directory.Search(new(q, identity, mode, window, sort, dir, page, pageSize), ct);

    [HttpGet("commanders")]
    public Task<ExploreDirectory> Directory(CancellationToken ct) => service.Directory(ct);

    [HttpGet("commanders/{oracleId:guid}")]
    public Task<ExplorePage> Commander(string oracleId, [FromQuery] string variant = "", CancellationToken ct = default) =>
        service.Page(oracleId, "commander", variant, ct);

    [HttpGet("commanders/{oracleId:guid}/average")]
    public Task<ExplorePage> Average(string oracleId, [FromQuery] string variant = "", CancellationToken ct = default) =>
        service.Page(oracleId, "average", variant, ct);

    [HttpGet("cards/{oracleId:guid}")]
    public Task<ExplorePage> Card(string oracleId, CancellationToken ct) => service.Page(oracleId, "card", "", ct);
}

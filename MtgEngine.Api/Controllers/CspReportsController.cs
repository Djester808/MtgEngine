using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Security;

namespace MtgEngine.Api.Controllers;

/// <summary>
/// The <c>report-uri</c> of the client's Content-Security-Policy: a browser posts each
/// violation here, and it is logged as a warning.
/// </summary>
/// <remarks>
/// Anonymous, because a browser sends the report without the page's bearer token, and
/// capped three ways: the per-IP <see cref="RateLimitPolicies.CspReport"/> bucket, a
/// 16 KB body (past it, a 413) and the field limits on <see cref="CspViolationDto"/>.
/// </remarks>
[ApiController]
[AllowAnonymous]
[EnableRateLimiting(RateLimitPolicies.CspReport)]
[Route("api/csp-reports")]
public sealed class CspReportsController(ILogger<CspReportsController> logger) : ControllerBase
{
    /// <summary>The media type a browser uses for a <c>report-uri</c> post.</summary>
    public const string MediaType = "application/csp-report";

    [HttpPost]
    [RequestSizeLimit(16 * 1024)]
    public NoContentResult Report(CspReportRequest request)
    {
        CspViolationLog.Write(logger, request.Report!);
        return NoContent();
    }
}

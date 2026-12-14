using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Errors;

namespace MtgEngine.Api.Services;

/// <summary>
/// Translates service-layer exceptions into HTTP responses in one place.
/// </summary>
/// <remarks>
/// Previously every AI action repeated the same try/catch, and the mappings had drifted:
/// a missing deck surfaced as 503, and the vision endpoint returned 200 with an error
/// string where the others returned 502. Centralising it means a caller can handle
/// failure the same way for every endpoint.
/// <para>
/// The response goes out through <see cref="IProblemDetailsService"/>, so it has the same
/// shape as the problems the framework writes itself (a 404 from <c>NotFound()</c>, a 400 from
/// model validation): <c>application/problem+json</c>, with <c>type</c> and <c>traceId</c>.
/// Controllers that used to catch and answer locally now throw to here, and their callers
/// see the same document either way.
/// </para>
/// </remarks>
public sealed class AiExceptionHandler(ILogger<AiExceptionHandler> logger, IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext http, Exception exception, CancellationToken ct)
    {
        var (status, title, detail) = exception switch
        {
            Community.CommunityDataException =>
                (StatusCodes.Status502BadGateway, "Community data unavailable", "EDHREC could not be read. Please retry."),

            // The site's own words (status text, body, socket error) are logged at the throw site.
            DeckSourceException =>
                (StatusCodes.Status502BadGateway, "Deck site unavailable",
                 "The deck site could not be read. Please retry, or paste the list as text."),

            AccountAuthenticationException e =>
                (StatusCodes.Status401Unauthorized, "Sign in required", e.Message),

            ResourceNotFoundException e =>
                (StatusCodes.Status404NotFound, NotFoundProblem.Title, e.Message),

            InvalidResourceStateException e =>
                (StatusCodes.Status409Conflict, "Cannot process in current state", e.Message),

            // Message is authored for the caller at the throw site (see the type's remarks).
            SeatSignInException e =>
                (StatusCodes.Status400BadRequest, "Seat sign-in no longer valid", e.Message),

            InvalidRequestException e =>
                (StatusCodes.Status400BadRequest, "Invalid request", e.Message),

            // Upstream detail is logged, not returned: it can echo request content.
            AiUpstreamException =>
                (StatusCodes.Status502BadGateway, "AI provider unavailable",
                 "The AI provider could not be reached or returned an error. Please retry."),

            // The resilience pipeline exhausted its retries or the total timeout.
            // Polly.Timeout.TimeoutRejectedException is matched by name rather than by type:
            // it does not derive from TimeoutException, so it fell through this arm and
            // surfaced as a bare framework 500 — the exact outcome CLAUDE.md forbids. The
            // name check avoids taking a Polly reference into this file for one arm.
            { } ex when ex.GetType().Name == "TimeoutRejectedException" =>
                (StatusCodes.Status504GatewayTimeout, "AI provider timed out",
                 "The AI provider did not respond in time. Please retry."),

            TaskCanceledException or TimeoutException =>
                (StatusCodes.Status504GatewayTimeout, "AI provider timed out",
                 "The AI provider did not respond in time. Please retry."),

            // Kestrel refusing a body past the endpoint's [RequestSizeLimit]. Fixed detail: the
            // framework message names the configured byte limit.
            BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } =>
                (StatusCodes.Status413PayloadTooLarge, "Request too large", "The request body is too large."),

            // A body under the limit whose content is still past a cap (a scanner image's
            // decoded bytes or pixels). The message names the cap, never the upload.
            ContentTooLargeException e =>
                (StatusCodes.Status413PayloadTooLarge, "Request too large", e.Message),

            // Misconfiguration (e.g. missing API key) -- the service genuinely is
            // unavailable. The exception message holds setup instructions and config
            // paths, so a fixed detail goes to the client and the message to the log.
            // (This arm used to be InvalidOperationException, which also swept up
            // framework exceptions and echoed their messages to callers.)
            ConfigurationException =>
                (StatusCodes.Status503ServiceUnavailable, "Service unavailable",
                 "The service is not fully configured. Please contact the administrator."),

            _ => (0, string.Empty, string.Empty),
        };

        if (status == 0)
            return false; // not ours; let the default handler produce a 500

        if (exception is AiUpstreamException up)
        {
            logger.LogError(exception,
                "AI upstream failure on {Path}: {Status} {Body}",
                http.Request.Path, (int)up.UpstreamStatus, Truncate(up.UpstreamBody, 2000));
        }
        else if (status >= 500)
        {
            logger.LogError(exception, "Request failed on {Path}", http.Request.Path);
        }
        else
        {
            logger.LogInformation("{Status} on {Path}: {Message}", status, http.Request.Path, exception.Message);
        }

        http.Response.StatusCode = status;
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Instance = http.Request.Path,
        };
        // Which seat to send back through the sign-in; the client reads it, not the wording.
        if (exception is SeatSignInException seat)
            problem.Extensions["seat"] = seat.Seat;
        // The exception is deliberately not passed on: a writer that renders it would put
        // the message this handler exists to keep back into the response.
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}

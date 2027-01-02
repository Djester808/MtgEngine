using System.Text.Json;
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
        var (status, title, detail) = Describe(exception);
        if (status == 0)
            return false; // not ours; let the default handler produce a 500

        LogFailure(logger, http.Request.Path, exception, status);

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
        if (exception is EmailNotVerifiedException)
            problem.Extensions["emailVerificationRequired"] = true;
        // Every import line to fix or leave out; the client reads these, not the sentence.
        if (exception is RefusedImportLinesException refused)
        {
            problem.Extensions["refusedLines"] = refused.Lines;
            problem.Extensions["refusedLineCount"] = refused.Total;
        }
        // The exception is deliberately not passed on: a writer that renders it would put
        // the message this handler exists to keep back into the response.
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
    }

    /// <summary>
    /// The status, title and caller-safe detail for an exception this API maps; status 0 for
    /// anything else.
    /// </summary>
    /// <remarks>
    /// Shared with <see cref="SseStream"/>, whose failures arrive after the response has
    /// started and so cannot become an HTTP status: they go out as an <c>error</c> event
    /// carrying the same three fields, so a stream and an ordinary call describe one failure
    /// the same way.
    /// </remarks>
    internal static (int Status, string Title, string Detail) Describe(Exception exception) =>
        exception switch
        {
            PrintingLookupException =>
                (StatusCodes.Status502BadGateway, "Printings unavailable", PrintingLookupException.Detail),

            RulingsLookupException =>
                (StatusCodes.Status502BadGateway, "Rulings unavailable", RulingsLookupException.Detail),

            Community.CommunityDataException =>
                (StatusCodes.Status502BadGateway, "Community data unavailable", "EDHREC could not be read. Please retry."),

            MailDeliveryException =>
                (StatusCodes.Status502BadGateway, "Email not sent", "We could not send the email. Please try again."),

            AccountAuthenticationException e =>
                (StatusCodes.Status401Unauthorized, "Sign in required", e.Message),

            EmailNotVerifiedException e =>
                (StatusCodes.Status403Forbidden, "Email not verified", e.Message),

            ResourceNotFoundException e =>
                (StatusCodes.Status404NotFound, NotFoundProblem.Title, e.Message),

            InvalidResourceStateException e =>
                (StatusCodes.Status409Conflict, "Cannot process in current state", e.Message),

            // Message is authored for the caller at the throw site (see the type's remarks).
            SeatSignInException e =>
                (StatusCodes.Status400BadRequest, "Seat sign-in no longer valid", e.Message),

            InvalidRequestException e =>
                (StatusCodes.Status400BadRequest, "Invalid request", e.Message),

            RefusedImportLinesException e =>
                (StatusCodes.Status400BadRequest, "Invalid request", e.Message),

            // Upstream detail is logged, not returned: it can echo request content.
            AiUpstreamException =>
                (StatusCodes.Status502BadGateway, "AI provider unavailable",
                 "The AI provider could not be reached or returned an error. Please retry."),

            // Thrown only where the provider is called (AnthropicClient), so only it names the AI.
            AiTimeoutException =>
                (StatusCodes.Status504GatewayTimeout, "AI provider timed out",
                 "The AI provider did not respond in time. Please retry."),

            // Polly.Timeout.TimeoutRejectedException is matched by name rather than by type:
            // it does not derive from TimeoutException, so it would surface as a bare framework
            // 500. The name check avoids taking a Polly reference into this file.
            { } ex when ex is TaskCanceledException or TimeoutException || ex.GetType().Name == "TimeoutRejectedException" =>
                (StatusCodes.Status504GatewayTimeout, "Request timed out", "The server took too long. Try again in a moment."),

            // Kestrel refusing a body past the endpoint's [RequestSizeLimit]. Fixed detail: the
            // framework message names the configured byte limit.
            BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } =>
                (StatusCodes.Status413PayloadTooLarge, "Request too large", "The request body is too large."),

            // A body under the limit whose content is still past a cap (a scanner image's
            // decoded bytes or pixels, an import file). The message names the cap, never the upload.
            ContentTooLargeException e =>
                (StatusCodes.Status413PayloadTooLarge, "Request too large", e.Message),

            // Our own fixed words (see the type).
            CardDataNotReadyException e =>
                (StatusCodes.Status503ServiceUnavailable, "Service unavailable", e.Message),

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

    /// <summary>
    /// One log line per mapped failure, unless already logged by the provider client:
    /// a bounded provider diagnostic for an AI failure, the exception
    /// for anything else at 500 and above, and a short line for a caller's own mistake.
    /// </summary>
    internal static void LogFailure(ILogger logger, PathString path, Exception exception, int status)
    {
        if (exception is AiUpstreamException up)
        {
            if (up.Logged)
                return;
            logger.LogError(exception,
                "AI upstream failure on {Path}: {Status} {Diagnostic}",
                path, (int)up.UpstreamStatus, up.OwnReason ? up.UpstreamBody : ProviderDiagnostic(up.UpstreamBody));
        }
        else if (status >= 500)
        {
            logger.LogError(exception, "Request failed on {Path}", path);
        }
        else
        {
            logger.LogInformation("{Status} on {Path}: {Message}", status, path, exception.Message);
        }
    }

    // The provider's message can quote input. Accept that within the 2,000-character
    // limit. Redact the key without serializing or searching the request.
    internal static string ProviderDiagnostic(string body, string? contentType = null, string? key = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                string? Field(string name) =>
                    error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                        ? SafeField(value.GetString()!, key) : null;

                var fields = new[] { Field("type"), Field("message") }.OfType<string>().ToArray();
                if (fields.Length > 0)
                    return string.Join(": ", fields);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // A proxy may have sent HTML or broken JSON.
        }

        return $"{body.Length} chars" + (contentType is null ? "" : $" ({SafeField(contentType, key)})");
    }

    internal static string SafeField(string value, string? key)
    {
        if (key is not null && value.Contains(key, StringComparison.Ordinal))
            return "[redacted]";
        return value.Length <= 2000 ? value : value[..2000] + "...";
    }
}

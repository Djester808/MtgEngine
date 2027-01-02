using System.Net;

namespace MtgEngine.Api.Services;

/// <summary>
/// An upstream AI provider call failed. Maps to 502 Bad Gateway: the request was fine,
/// a dependency was not.
/// </summary>
/// <remarks>
/// Carries the provider's response body or the transport exception for logging only.
/// The status is zero when no failure status was received. Neither is returned to the
/// caller -- upstream error payloads can echo request content and reveal provider
/// internals, and the caller can do nothing with them.
/// </remarks>
public sealed class AiUpstreamException : Exception
{
    public HttpStatusCode UpstreamStatus { get; }
    public string UpstreamBody { get; }

    // A provider error logged at the client already has the operation and stream error type.
    internal bool Logged { get; init; }

    // The body is our own fixed reason, not the provider's, so the log can keep it.
    internal bool OwnReason { get; init; }

    public AiUpstreamException(string provider, Exception inner)
        : base($"{provider} connection failed.", inner)
    {
        UpstreamBody = string.Empty;
    }

    public AiUpstreamException(string provider, HttpStatusCode status, string body)
        : base($"{provider} returned {(int)status} {status}.")
    {
        UpstreamStatus = status;
        UpstreamBody = body;
    }
}

/// <summary>
/// A call to the AI provider ran out of time. Only this timeout names the provider to the caller
/// (#1010); any other maps to the same 504 in general words.
/// </summary>
public sealed class AiTimeoutException(string message, Exception inner) : TimeoutException(message, inner);

/// <summary>Publishing a deck or writing a comment requires a verified address. Maps to 403.</summary>
public sealed class EmailNotVerifiedException() : Exception("Verify your email before you post. You can do it in Account & security.");

/// <summary>A requested resource does not exist, or is not visible to this user. Maps to 404.</summary>
public sealed class ResourceNotFoundException(string message) : Exception(message);

/// <summary>
/// The request is well-formed but cannot be satisfied in the current state, e.g. a deck
/// with no commander. Maps to 409 Conflict.
/// </summary>
public sealed class InvalidResourceStateException(string message) : Exception(message);

/// <summary>
/// The request itself is wrong — a payload that DataAnnotations cannot express, such as an
/// upload whose bytes are not a readable image. Maps to 400.
/// </summary>
/// <remarks>
/// The message is written for the person who sent the request and is returned verbatim, so
/// throw sites must keep it free of request content, file names and internals. Anything
/// that needs to say more belongs in the log.
/// </remarks>
public sealed class InvalidRequestException(string message) : Exception(message);

/// <summary>
/// The request is well-formed but carries more than the endpoint accepts, such as an image
/// past the scanner's byte or pixel cap, or an import file past 2 MB. Maps to 413, the status
/// Kestrel's own body limit gives, so the caller sees one answer for "too large" wherever the
/// check ran.
/// </summary>
/// <remarks>Same message rule as <see cref="InvalidRequestException"/>: written for the caller.</remarks>
public sealed class ContentTooLargeException(string message) : Exception(message);

/// <summary>
/// One life-counter seat's sign-in cannot be used — expired, revoked, already spent, or not a
/// seat token at all. Maps to 400 with the zero-based <see cref="Seat"/> as a ProblemDetails
/// extension, so the client can send that one player back through the sign-in.
/// </summary>
/// <remarks>Same message rule as <see cref="InvalidRequestException"/>: written for the caller.</remarks>
public sealed class SeatSignInException(int seat, string message) : Exception(message)
{
    public int Seat { get; } = seat;
}

/// <summary>
/// An import commit has lines it cannot write: a finish the printing does not have (#1023), or a
/// new finish that would start with too many tags (#1070). Maps to 400 with the lines
/// as the <c>refusedLines</c> ProblemDetails extension and their total as <c>refusedLineCount</c>,
/// so the client can mark every one from a single answer.
/// </summary>
/// <remarks>Same message rule as <see cref="InvalidRequestException"/>: written for the caller.</remarks>
public sealed class RefusedImportLinesException(string message, IReadOnlyList<Dtos.RefusedImportLine> lines, int total) : Exception(message)
{
    public IReadOnlyList<Dtos.RefusedImportLine> Lines { get; } = lines;

    public int Total { get; } = total;
}

/// <summary>
/// An account mail did not go out: the mail server refused it, could not be reached or did not
/// answer in time. Maps to 502 with a fixed sentence.
/// </summary>
/// <remarks>
/// <paramref name="cause"/> goes to the log, so it names kinds of error only. Never pass the original
/// exception or its message: a mail server quotes the address in its refusal.
/// </remarks>
public sealed class MailDeliveryException(string cause) : Exception($"Account email was not sent: {cause}.");

/// <summary>The live printing search failed. A confirmed miss returns an empty list instead.</summary>
public sealed class PrintingLookupException() : Exception(PrintingLookupException.Detail)
{
    public const string Detail = "Printings didn't load. Try again.";
}

/// <summary>Rulings are asked for by printing, and the search for one failed.</summary>
public sealed class RulingsLookupException() : Exception(RulingsLookupException.Detail)
{
    public const string Detail = "Rulings didn't load. Try again.";
}

/// <summary>
/// The card catalogue has not been loaded yet, so a card cannot be checked. Maps to 503: the
/// same request works once the load is done.
/// </summary>
public sealed class CardDataNotReadyException() : Exception("Card data is still loading. Try again in a minute.");

/// <summary>
/// The service is missing required configuration (e.g. an API key). Maps to 503 with a
/// fixed client-facing message — the exception message itself contains setup
/// instructions and config paths, which belong in the log, never in a response.
/// </summary>
public sealed class ConfigurationException(string message) : Exception(message);

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

// Pipeline glue, not a service: it only decides who reads a form body first.
namespace MtgEngine.Api.Errors;

/// <summary>
/// Reads a form body before model binding does, so a body past the endpoint's
/// <c>[RequestSizeLimit]</c> is answered with the shared 413 ProblemDetails.
/// </summary>
/// <remarks>
/// MVC's form value provider catches the <see cref="BadHttpRequestException"/> Kestrel throws
/// past the limit (it is an <see cref="IOException"/>) and turns it into a model-state error, so
/// without this an oversized upload came back as a 400 carrying the framework's own text. A
/// resource filter runs after the size limit is applied and before binding; the form it reads
/// is cached on the request, so binding reads it again for free.
/// <para>
/// Reading the form here also moves every other broken-upload failure out of the form reader,
/// and those would reach the exception handler unmapped (a 500). The 413 goes on to
/// <c>AiExceptionHandler</c>. A stalled upload (408) or a body that ended early (400) keeps
/// Kestrel's own status, and a malformed multipart body (<see cref="InvalidDataException"/>) is
/// a 400. Each gets a fixed detail: the framework's text can quote the body or name Kestrel's
/// limits. The handler leaves other bad requests to the framework, so this is mapped here,
/// where the read happens.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadFormFirstAttribute : Attribute, IAsyncResourceFilter
{
    internal const string RetryDetail = "The upload could not be read. Please try again.";
    internal const string MalformedDetail = "The upload could not be read. Please choose the file again.";

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.HasFormContentType)
        {
            try
            {
                await request.ReadFormAsync(context.HttpContext.RequestAborted);
            }
            catch (BadHttpRequestException e) when (e.StatusCode != StatusCodes.Status413PayloadTooLarge)
            {
                context.Result = Unreadable(e.StatusCode, RetryDetail);
                return;
            }
            catch (InvalidDataException)
            {
                context.Result = Unreadable(StatusCodes.Status400BadRequest, MalformedDetail);
                return;
            }
        }
        await next();
    }

    private static ObjectResult Unreadable(int status, string detail) =>
        new(new ProblemDetails { Status = status, Title = "Upload unreadable", Detail = detail })
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" },
        };
}

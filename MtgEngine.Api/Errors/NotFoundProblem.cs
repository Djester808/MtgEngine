using Microsoft.AspNetCore.Diagnostics;
using MtgEngine.Api.Services;

// Pipeline glue, not a service: it hooks the framework's problem writers and the
// status-code-pages middleware, whose callback shape is fixed and already carries the request.
namespace MtgEngine.Api.Errors;

/// <summary>
/// The one shape of a 404, whoever writes it (#256).
/// </summary>
/// <remarks>
/// Three writers answer 404: <see cref="AiExceptionHandler"/> for a service's
/// <see cref="ResourceNotFoundException"/>, MVC for a controller's <c>NotFound()</c>, and the
/// status-code-pages middleware for a path no route matches. Each one's problem passes through
/// <see cref="Apply"/> (it is <see cref="ProblemDetailsOptions.CustomizeProblemDetails"/>), so
/// all three carry the same title, a <c>detail</c> and the request path. The client shows
/// <c>detail</c> when there is one and the title when there is not, so before this the same
/// failure read "Deck not found" on one screen and "Not Found" on the next.
/// </remarks>
public static class NotFoundProblem
{
    public const string Title = "Not found";

    /// <summary>The detail when the writer did not say what was missing. Short enough for a sheet.</summary>
    public const string Detail = "The requested resource was not found.";

    /// <summary>Gives a 404 problem the shared title, and a detail and instance when it has none.</summary>
    public static void Apply(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        if (problem.Status != StatusCodes.Status404NotFound)
            return;
        problem.Title = Title;
        if (string.IsNullOrEmpty(problem.Detail))
            problem.Detail = Detail;
        problem.Instance ??= context.HttpContext.Request.Path;
    }

    /// <summary>
    /// Status-code-pages handler: writes the problem for a 404 that went out with no body (a path
    /// no route matches). Every other empty status is left as the framework sent it.
    /// </summary>
    public static async Task WriteAsync(StatusCodeContext context)
    {
        var http = context.HttpContext;
        if (http.Response.StatusCode != StatusCodes.Status404NotFound)
            return;
        var problems = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = { Status = StatusCodes.Status404NotFound },
        });
    }
}

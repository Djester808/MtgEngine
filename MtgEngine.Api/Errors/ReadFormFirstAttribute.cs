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
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ReadFormFirstAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (request.HasFormContentType)
            await request.ReadFormAsync(context.HttpContext.RequestAborted);
        await next();
    }
}

namespace MtgEngine.Api.Security;

/// <summary>
/// The response headers every API answer carries, so a browser treats each one as data and
/// never as a page: no type sniffing, no framing, nothing it may load, no referrer and no
/// device features.
/// </summary>
/// <remarks>
/// The headers are added in <see cref="HttpResponse.OnStarting(Func{Task})"/>, so they are on
/// every response, including the ProblemDetails the exception handler writes after it has
/// cleared a failed response. The single-page client's own policy is a different one (it has
/// scripts, styles and images to load) and lives with the client: see its README,
/// "Security headers".
/// <para>
/// Swagger UI, which is served in Development only, is an HTML page with inline script, so
/// in Development the <c>Content-Security-Policy</c> is not sent under <c>/swagger</c>. The other
/// headers are. Every other environment sends the policy on every path.
/// </para>
/// </remarks>
public static class SecurityHeaders
{
    /// <summary>An API response loads nothing and is framed by nobody.</summary>
    public const string ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";

    /// <summary>No device features for an API response.</summary>
    public const string PermissionsPolicy = "camera=(), microphone=(), geolocation=()";

    private static readonly PathString Swagger = new("/swagger");

    /// <summary>Adds the security headers to every response. Register before the exception handler.</summary>
    /// <param name="swaggerExempt">True in Development only, where Swagger UI is served.</param>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, bool swaggerExempt) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                Apply(context, swaggerExempt);
                return Task.CompletedTask;
            });
            return next(context);
        });

    private static void Apply(HttpContext context, bool swaggerExempt)
    {
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = PermissionsPolicy;
        if (!swaggerExempt || !context.Request.Path.StartsWithSegments(Swagger))
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
    }
}

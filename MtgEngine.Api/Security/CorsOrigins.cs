using System.Buffers;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Security;

/// <summary>
/// The browser origins that may call the API with credentials, from <c>Cors:AllowedOrigins</c> (#61).
/// A bad entry stops the app at boot: it would otherwise only show as a blocked page in a browser.
/// </summary>
internal static class CorsOrigins
{
    public const string AllowedOriginsPath = "Cors:AllowedOrigins";

    /// <summary>The policy <c>Program.cs</c> registers and uses.</summary>
    public const string Policy = "Client";

    private const string DevelopmentClient = "http://localhost:4200";

    // Whatever would make the entry more than scheme://host[:port].
    private static readonly SearchValues<char> Extra = SearchValues.Create("/\\?#@* \t\r\n");

    /// <summary>The configured origins; with none, the dev client in Development and nobody elsewhere.</summary>
    public static string[] Read(IConfiguration config, bool isDevelopment) =>
        SettingList.Read(config, AllowedOriginsPath) is { Length: > 0 } configured
            ? [.. configured.Select(Origin)]
            : isDevelopment ? [DevelopmentClient] : [];

    /// <summary>The origin as a browser sends it: lower case, without the scheme's own port.</summary>
    private static string Origin(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            && value.StartsWith($"{uri.Scheme}://", StringComparison.OrdinalIgnoreCase)
            && !value.AsSpan(uri.Scheme.Length + 3).ContainsAny(Extra))
        {
            return uri.GetLeftPart(UriPartial.Authority);
        }
        throw new ConfigurationException(
            $"{AllowedOriginsPath} must list full origins such as https://app.example.com, without a path, '*' or plain http.");
    }
}

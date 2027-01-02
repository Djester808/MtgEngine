namespace MtgEngine.Api.Services;

/// <summary>
/// The addresses the API listens on when nothing else chooses them (#60). They are not in
/// appsettings.json because <c>Kestrel:Endpoints</c> there beats <c>--urls</c> and
/// <c>ASPNETCORE_URLS</c>.
/// </summary>
internal static class ListenAddresses
{
    /// <summary>The development addresses, or null when a setting names others.</summary>
    public static string[]? Defaults(IConfiguration config) =>
        new[] { "urls", "http_ports", "https_ports" }.Any(key => !string.IsNullOrWhiteSpace(config[key]))
        || config.GetSection("Kestrel:Endpoints").GetChildren().Any()
            ? null
            : ["https://localhost:7001", "http://localhost:5001"];
}

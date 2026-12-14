namespace MtgEngine.Api.Services;

/// <summary>
/// Where the Anthropic client sends its requests, read from <c>Anthropic:BaseUrl</c>.
/// </summary>
/// <remarks>
/// The API key travels with every request, so this address decides who receives it. It is
/// checked at boot like the key itself (<see cref="SecretConfig"/>): a bad value stops the
/// app with a clear message instead of turning every AI call into a 500 later.
/// </remarks>
internal static class AnthropicEndpoint
{
    public const string BaseUrlPath = "Anthropic:BaseUrl";

    /// <summary>The paid service, used when the setting is absent.</summary>
    public static readonly Uri Default = new("https://api.anthropic.com/");

    /// <summary>
    /// The configured base address: absolute, <c>https</c> unless the host is the local
    /// machine (a stand-in for tests and checks), and ending in <c>/</c> so relative request
    /// paths append to it instead of replacing its last segment.
    /// </summary>
    public static Uri BaseUrl(IConfiguration config)
    {
        var value = config[BaseUrlPath];
        if (string.IsNullOrWhiteSpace(value))
            return Default;

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ConfigurationException(
                $"{BaseUrlPath} must be an absolute http(s) URL, such as {Default}. " +
                $"Fix it, or remove it (and the {BaseUrlPath.Replace(":", "__")} environment " +
                "variable) to use the default.");
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            throw new ConfigurationException(
                $"{BaseUrlPath} uses http for {uri.Host}. The API key is sent to this address, " +
                "so only a local stand-in (localhost or a loopback address) may use http; " +
                "anything else must use https.");
        }

        return uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
    }
}

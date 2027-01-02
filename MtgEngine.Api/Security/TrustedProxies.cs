using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Security;

/// <summary>
/// The reverse proxies whose word about the client's address and scheme is taken, from the section
/// <c>ReverseProxy</c> (#61). The per-IP rate limits count by that address, so a sender believed by
/// mistake could pick a new one for every request.
/// </summary>
internal static class TrustedProxies
{
    public const string KnownProxiesPath = "ReverseProxy:KnownProxies";
    public const string KnownNetworksPath = "ReverseProxy:KnownNetworks";
    public const string ForwardLimitPath = "ReverseProxy:ForwardLimit";

    /// <summary>
    /// The options for the forwarded headers middleware, or null when no proxy is configured. On null
    /// the middleware must be left out: with both of its lists empty it believes every sender.
    /// </summary>
    public static ForwardedHeadersOptions? Read(IConfiguration config)
    {
        // The framework's own switch empties both lists, which is the same as believing everybody.
        if (string.Equals(config["FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConfigurationException(
                $"Remove ASPNETCORE_FORWARDEDHEADERS_ENABLED and list the proxies in {KnownProxiesPath}.");
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = ForwardLimit(config[ForwardLimitPath]),
        };
        // The built-in entries trust this machine.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var value in SettingList.Read(config, KnownProxiesPath))
            options.KnownProxies.Add(Proxy(value));
        foreach (var value in SettingList.Read(config, KnownNetworksPath))
            options.KnownIPNetworks.Add(Network(value));

        return options.KnownProxies.Count + options.KnownIPNetworks.Count > 0 ? options : null;
    }

    private static int ForwardLimit(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return 1;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= 10
            ? limit
            : throw new ConfigurationException($"{ForwardLimitPath} must be from 1 to 10.");
    }

    private static IPAddress Proxy(string value) =>
        // The parser also reads "10" and "10.5" as addresses; a full IPv4 address has three dots.
        IPAddress.TryParse(value, out var address) && (value.Contains(':') || value.Count(c => c == '.') == 3)
            ? address
            : throw new ConfigurationException($"{KnownProxiesPath} must list IP addresses, such as 10.0.0.5.");

    private static System.Net.IPNetwork Network(string value) =>
        // ::ffff:0:0/96 is every IPv4 address in IPv6 form, so no network may be written that way.
        System.Net.IPNetwork.TryParse(value, out var network) && network.PrefixLength > 0 && !network.BaseAddress.IsIPv4MappedToIPv6
            ? network
            : throw new ConfigurationException($"{KnownNetworksPath} must list networks such as 10.0.0.0/24, never every address.");
}

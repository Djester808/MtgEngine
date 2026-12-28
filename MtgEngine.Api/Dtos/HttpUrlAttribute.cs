using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// An HTTPS URL on the configured Scryfall image host that is safe inside a CSS <c>url(...)</c>. Null passes (it
/// clears the field). A cover URI is rendered into <c>background-image: url(...)</c>, so a
/// quote, a bracket, a backslash or whitespace could close the <c>url(...)</c> and add
/// declarations of its own; card image URLs from Scryfall carry none of these.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class HttpUrlAttribute : ValidationAttribute
{
    public HttpUrlAttribute()
        : base("{0} must be an HTTPS URL on the Scryfall image host.") { }

    /// <summary>
    /// For an update, where the value may be the stored address, saved before the host rule: check
    /// only that it is a safe web address. The service applies the host rule to a changed value.
    /// </summary>
    public bool ShapeOnly { get; init; }

    public override bool IsValid(object? value) => Passes(value, ScryfallImageOptions.DefaultHost);

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        var options = validationContext.GetService(typeof(IOptions<ScryfallImageOptions>)) as IOptions<ScryfallImageOptions>;
        return Passes(value, options?.Value.ImageHost ?? ScryfallImageOptions.DefaultHost)
            ? ValidationResult.Success
            : new ValidationResult(FormatErrorMessage(validationContext.DisplayName));
    }

    private bool Passes(object? value, string host) => value switch
    {
        null => true,
        string url => ShapeOnly ? IsSafe(url, out _) : IsCover(url, host),
        _ => false,
    };

    /// <summary>Whether an address may be stored as a new cover. Null clears the cover.</summary>
    public static bool IsCover(string? url, string host) =>
        url is null
        || (IsSafe(url, out var uri)
            && uri!.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            // Uri normalizes empty user info and explicit default ports. Require the
            // original authority to be just the host, including for those spellings.
            && Authority(url).Equals(host, StringComparison.OrdinalIgnoreCase));

    private static bool IsSafe(string url, out Uri? uri)
    {
        uri = null;
        return url.AsSpan().IndexOfAny("\"'()\\") < 0
            && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(url, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    private static ReadOnlySpan<char> Authority(string url)
    {
        var rest = url.AsSpan("https://".Length);
        var end = rest.IndexOfAny('/', '?', '#');
        // mutation-gate equivalent `end <= 0`: at 0 the rest starts with a separator, so neither slice equals the host.
        return end < 0 ? rest : rest[..end];
    }
}

using System.ComponentModel.DataAnnotations;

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

    private const string DefaultHost = "cards.scryfall.io";

    public override bool IsValid(object? value) => IsCover(value, DefaultHost);

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        var config = validationContext.GetService(typeof(IConfiguration)) as IConfiguration;
        return IsCover(value, config?["Scryfall:ImageHost"] ?? DefaultHost)
            ? ValidationResult.Success
            : new ValidationResult(FormatErrorMessage(validationContext.DisplayName));
    }

    private static bool IsCover(object? value, string host) => value switch
    {
        null => true,
        string url => url.AsSpan().IndexOfAny("\"'()\\") < 0
            && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            // Uri normalizes empty user info and explicit default ports. Require the
            // original authority to be just the host, including for those spellings.
            && Authority(url).Equals(host, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static ReadOnlySpan<char> Authority(string url)
    {
        var rest = url.AsSpan("https://".Length);
        var end = rest.IndexOfAny('/', '?', '#');
        return end < 0 ? rest : rest[..end];
    }
}

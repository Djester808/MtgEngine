using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// An absolute http or https URL that is safe inside a CSS <c>url(...)</c>. Null passes (it
/// clears the field). A cover URI is rendered into <c>background-image: url(...)</c>, so a
/// quote, a bracket, a backslash or whitespace could close the <c>url(...)</c> and add
/// declarations of its own; card image URLs from Scryfall carry none of these.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class HttpUrlAttribute : ValidationAttribute
{
    public HttpUrlAttribute()
        : base("{0} must be an http or https URL.") { }

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        string url => url.AsSpan().IndexOfAny("\"'()\\") < 0
            && !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp),
        _ => false,
    };
}

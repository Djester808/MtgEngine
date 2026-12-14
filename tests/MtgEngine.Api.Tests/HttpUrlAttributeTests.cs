using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The cover URI rule (#67): a cover is rendered into <c>background-image: url(...)</c>, so it
/// must be an absolute http(s) URL with nothing that can close the <c>url(...)</c>. Which
/// fields carry it is proved through the pipeline in RequestBoundsEndpointTests.
/// </summary>
public sealed class HttpUrlAttributeTests
{
    private static readonly HttpUrlAttribute Rule = new();

    [Theory]
    [InlineData("https://cards.scryfall.io/art_crop/front/0/0/00037840-6089-42ec-8c5c-281f9f474504.jpg?1562")]
    [InlineData("http://example.test/a.jpg")]
    [InlineData("HTTPS://EXAMPLE.TEST/A.JPG")]
    public void An_absolute_http_or_https_url_passes(string url) => Assert.True(Rule.IsValid(url));

    [Fact]
    public void Null_passes_because_it_clears_the_cover() => Assert.True(Rule.IsValid(null));

    [Theory]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("ftp://example.test/a.jpg")]
    [InlineData("file:///c:/secret.jpg")]
    [InlineData("/relative/a.jpg")]
    [InlineData("example.test/a.jpg")]
    [InlineData("https://example.test/a.jpg);background:red")]
    [InlineData("https://example.test/a(.jpg")]
    [InlineData("https://example.test/a\".jpg")]
    [InlineData("https://example.test/a'.jpg")]
    [InlineData("https://example.test/a\\.jpg")]
    [InlineData("https://example.test/a b.jpg")]
    [InlineData("https://example.test/a\t.jpg")]
    [InlineData("https://example.test/a\u0001.jpg")]
    public void Anything_else_fails(string url) => Assert.False(Rule.IsValid(url));

    [Fact]
    public void A_value_that_is_not_a_string_fails() => Assert.False(Rule.IsValid(new Uri("https://example.test/a.jpg")));

    [Fact]
    public void The_message_names_the_field() =>
        Assert.Equal("CoverUri must be an http or https URL.", Rule.FormatErrorMessage("CoverUri"));
}

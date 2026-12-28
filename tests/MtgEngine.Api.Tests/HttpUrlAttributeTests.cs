using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The cover URI rule (#67): a cover is rendered into <c>background-image: url(...)</c>, so it
/// must be a Scryfall HTTPS URL with nothing that can close the <c>url(...)</c>. Which
/// fields carry it is proved through the pipeline in RequestBoundsEndpointTests.
/// </summary>
public sealed class HttpUrlAttributeTests
{
    private static readonly HttpUrlAttribute Rule = new();

    [Theory]
    [InlineData("https://cards.scryfall.io/art_crop/front/0/0/00037840-6089-42ec-8c5c-281f9f474504.jpg?1562")]
    [InlineData("HTTPS://CARDS.SCRYFALL.IO/normal/back/A.JPG")]
    [InlineData("https://cards.scryfall.io")]
    public void Scryfall_covers_pass_regardless_of_host_case(string url) => Assert.True(Rule.IsValid(url));

    [Fact]
    public void Null_passes_because_it_clears_the_cover() => Assert.True(Rule.IsValid(null));

    [Theory]
    [InlineData("https://example.test/cards.scryfall.io")]
    [InlineData("http://cards.scryfall.io/a.jpg")]
    [InlineData("https://cards.scryfall.io.e.test/a.jpg")]
    [InlineData("https://cards.scryfall.io./a.jpg")]
    [InlineData("https://cards%2Escryfall.io/a.jpg")]
    [InlineData("https://%63ards.scryfall.io/a.jpg")]
    [InlineData("https://x.cards.scryfall.io/a.jpg")]
    [InlineData("https://cards.scryfall.io@e.test/a.jpg")]
    [InlineData("https://user@cards.scryfall.io/a.jpg")]
    [InlineData("https://@cards.scryfall.io/a.jpg")]
    [InlineData("https://cards.scryfall.io:8443/a.jpg")]
    [InlineData("https://cards.scryfall.io:0443/a.jpg")]
    [InlineData("https://cards.scryfall.io:/a.jpg")]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("ftp://example.test/a.jpg")]
    [InlineData("file:///c:/secret.jpg")]
    [InlineData("/relative/a.jpg")]
    [InlineData("example.test/a.jpg")]
    [InlineData("https://cards.scryfall.io/a.jpg);background:red")]
    [InlineData("https://cards.scryfall.io/a(.jpg")]
    [InlineData("https://cards.scryfall.io/a\".jpg")]
    [InlineData("https://cards.scryfall.io/a'.jpg")]
    [InlineData("https://cards.scryfall.io/a\\.jpg")]
    [InlineData("https://cards.scryfall.io/a b.jpg")]
    [InlineData("https://cards.scryfall.io/a\t.jpg")]
    [InlineData("https://cards.scryfall.io/a\u0001.jpg")]
    [InlineData("https:/xcards.scryfall.io/a.jpg")]
    public void Anything_else_fails(string url) => Assert.False(Rule.IsValid(url));

    [Fact]
    public void A_value_that_is_not_a_string_fails() => Assert.False(Rule.IsValid(new Uri("https://cards.scryfall.io/a.jpg")));

    [Fact]
    public void A_configured_image_host_replaces_the_default()
    {
        var options = Options.Create(new ScryfallImageOptions { ImageHost = "images.example.test" });
        var context = new ValidationContext(this);
        context.InitializeServiceProvider(type => type == typeof(IOptions<ScryfallImageOptions>) ? options : null);

        Assert.Null(Rule.GetValidationResult("https://images.example.test/a.jpg", context));
        Assert.NotNull(Rule.GetValidationResult("https://cards.scryfall.io/a.jpg", context));
    }

    [Theory]
    [InlineData("http://old.example.test/a.jpg", true)]
    [InlineData("https://old.example.test/a.jpg", true)]
    [InlineData("ftp://old.example.test/a.jpg", false)]
    [InlineData("https://old.example.test/a b.jpg", false)]
    public void An_update_checks_only_that_the_value_is_a_safe_web_address(string url, bool passes) =>
        Assert.Equal(passes, new HttpUrlAttribute { ShapeOnly = true }.IsValid(url));

    [Fact]
    public void The_message_names_the_field() =>
        Assert.Equal("CoverUri must be an HTTPS URL on the Scryfall image host.", Rule.FormatErrorMessage("CoverUri"));
}

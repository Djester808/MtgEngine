using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The scanner's frame check at its exact edges. The refusals and their wording are driven
/// through the endpoint in <see cref="RequestBoundsEndpointTests"/>.
/// </summary>
public sealed class CardScanImageTests
{
    /// <summary>A PNG header padded to exactly <paramref name="bytes"/> bytes, base64.</summary>
    private static string PngOfSize(int bytes)
    {
        var header = TestImages.Png(800, 600);
        return Convert.ToBase64String([.. header, .. new byte[bytes - header.Length]]);
    }

    [Fact]
    public void A_frame_of_exactly_1_MB_is_accepted() =>
        Assert.Equal("image/png", CardScanImage.ReadMediaType(PngOfSize(1_048_576)));

    [Fact]
    public void A_frame_one_byte_past_1_MB_is_refused() =>
        Assert.Throws<ContentTooLargeException>(() => CardScanImage.ReadMediaType(PngOfSize(1_048_577)));

    [Fact]
    public void A_frame_of_exactly_1568_px_each_way_is_accepted() =>
        Assert.Equal("image/jpeg", CardScanImage.ReadMediaType(Convert.ToBase64String(TestImages.Jpeg(1568, 1568))));
}

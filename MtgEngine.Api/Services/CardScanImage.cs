namespace MtgEngine.Api.Services;

/// <summary>
/// Decides whether a card scanner frame may be sent to the vision model, and what type it is.
/// </summary>
/// <remarks>
/// A scan is billed by the image's pixels, so the caps here bound what one scan can cost. The
/// vision model's high-resolution tier reads up to 2,576 px on the long edge (4,784 visual
/// tokens); a card's name is legible far below that, and 1,568 px is the long edge the
/// standard tier stops at. The client shrinks every frame to fit before it uploads
/// (mtg-client <c>utils/avatar-image.ts</c>); these checks are the backstop, because anything
/// a browser can send, something else can send too.
/// <para>
/// The media type sent to the model is the one sniffed here by <see cref="ImageSniffer"/>,
/// never one the caller declared: a frame labelled JPEG that is really a PNG is a 400 from the
/// provider, billed as a failed call.
/// </para>
/// </remarks>
public static class CardScanImage
{
    /// <summary>Largest decoded frame accepted. A 1,568 px JPEG from the client is a few hundred KB.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>Largest edge accepted, in pixels.</summary>
    public const int MaxDimension = 1568;

    /// <summary>The base64 length of <see cref="MaxBytes"/>: four characters per three bytes, padded.</summary>
    public const int MaxBase64Length = (MaxBytes + 2) / 3 * 4;

    /// <summary>
    /// Decodes and checks a frame, returning the media type its bytes actually are.
    /// </summary>
    /// <exception cref="ContentTooLargeException">Past <see cref="MaxBytes"/> or <see cref="MaxDimension"/>.</exception>
    /// <exception cref="InvalidRequestException">Not base64, or not a readable JPEG, PNG or WebP.</exception>
    public static string ReadMediaType(string imageBase64)
    {
        // The string is already bounded by the endpoint's body limit, so decoding it whole is.
        var bytes = new byte[(imageBase64.Length / 4 + 1) * 3];
        if (!Convert.TryFromBase64String(imageBase64, bytes, out var written))
            throw new InvalidRequestException("The image is not valid base64.");

        if (written > MaxBytes)
            throw new ContentTooLargeException($"The image must be {MaxBytes / (1024 * 1024)} MB or smaller.");

        if (!ImageSniffer.TryReadSize(bytes.AsSpan(0, written), out var mediaType, out var width, out var height))
            throw new InvalidRequestException("The image is not a readable JPEG, PNG or WebP image.");

        if (width > MaxDimension || height > MaxDimension)
            throw new ContentTooLargeException(
                $"The image must be {MaxDimension} pixels or smaller on its longest edge.");

        return mediaType;
    }
}

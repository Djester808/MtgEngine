using System.Buffers.Binary;

namespace MtgEngine.Api.Services;

/// <summary>
/// Reads an image's format and pixel size out of its bytes, without decoding any pixels.
/// </summary>
/// <remarks>
/// The one place an upload's type is decided. A declared <c>Content-Type</c>, a filename or a
/// JSON <c>mediaType</c> is written by whoever sent the request, so none of them is consulted:
/// the type is the container these bytes actually are. The avatar gate (<see cref="AvatarImage"/>)
/// and the card scanner (<see cref="CardScanImage"/>) each apply their own caps on top.
/// </remarks>
public static class ImageSniffer
{
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string Webp = "image/webp";

    /// <summary>Sniffs the container and reads the image's declared pixel dimensions.</summary>
    /// <returns>False when the bytes are not a JPEG, PNG or WebP whose size parses.</returns>
    public static bool TryReadSize(
        ReadOnlySpan<byte> b, out string contentType, out int width, out int height)
    {
        contentType = string.Empty;
        width = height = 0;

        if (IsPng(b))
        {
            contentType = Png;
            return TryReadPngSize(b, out width, out height);
        }

        if (IsJpeg(b))
        {
            contentType = Jpeg;
            return TryReadJpegSize(b, out width, out height);
        }

        if (IsWebp(b))
        {
            contentType = Webp;
            return TryReadWebpSize(b, out width, out height);
        }

        return false;
    }

    /// <summary>The eight-byte PNG signature, including the CR/LF pair that catches text-mode transfers.</summary>
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool IsPng(ReadOnlySpan<byte> b) =>
        b.Length >= 8 && b[..8].SequenceEqual(PngSignature);

    private static bool IsJpeg(ReadOnlySpan<byte> b) =>
        b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static bool IsWebp(ReadOnlySpan<byte> b) =>
        b.Length >= 12
        && b[..4].SequenceEqual("RIFF"u8)
        && b[8..12].SequenceEqual("WEBP"u8);

    /// <summary>PNG: IHDR is mandated to be the first chunk, so width/height sit at a fixed offset.</summary>
    private static bool TryReadPngSize(ReadOnlySpan<byte> b, out int width, out int height)
    {
        width = height = 0;
        if (b.Length < 24 || !b[12..16].SequenceEqual("IHDR"u8))
            return false;

        width = BinaryPrimitives.ReadInt32BigEndian(b[16..20]);
        height = BinaryPrimitives.ReadInt32BigEndian(b[20..24]);
        return width > 0 && height > 0;
    }

    /// <summary>
    /// JPEG: walk the marker segments to the start-of-frame, which is the only one carrying
    /// the size. Everything before it (EXIF, ICC, comments, quantisation tables) is skipped
    /// by its own length field.
    /// </summary>
    private static bool TryReadJpegSize(ReadOnlySpan<byte> b, out int width, out int height)
    {
        width = height = 0;
        var i = 2; // past SOI

        while (i + 3 < b.Length)
        {
            if (b[i] != 0xFF)
                return false; // not aligned on a marker: malformed

            // Padding fill bytes are legal between segments.
            while (i < b.Length && b[i] == 0xFF)
                i++;
            if (i >= b.Length)
                return false;

            var marker = b[i++];

            // Standalone markers: no length, no payload.
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD9))
                continue;

            if (i + 1 >= b.Length)
                return false;

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(b[i..(i + 2)]);
            if (segmentLength < 2 || i + segmentLength > b.Length)
                return false;

            // SOF0-SOF15 hold the frame size. C4 (DHT), C8 (JPG) and CC (DAC) share the
            // range without being frame headers.
            if (marker >= 0xC0 && marker <= 0xCF
                && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
            {
                if (segmentLength < 7)
                    return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 3)..(i + 5)]);
                width = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..(i + 7)]);
                return width > 0 && height > 0;
            }

            // Start of scan: entropy-coded data follows, so a frame header can no longer come.
            if (marker == 0xDA)
                return false;

            i += segmentLength;
        }

        return false;
    }

    /// <summary>
    /// WebP: three sub-formats, each storing the size differently — lossy (<c>VP8 </c>),
    /// lossless (<c>VP8L</c>) and extended (<c>VP8X</c>, which is what anything with alpha
    /// or animation gets written as).
    /// </summary>
    private static bool TryReadWebpSize(ReadOnlySpan<byte> b, out int width, out int height)
    {
        width = height = 0;
        if (b.Length < 30)
            return false;

        var fourCc = b[12..16];

        if (fourCc.SequenceEqual("VP8 "u8))
        {
            // Frame tag (3 bytes) then the 3-byte start code 0x9D 0x01 0x2A, then 14-bit
            // width and height, each with a 2-bit scale in the top bits.
            if (b.Length < 30 || b[23] != 0x9D || b[24] != 0x01 || b[25] != 0x2A)
                return false;
            width = BinaryPrimitives.ReadUInt16LittleEndian(b[26..28]) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(b[28..30]) & 0x3FFF;
            return width > 0 && height > 0;
        }

        if (fourCc.SequenceEqual("VP8L"u8))
        {
            if (b.Length < 25 || b[20] != 0x2F)
                return false;
            // 14 bits of (width-1) then 14 bits of (height-1), little-endian bit order.
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(b[21..25]);
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return true;
        }

        if (fourCc.SequenceEqual("VP8X"u8))
        {
            if (b.Length < 30)
                return false;
            // Canvas size is stored as 24-bit (value - 1).
            width = (b[24] | (b[25] << 8) | (b[26] << 16)) + 1;
            height = (b[27] | (b[28] << 8) | (b[29] << 16)) + 1;
            return true;
        }

        return false;
    }
}

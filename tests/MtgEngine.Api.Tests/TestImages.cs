namespace MtgEngine.Api.Tests;

/// <summary>
/// The smallest bytes that <see cref="Services.ImageSniffer"/> reads as an image of a given
/// size: a header and nothing behind it. Shared by the avatar gate and the card scanner tests.
/// </summary>
internal static class TestImages
{
    public static byte[] Png(int width, int height)
    {
        var bytes = new byte[24];
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes);
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        WriteBigEndian(bytes.AsSpan(16), width);
        WriteBigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    /// <summary>
    /// A JPEG with a JFIF segment before the frame header, so the parser has to actually
    /// walk the segment chain rather than read a fixed offset.
    /// </summary>
    public static byte[] Jpeg(int width, int height)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };            // SOI

        bytes.AddRange([0xFF, 0xE0, 0x00, 0x10]);             // APP0, length 16
        bytes.AddRange(new byte[14]);                          // its payload

        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08]);       // SOF0, length 17, 8-bit
        bytes.AddRange([(byte)(height >> 8), (byte)height]);
        bytes.AddRange([(byte)(width >> 8), (byte)width]);
        bytes.AddRange(new byte[10]);                          // component spec

        return [.. bytes];
    }

    /// <summary>A camera frame the card scanner accepts, as the client sends it: base64.</summary>
    public static string ScanFrame => Convert.ToBase64String(Jpeg(1280, 720));

    private static void WriteBigEndian(Span<byte> target, int value)
    {
        target[0] = (byte)(value >> 24);
        target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8);
        target[3] = (byte)value;
    }
}

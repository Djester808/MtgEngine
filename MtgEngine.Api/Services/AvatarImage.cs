using System.Security.Cryptography;

namespace MtgEngine.Api.Services;

/// <summary>
/// Decides whether an uploaded byte array is an image this app will store and serve back.
/// </summary>
/// <remarks>
/// The declared <c>Content-Type</c> and the filename are attacker-controlled and are not
/// consulted at all: the format is read out of the bytes, and the content type we later
/// serve is the one derived here. That is the whole point — a stored file is served back
/// to other users' browsers, so the response's type must describe what is actually in the
/// blob, not what the uploader claimed.
/// <para>
/// This does not decode pixels, so it is not a re-encode and does not strip a payload
/// appended past the image data. Three things carry that weight instead: the format and
/// dimensions must genuinely parse (a .exe renamed to .png fails here), the response is
/// pinned to the sniffed type with <c>X-Content-Type-Options: nosniff</c> and
/// <c>Content-Disposition: inline</c> so a browser will not run it as script or HTML, and
/// the size cap keeps anything smuggled small. Adding a full decode means taking an image
/// library as a dependency; if that day comes, re-encode here and the callers do not change.
/// </para>
/// </remarks>
public static class AvatarImage
{
    /// <summary>Hard cap on stored bytes. The client resizes before upload; this is the backstop.</summary>
    public const int MaxBytes = 512 * 1024;

    /// <summary>Largest edge accepted. An avatar renders at 96px, so this is already generous.</summary>
    public const int MaxDimension = 1024;

    /// <summary>Below this an "image" is not a portrait of anything, and is usually a probe.</summary>
    public const int MinDimension = 16;

    public const string Jpeg = ImageSniffer.Jpeg;
    public const string Png = ImageSniffer.Png;
    public const string Webp = ImageSniffer.Webp;

    /// <summary>The content types an upload may resolve to, for advertising to clients.</summary>
    public static readonly string[] AcceptedContentTypes = [Jpeg, Png, Webp];

    /// <summary>A validated image: the format we sniffed, its size, and a strong ETag.</summary>
    public readonly record struct Validated(string ContentType, int Width, int Height, string ETag);

    /// <summary>
    /// Validates <paramref name="bytes"/>, returning the sniffed image or the reason it was
    /// rejected. <paramref name="error"/> is safe to show a user: it never echoes any part
    /// of the upload.
    /// </summary>
    public static bool TryValidate(ReadOnlySpan<byte> bytes, out Validated result, out string error)
    {
        result = default;
        error = string.Empty;

        if (bytes.Length == 0)
        {
            error = "The image is empty.";
            return false;
        }

        if (bytes.Length > MaxBytes)
        {
            error = $"The image must be {MaxBytes / 1024} KB or smaller.";
            return false;
        }

        if (!ImageSniffer.TryReadSize(bytes, out var contentType, out var width, out var height))
        {
            error = "That file is not a readable JPEG, PNG or WebP image.";
            return false;
        }

        if (width < MinDimension || height < MinDimension)
        {
            error = $"The image must be at least {MinDimension}×{MinDimension} pixels.";
            return false;
        }

        if (width > MaxDimension || height > MaxDimension)
        {
            error = $"The image must be {MaxDimension}×{MaxDimension} pixels or smaller.";
            return false;
        }

        result = new Validated(contentType, width, height, ComputeETag(bytes));
        return true;
    }

    /// <summary>A strong, quoted ETag over the exact bytes stored.</summary>
    public static string ComputeETag(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return $"\"{Convert.ToHexString(hash[..16]).ToLowerInvariant()}\"";
    }
}

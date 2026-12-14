using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>Body of <c>POST /api/vision/identify-card</c>: one camera frame.</summary>
/// <param name="ImageBase64">
/// At most <see cref="MaxImageBase64Length"/> characters, about 5 MB decoded. Scanner frames
/// are ~100 KB JPEGs; anything near this limit is not a camera frame.
/// </param>
/// <param name="MediaType">One of the image types the vision model accepts, in any case. Null means JPEG.</param>
public sealed record IdentifyCardRequest(
    [Required, StringLength(IdentifyCardRequest.MaxImageBase64Length)] string ImageBase64,
    [RegularExpression("^(?i:image/(jpeg|png|gif|webp))$")] string? MediaType = null)
{
    public const int MaxImageBase64Length = 7_000_000;

    /// <summary>
    /// The body limit of this one endpoint, above the global one: the largest image plus
    /// room for the JSON around it.
    /// </summary>
    public const long MaxBodyBytes = MaxImageBase64Length + (16 * 1024);
}

using System.ComponentModel.DataAnnotations;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Dtos;

/// <summary>Body of <c>POST /api/vision/identify-card</c>: one camera frame.</summary>
/// <param name="ImageBase64">
/// A JPEG, PNG or WebP, base64. Its type is read from the bytes, so the request declares none.
/// The caps are <see cref="CardScanImage"/>'s; a frame past them is a 413, whether the body
/// limit or the service finds it.
/// </param>
public sealed record IdentifyCardRequest(
    [Required, StringLength(IdentifyCardRequest.MaxBodyBytes)] string ImageBase64)
{
    /// <summary>
    /// The body limit of this one endpoint: the largest image plus room for the JSON around it.
    /// </summary>
    /// <remarks>
    /// Also the field's <c>StringLength</c>, which therefore never fires before the body limit
    /// does: an image too large is a 413, never a 400 that reads like a malformed request.
    /// </remarks>
    public const int MaxBodyBytes = CardScanImage.MaxBase64Length + (16 * 1024);
}

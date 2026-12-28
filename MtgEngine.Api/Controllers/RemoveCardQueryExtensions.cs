using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

internal static class RemoveCardQueryExtensions
{
    /// <summary>The snapshot the caller sent, or null when it sent none.</summary>
    /// <remarks>
    /// MVC leaves Seen null, without an error, when no field under seen has a name it knows
    /// (<c>seen=x</c>, <c>seen.qty=1</c>). Reading that as "no check" would remove copies the
    /// caller meant to protect, so it is refused.
    /// </remarks>
    public static SeenCollectionCard? SeenIn(this RemoveCardQuery query, HttpRequest request)
    {
        if (query.Seen is null && request.Query.Keys.Any(key => key.StartsWith("seen", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidRequestException("The seen check needs board, quantity, quantityFoil and quantityEtched.");
        return query.Seen;
    }
}

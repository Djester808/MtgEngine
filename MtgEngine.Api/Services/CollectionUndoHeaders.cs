namespace MtgEngine.Api.Services;

public static class CollectionUndoHeaders
{
    public static T Apply<T>(HttpResponse response, UndoOffer<T> offer)
    {
        response.Headers["X-Compleat-Undo"] = offer.Change.Token.ToString();
        response.Headers["X-Compleat-Undo-Expires"] = offer.Change.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        response.Headers["X-Compleat-Undo-Collections"] = string.Join(",", offer.Collections);
        response.Headers["X-Compleat-Undo-Kind"] = offer.Kind;
        return offer.Change.Value;
    }
}

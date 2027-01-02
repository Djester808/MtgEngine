using System.Text.Json;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Mapping;

/// <summary>
/// The pictures of one Scryfall card object. They stand on the card, or on each face when the sides are
/// separate pictures. The WebP keys are read first. A card file from before them has only the old keys (#1290).
/// </summary>
internal readonly record struct CardPictures(string? Small, string? Normal, string? Large, string? ArtCrop, string? NormalBack)
{
    public static CardPictures Read(JsonElement card)
    {
        var whole = Uris(card);
        var front = whole ?? Uris(Face(card, 0));
        return new(
            Address(front, "thumb", "small"),
            Address(front, "grid", "normal"),
            Address(front, "display", "large"),
            Address(front, "art", "art_crop"),
            whole is null ? Address(Uris(Face(card, 1)), "grid", "normal") : null);
    }

    private static string? Address(JsonElement? uris, string key, string oldKey) =>
        Text(uris, key) ?? (Text(uris, oldKey) is { } old ? ScryfallPictures.Current(old) : null);

    private static string? Text(JsonElement? uris, string key) =>
        uris is { } found && found.TryGetProperty(key, out var address) ? address.GetString() : null;

    private static JsonElement? Uris(JsonElement? side) =>
        side is { ValueKind: JsonValueKind.Object } found
        && found.TryGetProperty("image_uris", out var uris)
        && uris.ValueKind == JsonValueKind.Object
            ? uris
            : null;

    private static JsonElement? Face(JsonElement card, int index) =>
        card.TryGetProperty("card_faces", out var faces)
        && faces.ValueKind == JsonValueKind.Array
        && faces.GetArrayLength() > index
            ? faces[index]
            : null;
}

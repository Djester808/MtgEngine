using System.Text.RegularExpressions;

namespace MtgEngine.Domain.Models;

/// <summary>
/// Scryfall's picture addresses. It replaced its JPEG sizes with WebP ones and may stop serving the
/// old files at any time after 2027-01-01, while saved covers and cached answers still name them (#1290).
/// </summary>
public static partial class ScryfallPictures
{
    /// <summary>
    /// The text with each old Scryfall picture address in its WebP form. It takes one address, or stored
    /// JSON whose values are addresses. Host, face, card id and version number stay, and everything else
    /// is left as it is. A PNG becomes the largest WebP, because Scryfall does not allow links to its PNGs.
    /// </summary>
    public static string Current(string text) => OldAddress().Replace(text, match =>
        match.Groups["host"].Value + Renamed(match.Groups["size"].Value) + match.Groups["card"].Value + ".webp");

    private static string Renamed(string size) => size switch
    {
        "small" => "thumb",
        "normal" => "grid",
        "art_crop" => "art",
        "border_crop" => "crop",
        _ => "display",
    };

    // An address starts the text or follows the quote that opens a JSON value.
    [GeneratedRegex(
        """(?<![^"])(?<host>https?://cards\.scryfall\.io/)(?<size>small|normal|large|png|art_crop|border_crop)(?<card>/(?:front|back)/[0-9a-f]/[0-9a-f]/[0-9a-f-]{36})\.(?:jpg|png)(?![^?"])""",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
    private static partial Regex OldAddress();
}

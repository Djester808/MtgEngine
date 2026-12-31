using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// A saved Insights view per section (#753): each key is a section and each value one of that
/// section's views, both spelled exactly as listed here. Null passes. The answer never repeats
/// what the caller sent.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class InsightViewsAttribute() : ValidationAttribute("{0} must name a known view for each known section.")
{
    /// <summary>How many sections have a view to choose, so the map can never hold more.</summary>
    public const int Sections = 13;

    private static bool Offers(string section, string view) => section switch
    {
        "colors" => view is "donut" or "bars" or "table",
        "manaCurve" => view is "columns" or "table" or "line",
        "types" => view is "bars" or "table" or "icons",
        "sets" => view is "tiles" or "bars" or "table",
        "rarityAndFinish" => view is "splitBar" or "bars" or "table" or "donut",
        "mostValuable" => view is "art" or "bars" or "table",
        "movers" => view is "gainsAndLosses" or "table" or "art",
        "cardsAdded" => view is "columns" or "table" or "runningTotal",
        "valueOverTime" => view is "line" or "changes" or "table",
        "colorBalance" => view is "donut" or "splitBar" or "table",
        "priceByGroup" => view is "tiles" or "bars" or "table",
        "subtypes" => view is "bars" or "table",
        "deckRarity" => view is "splitBar" or "bars" or "donut" or "table",
        _ => false,
    };

    public override bool IsValid(object? value) =>
        value is null || (value is IReadOnlyDictionary<string, string> choices && choices.All(c => Offers(c.Key, c.Value)));
}

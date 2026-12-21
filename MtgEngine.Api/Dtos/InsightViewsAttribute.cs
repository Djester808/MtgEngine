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
    public const int Sections = 8;

    private static readonly Dictionary<string, string[]> Views = new(StringComparer.Ordinal)
    {
        ["colors"] = ["donut", "bars", "table"],
        ["manaCurve"] = ["columns", "table"],
        ["types"] = ["bars", "table"],
        ["sets"] = ["tiles", "bars", "table"],
        ["rarityAndFinish"] = ["splitBar", "bars", "table"],
        ["mostValuable"] = ["art", "bars", "table"],
        ["movers"] = ["gainsAndLosses", "table"],
        ["cardsAdded"] = ["columns", "table"],
    };

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        IReadOnlyDictionary<string, string> choices => choices.All(c => Views.TryGetValue(c.Key, out var views) && views.Contains(c.Value)),
        _ => false,
    };
}

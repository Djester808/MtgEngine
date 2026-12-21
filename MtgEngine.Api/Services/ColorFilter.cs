using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

/// <summary>The binder uses DTO colours, the search index domain colours. Compare both as sets.</summary>
internal static class ColorFilter
{
    internal static bool Matches<T>(IReadOnlyCollection<T> identity, HashSet<T> colors,
        bool multicolor, bool colorless, string? mode)
    {
        if (identity.Count == 0)
            return colorless;
        if (multicolor && identity.Count < 2)
            return false;
        if (colors.Count == 0)
            return multicolor;

        return mode switch
        {
            "includes" => colors.IsSubsetOf(identity),
            "exactly" => colors.SetEquals(identity),
            _ => colors.IsSupersetOf(identity)
        };
    }

    // Compile the pips once per page request, outside the row scan.
    internal static Func<ManaColorDto[], bool> ForPage(CollectionPageQuery query)
    {
        if (query.Colors.Length == 0)
            return _ => true;
        var picks = query.Colors.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var colors = Enum.GetValues<ManaColorDto>()
            .Where(c => c != ManaColorDto.C && picks.Contains(c.ToString())).ToHashSet();
        var multi = picks.Contains("M");
        var colorless = picks.Contains("C");
        return identity => Matches(identity, colors, multi, colorless, query.ColorMode);
    }
}

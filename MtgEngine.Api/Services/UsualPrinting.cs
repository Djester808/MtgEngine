using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Services;

internal static class UsualPrinting
{
    /// <summary>
    /// Prefer playable printings (no gold border, oversized card or memorabilia set), then
    /// non-promos outside promo sets, then a plain copy (not borderless, a showcase or extended-art
    /// frame, a bonus sheet or a novelty box set), then non-reversible cards, then copies that come in
    /// nonfoil (or name no finish). Within each such group
    /// prefer a positive USD price in any finish only on sets released within two calendar
    /// years of the group's newest set (inclusive), then newest set, set code and collector
    /// number (99 before 100). Anchoring the window once avoids a non-transitive comparison.
    /// </summary>
    internal static PrintingDto[] Order(PrintingDto[] printings)
    {
        if (printings.Length < 2)
            return printings;

        return printings.GroupBy(p => (p.Unplayable, p.Promo, p.SpecialFrame, p.Reversible,
                FoilOnly: p.Finishes.Length > 0 && !p.Finishes.Contains("nonfoil")))
            .OrderBy(group => group.Key)
            .SelectMany(group =>
            {
                var newest = group.Max(p => p.SetRelease);
                var cutoff = newest.Year > 2 ? newest.AddYears(-2) : DateOnly.MinValue;
                return group.OrderByDescending(p => p.SetRelease >= cutoff
                        && p.Prices is { Usd: > 0 } or { UsdFoil: > 0 } or { UsdEtched: > 0 })
                    .ThenByDescending(p => p.SetRelease)
                    .ThenBy(p => p.SetCode, StringComparer.Ordinal)
                    .ThenBy(p => p.CollectorNumber?.Length)
                    .ThenBy(p => p.CollectorNumber, StringComparer.Ordinal);
            })
            .ToArray();
    }

    /// <summary>
    /// The newest printing, reversible ones last: the order before #1174. A card the oracle file names
    /// by a digital printing still looks up as this one, so rows without a pin keep their price line.
    /// </summary>
    internal static PrintingDto Newest(PrintingDto[] printings) =>
        printings.OrderBy(p => p.Reversible)
            .ThenByDescending(p => p.SetRelease)
            .ThenBy(p => p.SetCode, StringComparer.Ordinal)
            .ThenBy(p => p.CollectorNumber?.Length)
            .ThenBy(p => p.CollectorNumber, StringComparer.Ordinal)
            .First();

    // Keep the latest matching set even when the global default is an older printing.
    internal static PrintingDto? ForBrowse(PrintingDto[] printings, IReadOnlySet<string>? sets)
    {
        if (sets is null)
            return printings.FirstOrDefault();
        var latest = printings.Where(p => sets.Contains(p.SetCode))
            .OrderByDescending(p => p.SetRelease)
            .ThenBy(p => p.SetCode, StringComparer.Ordinal)
            .FirstOrDefault();
        return latest is null ? printings.FirstOrDefault() : InSet(printings, latest.SetCode);
    }

    internal static PrintingDto? InSet(PrintingDto[] printings, string set)
    {
        var matches = printings.Where(p => string.Equals(p.SetCode, set, StringComparison.OrdinalIgnoreCase));
        return Order([.. matches]).FirstOrDefault();
    }
}

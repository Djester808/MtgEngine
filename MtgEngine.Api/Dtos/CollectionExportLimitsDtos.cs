namespace MtgEngine.Api.Dtos;

/// <summary>What each export preset changes or leaves out of one collection (#329).</summary>
public sealed record CollectionExportLimitsDto(IReadOnlyList<CollectionExportPresetLimitsDto> Presets);

/// <summary>
/// One preset's limits, as sentences ready to show. <see cref="Warnings"/> are counted from the
/// collection and empty when nothing in it is affected; <see cref="Fixed"/> hold for every collection.
/// </summary>
public sealed record CollectionExportPresetLimitsDto(string Format, IReadOnlyList<string> Warnings, IReadOnlyList<string> Fixed);

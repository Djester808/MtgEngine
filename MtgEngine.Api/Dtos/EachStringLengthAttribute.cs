using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// A list of strings whose every entry is present and between <see cref="MinimumLength"/>
/// and <see cref="MaximumLength"/> characters. <see cref="MaxLengthAttribute"/> counts the
/// entries; this bounds each one, so a single giant name cannot ride inside a list of the
/// allowed size. Null passes (pair it with <see cref="RequiredAttribute"/> when the list is
/// mandatory).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class EachStringLengthAttribute(int maximumLength)
    : ValidationAttribute("Each {0} entry must be at most {1} characters.")
{
    public int MaximumLength { get; } = maximumLength;

    /// <summary>Shortest allowed entry; 0 (the default) lets an empty entry through.</summary>
    public int MinimumLength { get; init; }

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        IEnumerable<string?> entries => entries.All(e => e is not null && e.Length >= MinimumLength && e.Length <= MaximumLength),
        _ => false,
    };

    public override string FormatErrorMessage(string name) => MinimumLength > 0
        ? string.Format(CultureInfo.CurrentCulture, "Each {0} entry must be {1} to {2} characters.", name, MinimumLength, MaximumLength)
        : string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name, MaximumLength);
}

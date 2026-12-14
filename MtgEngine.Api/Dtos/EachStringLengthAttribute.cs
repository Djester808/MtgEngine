using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// A list of strings whose every entry is present and at most <see cref="MaximumLength"/>
/// characters. <see cref="MaxLengthAttribute"/> counts the entries; this bounds each one,
/// so a single giant name cannot ride inside a list of the allowed size. Null passes (pair
/// it with <see cref="RequiredAttribute"/> when the list is mandatory).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class EachStringLengthAttribute(int maximumLength)
    : ValidationAttribute("Each {0} entry must be at most {1} characters.")
{
    public int MaximumLength { get; } = maximumLength;

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        IEnumerable<string?> entries => entries.All(e => e is not null && e.Length <= MaximumLength),
        _ => false,
    };

    public override string FormatErrorMessage(string name) =>
        string.Format(CultureInfo.CurrentCulture, ErrorMessageString, name, MaximumLength);
}

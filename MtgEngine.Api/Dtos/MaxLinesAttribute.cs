using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// A text field holding at most <see cref="MaxLines"/> non-blank lines. Null passes. Blank
/// lines are not counted: a deck list separates its sections with them and they cost nothing.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class MaxLinesAttribute(int maxLines) : ValidationAttribute("{0} is limited to {1} lines.")
{
    public int MaxLines { get; } = maxLines;

    public override string FormatErrorMessage(string name) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, ErrorMessageString, name, MaxLines);

    public override bool IsValid(object? value)
    {
        if (value is not string text)
            return value is null;

        var lines = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (!line.IsWhiteSpace() && ++lines > MaxLines)
                return false;
        }
        return true;
    }
}

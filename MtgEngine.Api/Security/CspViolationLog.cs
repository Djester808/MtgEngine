using System.Globalization;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Security;

/// <summary>
/// Writes one browser-reported Content-Security-Policy violation to the log.
/// </summary>
/// <remarks>
/// A report is anonymous input, so a value is never written as-is: control characters, the
/// Unicode line and paragraph separators and the format characters (bidi overrides among
/// them) become <c>?</c>, so a report cannot start a forged log line or reorder one in a viewer.
/// </remarks>
public static class CspViolationLog
{
    public static void Write(ILogger logger, CspViolationDto violation) =>
        logger.LogWarning(
            "CSP violation: {Directive} blocked {BlockedUri} on {DocumentUri} ({SourceFile}:{LineNumber})",
            Clean(violation.EffectiveDirective),
            Clean(violation.BlockedUri),
            Clean(violation.DocumentUri),
            Clean(violation.SourceFile),
            violation.LineNumber?.ToString(CultureInfo.InvariantCulture) ?? "-");

    private static bool IsUnsafe(char c) =>
        char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;

    private static string Clean(string? value) =>
        string.IsNullOrEmpty(value)
            ? "-"
            : string.Create(value.Length, value, static (span, source) =>
            {
                for (var i = 0; i < source.Length; i++)
                    span[i] = IsUnsafe(source[i]) ? '?' : source[i];
            });
}

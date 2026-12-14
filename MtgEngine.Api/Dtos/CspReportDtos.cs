using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace MtgEngine.Api.Dtos;

// ---- Content-Security-Policy reports ------------------------
//
// The body a browser posts to a policy's `report-uri` (media type application/csp-report).
// Every field is written by whoever loaded the page, so each one is capped here and
// stripped of control characters before it reaches a log line.

/// <summary>The envelope a browser sends: one violation under <c>csp-report</c>.</summary>
public sealed class CspReportRequest
{
    [Required]
    [JsonPropertyName("csp-report")]
    public CspViolationDto? Report { get; init; }
}

/// <summary>One policy violation, as the browser describes it.</summary>
public sealed class CspViolationDto
{
    [StringLength(CspViolationDto.MaxField)]
    [JsonPropertyName("document-uri")]
    public string? DocumentUri { get; init; }

    [StringLength(CspViolationDto.MaxField)]
    [JsonPropertyName("effective-directive")]
    public string? EffectiveDirective { get; init; }

    [StringLength(CspViolationDto.MaxField)]
    [JsonPropertyName("blocked-uri")]
    public string? BlockedUri { get; init; }

    [StringLength(CspViolationDto.MaxField)]
    [JsonPropertyName("source-file")]
    public string? SourceFile { get; init; }

    [Range(0, int.MaxValue)]
    [JsonPropertyName("line-number")]
    public int? LineNumber { get; init; }

    /// <summary>Longest value accepted in any text field.</summary>
    public const int MaxField = 2048;
}

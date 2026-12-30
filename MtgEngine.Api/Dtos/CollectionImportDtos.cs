using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Dtos;

/// <summary>Bounds shared by the preview and the commit of a CSV collection import (#116).</summary>
public static class CollectionImportLimits
{
    /// <summary>Card rows in one file, and lines in one commit.</summary>
    public const int MaxRows = 5000;

    /// <summary>Refused lines one commit's 400 lists; the count beside the list says them all.</summary>
    public const int MaxRefusedLines = 500;

    /// <summary>The largest file a preview reads: 2 MB, the figure the import sheet tells the user.</summary>
    public const long MaxFileBytes = 2 * 1024 * 1024;

    /// <summary>
    /// The preview's request body limit: <see cref="MaxFileBytes"/> plus room for the multipart
    /// envelope (boundaries, part headers, the file name). With the global 2 MB body cap (#67)
    /// alone, a file a few hundred bytes under 2 MB was refused.
    /// </summary>
    public const long MaxPreviewBodyBytes = MaxFileBytes + 16 * 1024;

    /// <summary>Printings offered for a row the file does not pin to one.</summary>
    public const int MaxCandidates = 12;

    /// <summary>Copies of one finish of one printing, the same cap as adding or editing a card.</summary>
    public const int MaxCopies = 9999;
}

/// <summary>
/// The preview's optional form field <c>lineNumbers</c>: the file lines to match again, such as
/// <c>2,5</c>. One field holds them all, as 500 parts would not fit the multipart allowance.
/// </summary>
public sealed class CollectionImportSelection : IValidatableObject
{
    public const string InvalidDetail = "Choose 1 to 500 different card lines from this file.";

    // 1 to 500 numbers. A 2 MB file has at most seven digits in a line number.
    private static readonly RegularExpressionAttribute Format = new("[1-9][0-9]{0,6}(,[1-9][0-9]{0,6}){0,499}");

    /// <summary>
    /// The field as sent. It binds as a list so that a blank field (one null entry) is not the
    /// same as no field (null), which a single string would be, and a second field is seen.
    /// </summary>
    [FromForm(Name = "lineNumbers")]
    public string?[]? LineNumbers { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (LineNumbers is { } sent && (sent is not [{ } list] || !Format.IsValid(list)))
            yield return new(InvalidDetail, [nameof(LineNumbers)]);
    }

    /// <summary>The numbers of a validated field, or null for the whole file.</summary>
    public int[]? Lines() =>
        LineNumbers is [{ } list] ? [.. list.Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture))] : null;
}

/// <summary>Existing copies on the previewed printing, language and board before any import.
/// The per-finish import limit applies to the new total. Echo even larger stored counts intact.</summary>
public sealed record CollectionImportCounts(
    [property: JsonRequired][Range(0, int.MaxValue)] int Nonfoil,
    [property: JsonRequired][Range(0, int.MaxValue)] int Foil,
    [property: JsonRequired][Range(0, int.MaxValue)] int Etched);

/// <summary>A printing a file row matched, or one it could be. Invalid rows have no counts.</summary>
public sealed record CollectionImportPrintingDto(
    string ScryfallId, string OracleId, string Name, string SetCode, string SetName, string? CollectorNumber, string? ImageUriSmall,
    CollectionImportCounts? Owned = null);

/// <summary>
/// One row of the file as the preview read it. <c>Status</c> is <c>matched</c> (one printing),
/// <c>ambiguous</c> (the card is known but the row names no single printing; pick one of
/// <c>Candidates</c>), <c>unmatched</c> (no single card by that name or its printings could not be loaded)
/// or <c>invalid</c> (the row cannot be imported, including a finish unavailable on the matched
/// printing; <c>Reason</c> says why).
/// A parsed text line without a finish, or a row of a CSV without a finish column, sets
/// <c>FinishAssumed</c>. <c>Finish</c> defaults to nonfoil, then foil or etched if the matched
/// printing, or every candidate, lacks the one before. Candidates all have the row's finish.
/// <c>Reason</c> names the assumed finish unless the row is invalid, when it gives the error
/// instead (#322, #633, #651).
/// <c>ReasonCode</c> is <c>printingUnavailable</c> only for a failed printing lookup, otherwise null.
/// The cell values are the row's own, trimmed and capped.
/// </summary>
public sealed record CollectionImportRowDto(
    int Line,
    string Status,
    string? Reason,
    string Name,
    string? SetCode,
    string? CollectorNumber,
    string Finish,
    int Quantity,
    string Language,
    string? Condition,
    string? OracleId,
    CollectionImportPrintingDto? Match,
    CollectionImportPrintingDto[] Candidates,
    string Board = "main",
    decimal? PurchasePrice = null,
    string? Currency = null,
    string[]? Tags = null,
    string? Notes = null,
    string? Location = null,
    bool FinishAssumed = false,
    string? ReasonCode = null);

/// <summary>What a file would import, row by row; nothing is written. <c>NewLocations</c> lists the
/// storage location names the commit would create, so the user can see them before saying yes.
/// A partial preview counts only the selected rows and leaves <c>NewLocations</c> null.</summary>
public sealed record CollectionImportPreviewDto(
    string Source, int Matched, int Ambiguous, int Unmatched, int Invalid, CollectionImportRowDto[] Rows, string[]? NewLocations = null);

/// <summary>
/// One file row the user chose to import, pinned to a printing. Board, purchase price, currency,
/// tags and notes come from this app's own full CSV (#338); the caps are the add and edit caps.
/// Seen echoes the chosen printing's Owned counts from preview, including zeroes.
/// </summary>
public sealed record CollectionImportLine(
    [CardId] string ScryfallId,
    [Required, StringLength(8, MinimumLength = 2)] string Language,
    [Required, AllowedValues("nonfoil", "foil", "etched")] string Finish,
    [Range(1, CollectionImportLimits.MaxCopies)] int Quantity,
    [AllowedValues(null, "NM", "LP", "MP", "HP", "DMG")] string? Condition = null,
    [Required, AllowedValues("main", "side", "maybe")] string Board = "main",
    [Range(typeof(decimal), "0", "21474836.47")] decimal? PurchasePrice = null,
    [StringLength(3, MinimumLength = 3)] string? Currency = null,
    [MaxLength(20), EachStringLength(64)] string[]? Tags = null,
    [StringLength(CardRowLimits.Notes)] string? Notes = null,
    [StringLength(StorageLocation.NameMaxLength)] string? Location = null,
    CollectionImportCounts? Seen = null);

/// <summary>Why a commit line is refused, as <see cref="RefusedImportLine.Reason"/> says it.</summary>
public static class RefusedImportReasons
{
    /// <summary>The printing does not come in the line's finish.</summary>
    public const string Finish = "finish";

    /// <summary>The line's finish is new to the row, whose tags are more than a finish takes (#1070).</summary>
    public const string Tags = "tags";
}

/// <summary>
/// One refused commit line, as the 400 lists it (#1023, #1070).
/// Index is the line's position in the request, from 0; Finishes are those the printing has.
/// </summary>
public sealed record RefusedImportLine(int Index, string ScryfallId, string Finish, IReadOnlyList<string> Finishes, string Reason);

/// <summary>Body of <c>POST api/collections/{id}/import</c>.</summary>
public sealed record CollectionImportRequest(
    [Required, MinLength(1), MaxLength(CollectionImportLimits.MaxRows)] CollectionImportLine[] Lines);

/// <summary>
/// What an import changed. The import is idempotent: each printing, language and finish the
/// lines name is set to the lines' total, so repeating the import adds no copies. A checked
/// request needs a fresh preview after counts change.
/// </summary>
public sealed record CollectionImportResultDto(int Created, int Updated, int Unchanged, int Copies);

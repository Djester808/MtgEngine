using System.ComponentModel.DataAnnotations;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Dtos;

public sealed record DeckArrangementDto(int Version, DeckColumnDto[] Columns);
public sealed record DeckArrangementVersionDto(int Version);

public sealed record DeckColumnDto(
    Guid Id,
    [Required(ErrorMessage = DeckColumnDto.InvalidName)]
    [StringLength(DeckArrangement.NameLimit, ErrorMessage = DeckColumnDto.InvalidName)] string Name,
    [Range(DeckArrangement.MinWidth, DeckArrangement.MaxWidth, ErrorMessage = "A column is 120 to 4000 pixels wide.")] int? Width,
    [Required(ErrorMessage = DeckColumnDto.InvalidCards)] Guid[] CardIds)
{
    private const string InvalidName = "Enter a column name of 1 to 100 characters.";
    internal const string InvalidCards = "An arrangement holds up to 5000 cards.";

    public string Name { get; init; } = Name?.Trim() ?? "";
}

public sealed record SaveArrangementRequest(
    [Required(ErrorMessage = SaveArrangementRequest.InvalidVersion)]
    [Range(0, int.MaxValue, ErrorMessage = SaveArrangementRequest.InvalidVersion)] int? Version,
    [Required(ErrorMessage = SaveArrangementRequest.InvalidColumns)]
    [Length(1, DeckArrangement.MaxColumns, ErrorMessage = SaveArrangementRequest.InvalidColumns)] DeckColumnDto[] Columns) : IValidatableObject
{
    private const string InvalidVersion = "Send the version you loaded.";
    private const string InvalidColumns = "An arrangement has 1 to 200 columns.";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Columns.Any(c => c is null))
        {
            yield return new(InvalidColumns);
            yield break;
        }
        if (Columns.Any(c => c.Id == Guid.Empty) || Columns.Select(c => c.Id).Distinct().Count() != Columns.Length)
            yield return new("Each column needs its own id.");
        if (Columns.Sum(c => c.CardIds.Length) > DeckArrangement.MaxCards)
            yield return new(DeckColumnDto.InvalidCards);
    }
}

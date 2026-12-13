using System.ComponentModel.DataAnnotations;
using MtgEngine.Domain.ValueObjects;

namespace MtgEngine.Api.Dtos;

/// <summary>
/// A request field that carries a Scryfall oracle or printing id, or a list of them. Null
/// passes (pair it with <see cref="RequiredAttribute"/> when the id is mandatory); any other
/// value must be a Guid, so a path such as <c>..\..\x</c> is a 400 before the service runs.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class CardIdAttribute : ValidationAttribute
{
    public CardIdAttribute()
        : base("{0} must be a card id.") { }

    public override bool IsValid(object? value) => value switch
    {
        null => true,
        string id => CardId.TryParse(id, out _),
        IEnumerable<string> ids => ids.All(id => CardId.TryParse(id, out _)),
        _ => false,
    };
}

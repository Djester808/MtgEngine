using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>One of the five colours by letter, or null. The refusal never repeats what was sent.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class CommanderColorAttribute : ValidationAttribute
{
    public CommanderColorAttribute()
        : base("Choose one color: W, U, B, R or G.") { }

    public override bool IsValid(object? value) => value is null or "W" or "U" or "B" or "R" or "G";
}

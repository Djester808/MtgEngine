using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Dtos;

/// <summary>One of the five colours by letter, or null. The refusal never repeats what was sent.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class CommanderColorAttribute : AllowedValuesAttribute
{
    public CommanderColorAttribute()
        : base(null, "W", "U", "B", "R", "G") => ErrorMessage = "Choose one color: W, U, B, R or G.";
}

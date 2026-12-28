using Microsoft.OpenApi.Models;
using MtgEngine.Api.Controllers;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MtgEngine.Api;

/// <summary>Describe the catalogue syntax only where the route accepts a card query.</summary>
internal sealed class CardQueryParameterFilter : IParameterFilter
{
    private const string FormatHelp =
        "Use f:commander or format:commander for legal or restricted cards, or -f:commander to exclude them. " +
        "Format names ignore case. Unknown formats are ignored.";

    public void Apply(OpenApiParameter parameter, ParameterFilterContext context)
    {
        if (context.ParameterInfo is not { Name: "q" } query)
            return;

        var action = query.Member;
        if (action.DeclaringType == typeof(CardsController) && action.Name == nameof(CardsController.GetSets))
            parameter.Description = "Filter sets by card or set name, o:, t:, r:, c: and cmc comparisons. " + FormatHelp;
        else if (action.DeclaringType == typeof(CardsController) && action.Name == nameof(CardsController.Search))
            parameter.Description = "Search by name, name:\"...\", o:, t:, s:, r:, c: and cmc comparisons. " + FormatHelp;
        else if (action.DeclaringType == typeof(ExploreController) && action.Name == nameof(ExploreController.Search))
            parameter.Description = "For kind=card, use catalogue search syntax. " + FormatHelp;
    }
}

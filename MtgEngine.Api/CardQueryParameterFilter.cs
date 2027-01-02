using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using MtgEngine.Api.Controllers;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MtgEngine.Api;

/// <summary>Describe the catalogue syntax only where the route accepts a card query.</summary>
internal sealed class CardQueryParameterFilter : IParameterFilter
{
    private const string FormatHelp =
        "Use f:commander or format:commander for legal or restricted cards, or -f:commander to exclude them. " +
        "Multiple f: filters match any listed format, with or without the word 'or'. " +
        "Exclusions always win. Format names ignore case. Unknown positive formats are ignored. " +
        "Use - before a filter or type group, for example -t:land or -(t:goblin or t:elf). " +
        "The signs “ ” „ ‟ « » work like double quotes. In o: and t: values ’ and ‘ work like an apostrophe. " +
        "t:(goblin), t::goblin, t:goblin! and t:'goblin' mean t:goblin, also after a minus. " +
        "o:draw\" means o:draw. Quote rules text to search for punctuation. " +
        "Unsupported exclusions return 400 with detail \"A minus is not supported here.\", " +
        "including an unclosed quote in an excluded type group and an excluded type with no letter or digit. " +
        "An apostrophe between letters belongs to a word that ends at its colon.";

    private const string PatternHelp =
        " With useRegex=true, quotes inside name patterns stay literal. " +
        "Invalid or slow name patterns (including exclusions) return 400 with ProblemDetails detail " +
        "\"This pattern is not valid. Check its brackets and symbols.\" or \"This pattern is too slow. Try a simpler one.\"";

    public void Apply(OpenApiParameter parameter, ParameterFilterContext context)
    {
        if (context.ParameterInfo?.Member is { } member && member.DeclaringType == typeof(CommandersController)
            && member.Name == nameof(CommandersController.GetPartners))
        {
            switch (parameter.Name)
            {
                case "format":
                    parameter.Schema.Enum = [new OpenApiString("commander"), new OpenApiString("brawl")];
                    break;
                case "q":
                    parameter.Description = "Optional literal substring of the second commander's name, ignoring case and accents.";
                    parameter.Schema.MaxLength = 200;
                    break;
                case "limit":
                case "offset":
                    var limit = parameter.Name == "limit";
                    parameter.Schema = new OpenApiSchema
                    {
                        Type = "integer",
                        Minimum = limit ? 1 : 0,
                        Maximum = limit ? CommandersController.MaxPartnerLimit : CommandersController.MaxPartnerOffset,
                        Default = new OpenApiInteger(limit ? CommandersController.DefaultPartnerLimit : 0),
                    };
                    break;
            }
            return;
        }

        if (context.ParameterInfo is not { Name: "q" } query)
            return;

        var action = query.Member;
        if (action.DeclaringType == typeof(CardsController) && action.Name is nameof(CardsController.Search) or nameof(CardsController.GetSets))
            parameter.Schema.MaxLength = CardsController.MaxQueryLength;

        if (action.DeclaringType == typeof(CardsController) && action.Name == nameof(CardsController.GetSets))
            parameter.Description = "Filter sets by card or set name, o:, t:, r:, c: and cmc comparisons. " +
                "Set names and codes always match literal text ignoring case. " + FormatHelp + PatternHelp;
        else if (action.DeclaringType == typeof(CardsController) && action.Name == nameof(CardsController.Search))
            parameter.Description = "Search by name, name:\"...\", o:, t:, s:, r:, c: and cmc comparisons. " + FormatHelp + PatternHelp;
        else if (action.DeclaringType == typeof(ExploreController) && action.Name == nameof(ExploreController.Search))
            parameter.Description = "For kind=card, use catalogue search syntax. " + FormatHelp;
    }
}

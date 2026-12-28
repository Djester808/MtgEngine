using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Services;

/// <summary>A single optional starting point for an unassigned row. No catalogue calls or writes.</summary>
internal static class DeckCategoryRules
{
    private const string Ramp = "Ramp", Draw = "Card draw", Removal = "Removal", Wipe = "Board wipe";
    private const string Protection = "Protection", Recursion = "Recursion", Win = "Win condition", Lands = "Lands";

    internal static string[] Names => [Ramp, Draw, Removal, Wipe, Protection, Recursion, Win, Lands];

    internal static string? Suggest(CardDefinition card)
    {
        var role = CardRoleClassifier.Classify(card);
        if (role == CardRole.Land)
            return Lands;
        var text = card.OracleText ?? "";
        bool Has(string phrase) => text.Contains(phrase, StringComparison.OrdinalIgnoreCase);
        if (Has("you win the game"))
            return Win;
        if (Has("destroy all") || Has("exile all"))
            return Wipe;
        if (Has("gain hexproof") || Has("gain indestructible"))
            return Protection;
        if ((Has("return") || Has("put")) && (Has("from your graveyard") || Has("from a graveyard")))
            return Recursion;
        if (Has("damage to any target"))
            return Removal;
        return role switch
        {
            CardRole.Ramp => Ramp,
            CardRole.Draw => Draw,
            CardRole.Removal => Removal,
            _ => null,
        };
    }
}

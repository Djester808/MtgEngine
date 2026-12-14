namespace MtgEngine.Api.Dtos;

/// <summary>
/// Caps on the AI request bodies. Every one of these fields is attacker-controlled and
/// some reach a prompt, so each is bounded by model validation before a service runs.
/// </summary>
public static class AiRequestLimits
{
    /// <summary>A card name. The longest printed name is 141 characters.</summary>
    public const int CardName = 200;

    /// <summary>A card's rules text. The longest, faces joined, is about 2,150 characters.</summary>
    public const int CardText = 4000;

    /// <summary>Card names sent as the deck's contents; matches the mana fine-tune cap.</summary>
    public const int DeckCardNames = 500;

    /// <summary>One tag. Deck tags are stored trimmed to this length.</summary>
    public const int Tag = 60;

    /// <summary>A deck's own tags; the same cap as <see cref="UpdateDeckRequest.Tags"/>.</summary>
    public const int DeckTags = 50;

    /// <summary>Focus tags typed for one suggestions run, on top of the deck's own.</summary>
    public const int FocusTags = 20;

    /// <summary>Synergy focus: the client sends the deck's tags and the focus tags together.</summary>
    public const int Focus = DeckTags + FocusTags;

    /// <summary>Cards scored in one synergy batch: one browse page. Larger batches risk truncating the model's reply.</summary>
    public const int BatchCards = 40;

    /// <summary>The reason a proposed swap carries back from a refine preview.</summary>
    public const int SwapReason = 1000;
}

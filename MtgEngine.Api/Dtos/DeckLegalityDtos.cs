namespace MtgEngine.Api.Dtos;

/// <summary>A reason the deck as a whole is not a legal Commander deck.</summary>
public enum DeckLegalityIssue
{
    /// <summary>CR 903.5a: exactly 100 cards, including the commander(s).</summary>
    DeckSize,

    /// <summary>CR 903.3: each deck has a card designated as its commander.</summary>
    NoCommander,

    /// <summary>CR 903.5a, 702.124b: the commander is one of the deck's 100 cards.</summary>
    CommanderNotInDeck,

    /// <summary>CR 903.3, 903.3a: the commander is a legendary creature or says it can be your commander.</summary>
    IneligibleCommander,

    /// <summary>CR 702.124: two commanders need matching partner abilities.</summary>
    IncompatiblePair,
}

/// <summary>A reason one card cannot be in this Commander deck.</summary>
public enum CardLegalityIssue
{
    /// <summary>Not legal in the format at all (Scryfall <c>not_legal</c>); CR 100.6, 113.6n.</summary>
    NotLegal,

    /// <summary>On the format's banned list (Scryfall <c>banned</c>); CR 100.6, 113.6n.</summary>
    Banned,

    /// <summary>CR 903.5b: more copies than its name allows (basic lands and CR 113.6n card text excepted).</summary>
    TooManyCopies,

    /// <summary>CR 903.5c, 903.5d: a colour outside the commander's colour identity.</summary>
    ColorIdentity,
}

/// <summary>One main-deck card with at least one legality issue.</summary>
/// <param name="OutsideColors">
/// The colours that put the card outside the commanders' combined identity (CR 903.5c, 903.5d,
/// 702.124c), in WUBRG order, as the same W/U/B/R/G letters a card's colour identity uses.
/// Empty unless <see cref="CardLegalityIssue.ColorIdentity"/> is listed.
/// </param>
public sealed record DeckLegalityCardDto(
    string OracleId,
    string Name,
    int Copies,
    CardLegalityIssue[] Issues,
    ManaColorDto[] OutsideColors);

/// <summary>
/// The server's Commander legality verdict for a deck (CR 903). Present only when the deck's format
/// is <c>commander</c>. The deck is legal only when both lists are empty.
/// </summary>
public sealed record DeckLegalityDto(
    bool IsLegal,
    int CardCount,
    DeckLegalityIssue[] Issues,
    DeckLegalityCardDto[] Cards);

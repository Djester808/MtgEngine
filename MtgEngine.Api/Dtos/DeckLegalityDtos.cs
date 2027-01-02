namespace MtgEngine.Api.Dtos;

/// <summary>A rule the deck as a whole fails in its format.</summary>
public enum DeckLegalityIssue
{
    /// <summary>Main is outside the format's size bounds, counting commanders (CR 100.2a, 903.5a, 903.12d).</summary>
    DeckSize,

    /// <summary>CR 903.3: each deck has a card designated as its commander.</summary>
    NoCommander,

    /// <summary>A designated commander is missing from Main (CR 903.5a, 903.12d, 702.124b).</summary>
    CommanderNotInDeck,

    /// <summary>The card cannot lead this format's deck (CR 903.3, 903.3a, 903.12c).</summary>
    IneligibleCommander,

    /// <summary>CR 702.124: two commanders need matching partner abilities.</summary>
    IncompatiblePair,

    /// <summary>Side exceeds the constructed limit of fifteen copies (CR 100.4a).</summary>
    SideboardSize,
}

/// <summary>A reason one card cannot be used as listed in this deck.</summary>
public enum CardLegalityIssue
{
    /// <summary>Outside the format's pool, including missing legality data (CR 100.6, 113.6n).</summary>
    NotLegal,

    /// <summary>On the format's banned list (Scryfall <c>banned</c>); CR 100.6, 113.6n.</summary>
    Banned,

    /// <summary>More copies than the English name allows, excepting basics and card text (CR 100.2a, 100.4a, 903.5b, 113.6n).</summary>
    TooManyCopies,

    /// <summary>A colour outside the commanders' combined identity (CR 903.5c–d, 903.12e).</summary>
    ColorIdentity,

    /// <summary>More than one copy of a restricted card across Main and Side.</summary>
    Restricted,
}

/// <summary>One card with all its violations on the boards judged by this format.</summary>
/// <param name="OracleId">The card's Oracle identifier.</param>
/// <param name="Name">English card name.</param>
/// <param name="Copies">Copies across all finishes in Main, plus Side for constructed and Oathbreaker.</param>
/// <param name="Issues">All rules this card fails.</param>
/// <param name="OutsideColors">
/// The colours that put the card outside the commanders' combined identity (CR 903.5c, 903.5d,
/// 702.124c), in WUBRG order, as the same W/U/B/R/G letters a card's colour identity uses.
/// Empty unless <see cref="CardLegalityIssue.ColorIdentity"/> is listed.
/// </param>
/// <param name="Limit">Allowed copies for TooManyCopies or Restricted, otherwise null.</param>
public sealed record DeckLegalityCardDto(
    string OracleId,
    string Name,
    int Copies,
    CardLegalityIssue[] Issues,
    ManaColorDto[] OutsideColors,
    int? Limit);

/// <summary>The server's advisory verdict for a supported deck format. A violation never prevents saving.</summary>
/// <param name="IsLegal">True when both issue lists are empty under the rules checked.</param>
/// <param name="CardCount">All Main copies, including commanders and unresolved cards.</param>
/// <param name="Issues">Deck-wide violations.</param>
/// <param name="Cards">Resolved cards with violations.</param>
/// <param name="MinCards">Minimum Main count, or null when unchecked.</param>
/// <param name="MaxCards">Maximum Main count, or null when unlimited or unchecked.</param>
/// <param name="SideboardCount">All Side copies, even when Side is not judged.</param>
/// <param name="SideboardLimit">Maximum Side count, or null when unchecked.</param>
/// <param name="Checked">All applicable issue names in declaration order, deck first, including rules passed.</param>
/// <param name="IsComplete">
/// False when part of the deck was not judged: Oathbreaker checks format legality alone, a card the
/// catalog cannot read is not checked in any format, and a commander's own rule can be unread or
/// wait for a chosen colour (see <see cref="CommanderRules"/>).
/// </param>
/// <param name="UnreadCopies">
/// Copies on the judged boards that the catalog could not read. They never make <paramref name="IsLegal"/> false.
/// </param>
public sealed record DeckLegalityDto(
    bool IsLegal,
    int CardCount,
    DeckLegalityIssue[] Issues,
    DeckLegalityCardDto[] Cards,
    int? MinCards,
    int? MaxCards,
    int SideboardCount,
    int? SideboardLimit,
    string[] Checked,
    bool IsComplete,
    int UnreadCopies)
{
    /// <summary>What the deck's commanders say about deck construction (CR 101.1, 113.6n). Empty for most.</summary>
    public CommanderRuleDto[] CommanderRules { get; init; } = [];
}

/// <summary>One commander's own deck-construction rule, such as "A deck with this commander has no maximum deck size."</summary>
/// <param name="Text">The sentences as printed, without the ability word and reminder text.</param>
/// <param name="IsRead">
/// False when the server does not understand the wording. Deck size and colour identity are then
/// absent from <see cref="DeckLegalityDto.Checked"/>, and the verdict is not complete.
/// </param>
/// <param name="ChoosesColor">The owner picks one colour for the deck: <c>commanderColor</c> on create and update.</param>
/// <param name="ColorMissing">
/// A colour is asked for, and the deck has none or one the commanders already have. Cards that need
/// the choice are then not reported. While the deck holds one, colour identity is absent from
/// <see cref="DeckLegalityDto.Checked"/> and the verdict is not complete.
/// </param>
public sealed record CommanderRuleDto(string Text, bool IsRead, bool ChoosesColor, bool ColorMissing);

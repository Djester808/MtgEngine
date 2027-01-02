using System.Text.Json;
using MtgEngine.Api.Mapping;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The oracle bulk file is not a list of playable cards, and the index has to know it.
/// </summary>
/// <remarks>
/// A tenth of the file — 3,953 of 36,494 entries — is art cards, tokens, emblems and
/// format supplements. Indexing them made them real everywhere at once: search returned
/// them, the card modal opened them, and the AI candidate pool counted them as legal.
/// <para>
/// The damage was worst as a commander. An art card carries the front-face name twice, a
/// type line of "Card // Card", and an <b>empty colour identity</b>, so picking one made
/// every card in Magic colour-legal — the candidate pool went from 12,063 to 30,727 and
/// carried no creature types for the build to find a tribe in.
/// </para>
/// </remarks>
public sealed class NonCardLayoutTests
{
    private static bool IsNonCard(string json) =>
        BulkDataService.IsNonCard(JsonDocument.Parse(json).RootElement);

    [Theory]
    // The art-series entry that shipped a broken commander, verbatim in shape.
    [InlineData("art_series", "Tovolar, Dire Overlord // Tovolar, Dire Overlord")]
    [InlineData("front_card", "Surprise!")]
    [InlineData("token", "Tyranid")]
    [InlineData("double_faced_token", "Foraging Squirrels // Foraging Squirrels (cont'd)")]
    [InlineData("emblem", "Koth of the Hammer Emblem")]
    [InlineData("planar", "The Great Aerie")]
    [InlineData("scheme", "What's Yours Is Now Mine")]
    [InlineData("vanguard", "Titania")]
    public void Things_that_are_not_cards_stay_out_of_the_index(string layout, string name)
    {
        Assert.True(IsNonCard($$"""{"layout":"{{layout}}","name":"{{name}}"}"""));
    }

    [Theory]
    // Double-faced and split layouts are real cards and must survive: the whole bug was a
    // fake "X // X" entry outranking the genuine transform card of the same name.
    [InlineData("normal")]
    [InlineData("transform")]
    [InlineData("modal_dfc")]
    [InlineData("adventure")]
    [InlineData("split")]
    [InlineData("saga")]
    [InlineData("meld")]
    [InlineData("prototype")]
    public void Real_cards_are_kept(string layout)
    {
        Assert.False(IsNonCard($$"""{"layout":"{{layout}}","name":"A Card"}"""));
    }

    [Theory]
    [InlineData("Token Enchantment — Aura Role // Token Enchantment — Aura Role", true)]
    [InlineData("Creature // Token Creature", true)]
    [InlineData("Creature — Tokenmaker", false)]
    [InlineData("Creature — Monk // Legendary Creature — Human Monk", false)]
    public void A_flip_card_is_excluded_only_for_the_word_Token_and_keeps_that_status_on_a_printing(string type, bool excluded)
    {
        using var json = JsonDocument.Parse($$"""{"oracle_id":"id","name":"Front // Back","layout":"flip","type_line":"{{type}}"}""");
        var card = CardParser.Parse(json.RootElement);
        Assert.NotNull(card);
        Assert.Equal(excluded, card.IsNonCard);
        Assert.Equal(excluded, CardParser.WithPrinting(card, null, null, null, null, "tst").IsNonCard);
    }

    [Fact]
    public void An_entry_with_no_layout_is_kept()
    {
        // Absent rather than unrecognised: dropping an entry because a field is missing
        // would quietly shrink the index if Scryfall ever stopped emitting it.
        Assert.False(IsNonCard("""{"name":"A Card"}"""));
    }

    [Fact]
    public void Layout_matching_ignores_case()
    {
        Assert.True(IsNonCard("""{"layout":"Art_Series","name":"X // X"}"""));
    }

    // The .dek export names a card by this (#262). A reversible printing is the same card as its regular
    // one, so reading the printing's own layout would lose the "adventure" its faces carry.
    [Theory]
    [InlineData("""{"oracle_id":"id","name":"Dead // Gone","layout":"split","type_line":"Instant // Instant","card_faces":[{"name":"Dead","type_line":"Instant"},{"name":"Gone","type_line":"Instant"}]}""", "split")]
    [InlineData("""{"name":"A // B","layout":"reversible_card","card_faces":[{"oracle_id":"id","name":"A","layout":"adventure","type_line":"Creature"},{"oracle_id":"id","name":"B","layout":"adventure","type_line":"Creature"}]}""", "adventure")]
    [InlineData("""{"oracle_id":"id","name":"A Card","type_line":"Creature"}""", null)]
    public void A_card_and_its_printings_and_deck_rows_carry_its_layout(string json, string? expected)
    {
        using var parsed = JsonDocument.Parse(json);
        var card = CardParser.Parse(parsed.RootElement)!;

        Assert.Equal(expected, card.Layout);
        Assert.Equal(expected, DomainMapper.ToDeckCard(CardParser.WithPrinting(card, null, null, null, null, "tst")).Layout);
    }
}

using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The live count behind the build's progress bar.
/// </summary>
/// <remarks>
/// It reads a half-written JSON answer as it streams, so it is approximate by design. What
/// it may not do is overshoot: it counted every quoted string to the end of the text, ran
/// on through <c>side</c>, <c>maybe</c> and <c>substitutes</c>, and a ninety-nine card deck
/// announced "130 named" while the bar sat pinned near full.
/// </remarks>
public sealed class NamedCardProgressTests
{
    [Fact]
    public void Nothing_is_named_before_the_answer_starts()
    {
        Assert.Equal(0, new AiBuildService.NamedCardCounter().Append(""));
        Assert.Equal(0, new AiBuildService.NamedCardCounter().Append("""{"thinking":"..."}"""));
        // The key has arrived but the array has not.
        Assert.Equal(0, new AiBuildService.NamedCardCounter().Append("""{"main"""));
    }

    [Fact]
    public void A_mismatched_quote_can_start_the_main_key()
    {
        AssertEverySplit("\"\"main\":[\"Forest\"]", 17);
    }

    [Fact]
    public void Names_are_counted_as_they_complete()
    {
        // Ends on the comma, so both names are closed and both count.
        Assert.Equal(2, new AiBuildService.NamedCardCounter().Append("""{"main":["Sol Ring","Forest","""));
    }

    [Fact]
    public void A_half_written_name_is_not_counted_yet()
    {
        // Its closing quote has not arrived, so it is not a name the model has committed to.
        Assert.Equal(1, new AiBuildService.NamedCardCounter().Append("""{"main":["Sol Ring","For"""));
    }

    [Fact]
    public void The_count_stops_at_the_end_of_the_main_array()
    {
        // The regression, in miniature: three in main, three more spread across the boards
        // that follow. The answer to "how many of the ninety-nine are named" is three.
        const string answer = """
            {"main":["Sol Ring","Forest","Llanowar Elves"],
             "side":["Naturalize"],
             "maybe":["Regrowth"],
             "substitutes":["Rampant Growth"]}
            """;

        AssertEverySplit(answer, 19, 28, 45);
    }

    [Fact]
    public void Escaped_quotes_and_non_Latin_names_survive_every_split()
    {
        const string answer = """{"metadata":"mainland","main" : ["山","Жук \"英雄\" [青]","Árvore"],"side":["余"]}""";
        AssertEverySplit(answer, 36, 53, 62);
    }

    // Prefix lengths where the original whole-answer count changed, including the closing quote.
    private static void AssertEverySplit(string answer, params int[] completedAt)
    {
        var singleChars = new AiBuildService.NamedCardCounter();
        for (int cut = 0; cut <= answer.Length; cut++)
        {
            var counter = new AiBuildService.NamedCardCounter();
            int expected = completedAt.Count(end => end <= cut);
            Assert.Equal(expected, counter.Append(answer[..cut]));
            Assert.Equal(completedAt.Length, counter.Append(answer[cut..]));
            if (cut > 0)
                Assert.Equal(expected, singleChars.Append(answer[(cut - 1)..cut]));
        }
    }

    [Fact]
    public void A_bracket_inside_a_card_name_does_not_end_the_count()
    {
        // Card names really do carry brackets, and ending the array on the first ']' seen
        // would stop counting partway through a legitimate list.
        const string answer = """{"main":["Erase [Not the Urza's Legacy One]","Forest"],"side":[]}""";

        Assert.Equal(2, new AiBuildService.NamedCardCounter().Append(answer));
    }

    [Fact]
    public void The_count_reaches_the_full_deck_and_goes_no_further()
    {
        var main = string.Join(",", Enumerable.Range(0, 99).Select(i => $"\"Card {i}\""));
        var answer = $$"""{"main":[{{main}}],"side":["Extra One","Extra Two"]}""";

        Assert.Equal(99, new AiBuildService.NamedCardCounter().Append(answer));
    }
}

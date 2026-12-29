using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>The ceiling on what is remembered, which no request can reach in a test.</summary>
public sealed class UnansweredCardsTests
{
    private readonly Clock _clock = new();

    [Fact]
    public void A_full_memory_takes_no_more_until_its_cards_are_due()
    {
        var cards = new UnansweredCards(_clock);
        for (var i = 0; i < UnansweredCards.Capacity; i++)
            cards.Add("cmd", $"{i}", "v");

        cards.Add("cmd", "late", "v");
        Assert.False(cards.Contains("cmd", "late", "v"));
        Assert.True(cards.Contains("cmd", "0", "v"));

        _clock.Ahead = UnansweredCards.Wait;
        Assert.False(cards.Contains("cmd", "0", "v"));
        cards.Add("cmd", "late", "v");
        Assert.True(cards.Contains("cmd", "late", "v"));
    }

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => _start + Ahead;
    }
}

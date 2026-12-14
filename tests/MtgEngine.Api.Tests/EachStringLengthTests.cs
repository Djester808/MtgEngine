using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The per-entry rule behind every capped list in the AI requests. Which fields carry it is
/// proved through the pipeline in AiRequestLimitsEndpointTests.
/// </summary>
public sealed class EachStringLengthTests
{
    private static readonly EachStringLengthAttribute Sixty = new(60);

    [Fact]
    public void An_entry_at_the_limit_passes_and_one_past_it_fails()
    {
        Assert.True(Sixty.IsValid(new[] { "ok", new string('x', 60) }));
        Assert.False(Sixty.IsValid(new[] { "ok", new string('x', 61) }));
    }

    [Fact]
    public void A_null_entry_fails()
    {
        // The services trim and compare entries; a null inside the list would be a 500.
        Assert.False(Sixty.IsValid(new[] { "ok", null }));
    }

    [Fact]
    public void An_absent_list_passes_and_an_empty_one_passes()
    {
        Assert.True(Sixty.IsValid(null));
        Assert.True(Sixty.IsValid(Array.Empty<string>()));
    }

    [Fact]
    public void Anything_but_a_list_of_strings_fails()
    {
        Assert.False(Sixty.IsValid("a lone string is not a list of entries"));
        Assert.False(Sixty.IsValid(new[] { 1, 2 }));
    }

    [Fact]
    public void The_message_names_the_field_and_the_limit()
    {
        Assert.Equal("Each Focus entry must be at most 60 characters.", Sixty.FormatErrorMessage("Focus"));
    }

    [Fact]
    public void A_minimum_length_refuses_a_shorter_entry_and_takes_one_at_it()
    {
        // The collection query facets: an empty facet entry is refused (#29, #67).
        var facet = new EachStringLengthAttribute(32) { MinimumLength = 1 };
        Assert.False(facet.IsValid(new[] { "W", "" }));
        Assert.True(facet.IsValid(new[] { "W", new string('x', 32) }));
        Assert.False(facet.IsValid(new[] { new string('x', 33) }));
        Assert.True(Sixty.IsValid(new[] { "" }));
    }

    [Fact]
    public void A_minimum_length_is_named_in_the_message()
    {
        Assert.Equal("Each Colors entry must be 1 to 32 characters.", new EachStringLengthAttribute(32) { MinimumLength = 1 }.FormatErrorMessage("Colors"));
    }
}

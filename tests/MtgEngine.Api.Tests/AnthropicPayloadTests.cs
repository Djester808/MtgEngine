using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// The shape of the request that actually goes on the wire.
/// </summary>
/// <remarks>
/// Every field here is one the provider rejects, silently ignores, or bills against the
/// answer — so a payload that is merely plausible is not good enough, and none of it is
/// visible from a response body. A deck build spent an entire 16,000-token budget thinking
/// and returned 1,543 characters of an unterminated JSON object; the caller's deserialiser
/// swallowed the failure, the build reported "0 candidates", and the user was shown an
/// empty deck with no error anywhere. These tests pin the two parameters that decide it.
/// </remarks>
public sealed class AnthropicPayloadTests
{
    private static AnthropicRequest Request() =>
        new(TestModels.Ids().Build, MaxTokens: 32000, Messages: [new { role = "user", content = "hi" }]);

    [Fact]
    public void Effort_is_sent_as_output_config_not_as_a_thinking_budget()
    {
        // The 5.5 models reason adaptively. A thinking.budget_tokens is a 400 from them —
        // "not supported for this model. Use thinking.type.adaptive and output_config.effort".
        var payload = TestModels.Payload(Request() with { Effort = "medium" });

        Assert.Equal("medium", payload.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(payload.TryGetProperty("thinking", out _));
    }

    [Fact]
    public void No_effort_means_no_output_config_at_all()
    {
        // Omitted, not sent empty: the provider default applies only when the key is absent.
        Assert.False(TestModels.Payload(Request()).TryGetProperty("output_config", out _));
    }

    [Fact]
    public void The_payload_never_carries_temperature()
    {
        // No current model takes a temperature: Opus 5.5 rejects the key outright, and
        // Sonnet 5.5 and Haiku 5.5 reject any value but the default - 0 included. So no
        // request sends one, whatever else it sets.
        var payload = TestModels.Payload(Request() with
        {
            Effort = "low",
            System = [new { type = "text", text = "system" }],
        });

        Assert.False(payload.TryGetProperty("temperature", out _));
    }
}

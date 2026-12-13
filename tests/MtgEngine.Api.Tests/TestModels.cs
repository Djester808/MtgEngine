using System.Text.Json;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Model ids for tests: one distinct, obviously fake id per role.
/// </summary>
/// <remarks>
/// Fake on purpose. A test that passed with a real id could be passing because the service
/// still carries that id as a literal; a test that sees "fake-judge" on the wire proves the
/// id came from configuration, and that it was the judge role's and not another's.
/// </remarks>
internal static class TestModels
{
    public static AnthropicModels Ids() => new()
    {
        Build = "fake-build",
        Refine = "fake-refine",
        Assess = "fake-assess",
        CommanderSuggestion = "fake-cmdr-suggest",
        DeckSuggestions = "fake-deck-reasons",
        SuggestionsJudge = "fake-judge",
        Synergy = "fake-synergy",
        ManaTune = "fake-mana-tune",
        CommanderAnalysis = "fake-cmdr-analysis",
        CardVision = "fake-vision",
    };

    public static IOptions<AnthropicModels> Options => Microsoft.Extensions.Options.Options.Create(Ids());

    public static IOptions<AnthropicModels> With(Action<AnthropicModels> change)
    {
        var ids = Ids();
        change(ids);
        return Microsoft.Extensions.Options.Options.Create(ids);
    }

    /// <summary>The request body exactly as it goes on the wire.</summary>
    public static JsonElement Payload(AnthropicRequest request) =>
        JsonSerializer.SerializeToElement(AnthropicClient.BuildPayload(request));

    /// <summary>
    /// Asserts the request runs on <paramref name="model"/> at <paramref name="effort"/> and
    /// sends no <c>temperature</c>.
    /// </summary>
    /// <remarks>
    /// Read off the serialised payload rather than the request object, because the payload is
    /// what the provider judges. Every current model rejects a non-default temperature — Opus
    /// 5.5 rejects the key outright — so its absence is the shape the docs require.
    /// </remarks>
    public static void AssertShape(AnthropicRequest? request, string model, string effort)
    {
        Assert.NotNull(request);
        var payload = Payload(request!);
        Assert.Equal(model, payload.GetProperty("model").GetString());
        Assert.Equal(effort, payload.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(payload.TryGetProperty("temperature", out _), "temperature must never be sent");
    }
}

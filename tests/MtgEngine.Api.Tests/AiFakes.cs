using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Data;
using MtgEngine.Api.Dtos;
using MtgEngine.Api.Services;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Fakes for driving the AI services through their public surface: only the Anthropic
/// client and the card data are faked, so the prompts and parsers under test are the real ones.
/// </summary>
internal static class AiFakes
{
    internal const string PickText = "Draw a card for each creature you control.";

    /// <summary>
    /// Records every request and answers each the way that caller's parser expects, so the
    /// service runs its whole path instead of stopping at an empty reply.
    /// </summary>
    internal sealed class Recorder : IAnthropicClient
    {
        public List<AnthropicRequest> Requests { get; } = [];
        public AnthropicRequest? Last => Requests.LastOrDefault();

        public Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            object answer = request.Operation switch
            {
                "deck-scoring" => new { scores = new[] { new { name = "card", score = 70, reason = "r" } } },
                "suggestions" => new
                {
                    reasons = new[]
                    {
                        new { name = "Pick", reason = "Draws.", cardQuote = "Draw a card for each creature", commanderQuote = "" },
                    },
                },
                "suggestions (doctrine)" => new { checks = Array.Empty<object>() },
                "single-card scoring" => new { score = 70, reason = "r" },
                "vision" => new { cardName = (string?)null },
                _ => new { },
            };
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                content = new[] { new { type = "text", text = JsonSerializer.Serialize(answer) } },
            }));
        }

        public Task<string> StreamTextAsync(
            AnthropicRequest request, Func<string, Task> onText,
            Func<int, Task>? onThinking = null, CancellationToken ct = default) =>
            SendAsync(request, ct);
    }

    /// <summary>Never hits: records the version it was asked for, then runs the factory.</summary>
    internal sealed class PassThroughCache : IAiCacheService
    {
        public List<string> Versions { get; } = [];

        public Task<T> GetOrCreateAsync<T>(
            string kind, string modelVersion, IEnumerable<string?> keyParts,
            Func<Task<T>> factory, TimeSpan? ttl = null, CancellationToken ct = default)
        {
            Versions.Add(modelVersion);
            return factory();
        }
    }

    internal sealed class Cards : ICardLookup
    {
        public Dictionary<string, CardDefinition> ById { get; } = new(StringComparer.Ordinal);

        public Task<CardDefinition?> GetByOracleIdAsync(string oracleId, CancellationToken ct = default) =>
            Task.FromResult(ById.TryGetValue(oracleId, out var d) ? d : null);

        public Task<CardDefinition?> GetByNameAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(ById.Values.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));

        public Task<CardDefinition?> GetByScryfallIdAsync(string scryfallId, CancellationToken ct = default) => Task.FromResult<CardDefinition?>(null);

        public Task<PrintingDto[]> GetPrintingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<PrintingDto[]>([]);

        public Task<RulingDto[]> GetRulingsAsync(string oracleId, CancellationToken ct = default) => Task.FromResult<RulingDto[]>([]);
    }

    /// <summary>The commander, and nothing recent.</summary>
    internal sealed class SuggestionCards : StubScryfallService
    {
        public override Task<CardDefinition?> GetByOracleIdAsync(string oracleId) =>
            Task.FromResult<CardDefinition?>(oracleId == "cmd" ? Card("cmd") : null);

        public override Task<(CardDefinition[] Cards, int Total)> GetCandidatePoolAsync(
            IReadOnlySet<ManaColor> commanderColors, CardDefinition? commander = null, string? query = null,
            IReadOnlySet<string>? setCodes = null, bool gameChangersOnly = false,
            CardType types = CardType.None, int? cmcMin = null, int? cmcMax = null,
            int limit = 50, int offset = 0)
        {
            CardDefinition[] cards = gameChangersOnly || setCodes is not null ? [] : [Card("card")];
            return Task.FromResult((cards, cards.Length));
        }

        public override Task<IReadOnlyList<RecentSetDto>> GetRecentSetsAsync(int monthsBack = 6, int? maxSets = null) =>
            Task.FromResult<IReadOnlyList<RecentSetDto>>([]);

        public override Task<PrintingDto[]> GetPrintingsAsync(string oracleId) =>
            Task.FromResult<PrintingDto[]>([]);
    }

    /// <summary>One card, in the top-synergy pool only.</summary>
    internal sealed class OnePick : ICandidateRanking
    {
        public Task<RankedPool> RankAsync(RankRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException("Suggestions rank all pools in one pass.");

        public Task<IReadOnlyList<RankedPool>> RankManyAsync(
            IReadOnlyList<RankRequest> requests, CancellationToken ct = default)
        {
            var pick = new RankedPool([new RankedCard(Card("Pick", PickText), 80, "r")], 1, 1);
            var empty = new RankedPool([], 0, 0);
            return Task.FromResult<IReadOnlyList<RankedPool>>([empty, pick, empty]);
        }
    }

    internal sealed class Doctrine : ICommanderDoctrine
    {
        public string Text => "DOCTRINE";
        public int ApproximateTokens => 1;
    }

    internal sealed class NoAnalysis : ICommanderAnalysis
    {
        public Task<CommanderRequirements> AnalyseAsync(CardDefinition commander, CancellationToken ct) =>
            Task.FromResult(CommanderRequirements.None);
    }

    internal sealed class NoCollections : StubCollectionService;

    internal sealed class NoSynergy : StubSynergyService;

    internal sealed class NoEdhrec : IEdhrecPoolService
    {
        public Task<IReadOnlyList<EdhrecCard>> GetCommanderPoolAsync(
            string commanderName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<EdhrecCard>>([]);
    }

    internal static CardDefinition Card(string oracleId, string text = "Draw a card.") =>
        new() { OracleId = oracleId, Name = oracleId, OracleText = text };

    internal static Cards CommanderAndCard()
    {
        var cards = new Cards();
        cards.ById["cmd"] = Card("cmd");
        cards.ById["card"] = Card("card");
        return cards;
    }

    internal static SynergyService Synergy(IAnthropicClient model, IOptions<AnthropicModels> models, MtgEngineDbContext db) =>
        new(db, new NoCollections(), CommanderAndCard(), model, models, new Doctrine(), new NoAnalysis(),
            new UnansweredCards(TimeProvider.System), NullLogger<SynergyService>.Instance);

    internal static DeckSuggestionsService Suggestions(
        IAnthropicClient model, IAiCacheService cache, IOptions<AnthropicModels> models) =>
        new(new SuggestionCards(), model, models, cache, new NoSynergy(), new OnePick(), new Doctrine(),
            new NoEdhrec(), NullLogger<DeckSuggestionsService>.Instance);
    /// <summary>Every string in the request's messages, in order: the prompt as the model reads it.</summary>
    /// <remarks>Read back out of the JSON, so content blocks and plain-string messages read alike.</remarks>
    internal static string PromptOf(AnthropicRequest request)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(request.Messages));
        var text = new StringBuilder();
        Collect(doc.RootElement, text);
        return text.ToString();

        static void Collect(JsonElement element, StringBuilder text)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    text.AppendLine(element.GetString());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        Collect(item, text);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                        Collect(property.Value, text);
                    break;
            }
        }
    }

    /// <summary>
    /// The player's text is in the prompt, and every copy of it sits inside a
    /// <c>&lt;tag&gt;</c> fence. A copy that closed the fence early, or one placed outside
    /// it, is left behind when the fenced spans are cut out.
    /// </summary>
    internal static void AssertOnlyFenced(string prompt, string tag, string text)
    {
        Assert.Contains(text, prompt, StringComparison.Ordinal);
        var outside = Regex.Replace(
            prompt, $"<{tag}>.*?</{tag}>", string.Empty, RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(text, outside, StringComparison.Ordinal);
    }
}

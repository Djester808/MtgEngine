using System.ComponentModel.DataAnnotations;

namespace MtgEngine.Api.Services;

/// <summary>
/// Which Claude model each AI role runs on, bound from the <c>Anthropic:Models</c> section.
/// </summary>
/// <remarks>
/// The ids live in configuration, not in code: <c>appsettings.json</c> carries the defaults,
/// and any one role can be moved without a build — user-secrets in development
/// (<c>dotnet user-secrets set "Anthropic:Models:Assess" "..."</c>) or an environment
/// variable in production (<c>Anthropic__Models__Assess</c>). Before this the ids were
/// string constants in seven files, and the cache versions repeated them by hand.
/// <para>
/// Validated on start, so a missing or oversized id stops the app at boot rather than
/// surfacing as a 400 from the provider on the first request that needs it.
/// </para>
/// <para>
/// Every cached service derives its cache version from the id it runs on, so changing a
/// role here also turns over that role's cache. That is why the id has a length cap: the
/// version is stored in a column of <see cref="CacheVersionColumnLength"/> characters.
/// </para>
/// </remarks>
public sealed class AnthropicModels
{
    /// <summary>Configuration section the ids are bound from.</summary>
    public const string SectionName = "Anthropic:Models";

    /// <summary>
    /// Length of the <c>ModelVersion</c> column every AI cache row is keyed on
    /// (<c>HasMaxLength(64)</c> in <c>MtgEngineDbContext</c>).
    /// </summary>
    public const int CacheVersionColumnLength = 64;

    /// <summary>
    /// Longest model id accepted, sized so the longest cache version built from it still
    /// fits <see cref="CacheVersionColumnLength"/>.
    /// </summary>
    /// <remarks>
    /// The binding case is a deck-aware synergy score with a focus:
    /// <c>{id}-doctrine-v8-deckaware-{8 hex}-focus-{8 hex}</c>, which is the id plus 46
    /// characters. 64 − 46 = 18, which holds every current undated id. A dated id
    /// (25 characters) does not fit, and is refused at start rather than written to a
    /// column it overflows.
    /// </remarks>
    public const int MaxIdLength = 18;

    /// <summary>The deck build. The most reasoning-heavy call in the app.</summary>
    [Required, StringLength(MaxIdLength)]
    public string Build { get; set; } = string.Empty;

    /// <summary>The refine pass that swaps a built deck's weakest cards.</summary>
    [Required, StringLength(MaxIdLength)]
    public string Refine { get; set; } = string.Empty;

    /// <summary>The assessment of a finished build. The same model as the build by default.</summary>
    /// <remarks>
    /// A role of its own so it can be moved by configuration alone, because two attempts to
    /// make this call cheaper were measured on the previous generation and neither held up.
    /// Both ran through tools/deck-eval over the same three cases; the assessment is 46% of
    /// a build's wall clock (57.6s of 125s), so the idea is a reasonable one.
    /// <para>
    /// <b>Flagship at low effort</b> — 57.6s to 23.5s, and findings carrying an actionable
    /// fix went 12 to 7 across the three cases, down in every one. Too consistent to be noise.
    /// </para>
    /// <para>
    /// <b>Mid tier at medium effort</b> — 57.6s to about 36s, and actionable fixes held in
    /// aggregate (12 to 11) but collapsed on one case, whose findings fell from 10 to 4. A
    /// second sample of that case would have settled whether it was variance; it was not
    /// obtainable, so the role stays on the flagship rather than ship on one bad data point.
    /// </para>
    /// <para>
    /// Both experiments are cheap to redo — see tools/deck-eval/README.md — and the thing
    /// they buy is worth little: the plan is streamed to the player before this call runs,
    /// so nobody is waiting on it. It is the critique that would get worse, and the
    /// critique's whole value is the part that says what to change.
    /// </para>
    /// </remarks>
    [Required, StringLength(MaxIdLength)]
    public string Assess { get; set; } = string.Empty;

    /// <summary>Proposing commanders from a player's description.</summary>
    [Required, StringLength(MaxIdLength)]
    public string CommanderSuggestion { get; set; } = string.Empty;

    /// <summary>The reason writer for deck suggestions.</summary>
    [Required, StringLength(MaxIdLength)]
    public string DeckSuggestions { get; set; } = string.Empty;

    /// <summary>The judge that checks the suggestion reasons. The correctness gate.</summary>
    [Required, StringLength(MaxIdLength)]
    public string SuggestionsJudge { get; set; } = string.Empty;

    /// <summary>Synergy scoring, batched and single-card.</summary>
    [Required, StringLength(MaxIdLength)]
    public string Synergy { get; set; } = string.Empty;

    /// <summary>Mana-base fine-tuning advice.</summary>
    [Required, StringLength(MaxIdLength)]
    public string ManaTune { get; set; } = string.Empty;

    /// <summary>Reading a commander's requirements out of its rules text.</summary>
    [Required, StringLength(MaxIdLength)]
    public string CommanderAnalysis { get; set; } = string.Empty;

    /// <summary>Reading a card from a photo.</summary>
    [Required, StringLength(MaxIdLength)]
    public string CardVision { get; set; } = string.Empty;
}

/// <summary>Registers <see cref="AnthropicModels"/>.</summary>
internal static class AnthropicModelsRegistration
{
    /// <summary>
    /// Binds <see cref="AnthropicModels"/> from <see cref="AnthropicModels.SectionName"/> and
    /// validates it at start.
    /// </summary>
    /// <remarks>
    /// One method so the app and the validation test register it the same way: a test of a
    /// copy of this chain would pass while the app's own registration drifted.
    /// </remarks>
    public static IServiceCollection AddAnthropicModels(this IServiceCollection services)
    {
        services.AddOptions<AnthropicModels>()
            .BindConfiguration(AnthropicModels.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }
}

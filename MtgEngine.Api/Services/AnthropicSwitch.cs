namespace MtgEngine.Api.Services;

/// <summary>
/// Whether this run may call the Anthropic API, read from <c>Anthropic:Enabled</c> (#228).
/// </summary>
/// <remarks>
/// A development run reads the owner's key from user-secrets, so any page that asks the model
/// something is billed; the scanner page asks by itself. Off is for the runs that only check
/// something else. The <c>no-ai</c> launch profile sets it.
/// </remarks>
internal static class AnthropicSwitch
{
    public const string EnabledPath = "Anthropic:Enabled";

    /// <summary>
    /// Registers the one <see cref="IAnthropicClient"/>: the real one, whose key is checked here so
    /// a misconfigured deployment fails at boot, or with the switch off one that cannot send.
    /// </summary>
    public static IServiceCollection AddAnthropicClient(this IServiceCollection services, IConfiguration config)
    {
        if (!IsEnabled(config))
            return services.AddSingleton<IAnthropicClient, SwitchedOffAnthropicClient>();

        SecretConfig.AnthropicApiKey(config);
        return services.AddSingleton<IAnthropicClient, AnthropicClient>();
    }

    // On when absent or blank. Any other value that is neither stops the app: read as "on", a typo would be billed.
    private static bool IsEnabled(IConfiguration config)
    {
        var value = config[EnabledPath];
        if (string.IsNullOrWhiteSpace(value))
            return true;

        return bool.TryParse(value, out var enabled)
            ? enabled
            : throw new ConfigurationException($"{EnabledPath} must be true or false.");
    }
}

/// <summary>
/// The client of a run with the AI switched off. It is given no key, address or
/// <see cref="HttpClient"/>, so there is nothing it could send a request with.
/// </summary>
/// <remarks>
/// A <see cref="ConfigurationException"/>, so a route that has to ask the model answers 503 like
/// any other missing setup, even where scoring would serve the stored scores after a provider
/// failure. Card suggestions whose scores are all stored come back without the reason check.
/// </remarks>
internal sealed class SwitchedOffAnthropicClient : IAnthropicClient
{
    public Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default) => Refuse(request);

    public Task<string> StreamTextAsync(
        AnthropicRequest request,
        Func<string, Task> onText,
        Func<int, Task>? onThinking = null,
        CancellationToken ct = default) => Refuse(request);

    private static Task<string> Refuse(AnthropicRequest request) =>
        Task.FromException<string>(new ConfigurationException(
            $"The AI is switched off for this run ({AnthropicSwitch.EnabledPath} is false); "
            + $"'{request.Operation}' was not sent."));
}

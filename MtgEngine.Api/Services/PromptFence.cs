namespace MtgEngine.Api.Services;

/// <summary>
/// Puts player-written text into a prompt as data: inside a named tag, with the text's own
/// angle brackets escaped so it cannot close the fence or open another one.
/// </summary>
/// <remarks>
/// The text reaches the model verbatim. Built from the raw text, a brief containing
/// <c>&lt;/player_brief&gt;</c> closed its fence, and whatever followed read as a line we
/// wrote. The callers still label the fence as a description, never as instructions.
/// </remarks>
internal static class PromptFence
{
    /// <summary>The deck the player described, in their own words.</summary>
    public const string Brief = "player_brief";

    /// <summary>The themes the player asked a deck to be built around.</summary>
    public const string Focus = "player_focus";

    /// <summary>The text, trimmed and escaped, between <c>&lt;tag&gt;</c> lines.</summary>
    public static string Wrap(string tag, string text) =>
        $"<{tag}>\n{Escape(text.Trim())}\n</{tag}>";

    /// <summary>One entry per line, each collapsed onto that line, then fenced as one.</summary>
    public static string Wrap(string tag, IEnumerable<string> entries) =>
        Wrap(tag, string.Join('\n', entries.Select(OneLine)));

    /// <summary>The entry with each run of whitespace as one space, as the prompt shows it.</summary>
    internal static string OneLine(string entry) =>
        string.Join(' ', entry.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Escape(string text) => text
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);
}

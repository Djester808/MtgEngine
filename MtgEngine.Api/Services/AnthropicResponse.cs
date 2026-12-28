using System.Text.Json;
using System.Text.Json.Serialization;

namespace MtgEngine.Api.Services;

/// <summary>
/// Parsing helpers for Anthropic Messages API responses.
/// </summary>
/// <remarks>
/// Every AI service asks the model for JSON in the prompt, which means the response
/// is only JSON by convention: the model may wrap it in markdown fences or add a
/// sentence of preamble. These helpers centralise the salvage logic so all five
/// services behave identically.
/// </remarks>
internal static class AnthropicResponse
{
    /// <summary>
    /// Returns the text of the first <c>text</c> content block, or empty if none.
    /// </summary>
    /// <remarks>
    /// Deliberately scans for the first block of type "text" rather than taking
    /// content[0]. The first block is not guaranteed to be text -- enabling extended
    /// thinking or a server-side tool puts a different block type first, which would
    /// make a positional lookup throw.
    /// </remarks>
    public static string ExtractText(string responseJson) => ExtractText(responseJson, out _);

    private static string ExtractText(string responseJson, out bool thinking)
    {
        thinking = false;
        using var doc = JsonDocument.Parse(responseJson);

        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
                continue;

            thinking |= type.ValueEquals("thinking");
            if (type.ValueEquals("text")
                && block.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String)
            {
                return text.GetString() ?? string.Empty;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Extracts the first complete JSON object from text that may carry markdown
    /// fences, preamble, or trailing commentary. Returns "{}" when no object is found.
    /// </summary>
    /// <remarks>
    /// Tracks string state and escapes so braces inside string literals -- e.g. a card
    /// name or reason containing '{' -- do not terminate the object early.
    /// </remarks>
    public static string ExtractJsonObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "{}";

        int start = text.IndexOf('{');
        if (start < 0)
            return "{}";

        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];

            if (escaped)
            { escaped = false; continue; }
            if (c == '\\' && inString)
            { escaped = true; continue; }
            if (c == '"')
            { inString = !inString; continue; }
            if (inString)
                continue;

            if (c == '{')
                depth++;
            else if (c == '}' && --depth == 0)
                return text[start..(i + 1)];
        }

        // Unbalanced: return from '{' to the end and let the caller's deserialiser fail.
        return text[start..];
    }

    /// <summary>
    /// Convenience: response JSON -&gt; first text block -&gt; first JSON object -&gt; T.
    /// Returns default when the payload cannot be parsed.
    /// </summary>
    public static T? DeserializeJson<T>(string responseJson, bool allowThinkingOnly = false)
    {
        try
        {
            // ExtractText parses responseJson itself, so it belongs inside the guard —
            // a 2xx body that is not JSON (proxy HTML, truncated stream) used to throw
            // straight past this method's documented "returns default" contract.
            var text = ExtractText(responseJson, out bool thinking);
            // ExtractJsonObject's "{}" fallback is not evidence of a readable answer.
            // Only non-cached callers can accept a completed thinking-only turn.
            if (!text.Contains('{') && !(allowThinkingOnly && thinking && string.IsNullOrWhiteSpace(text)))
                return default;

            var json = ExtractJsonObject(text);
            return JsonSerializer.Deserialize<T>(json, AnswerOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>Fail before an unreadable answer can become a successful result or cache entry.</summary>
    public static T RequireJson<T>(string responseJson, bool allowThinkingOnly = false) where T : class =>
        DeserializeJson<T>(responseJson, allowThinkingOnly)
        ?? throw new AiUpstreamException("Anthropic", System.Net.HttpStatusCode.OK, "Response was not usable JSON.") { OwnReason = true };

    internal static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    // Only model replies are approximate. Cache serialization keeps the normal contract.
    private static readonly JsonSerializerOptions AnswerOptions = new(JsonOptions)
    {
        Converters = { new AnswerText(), new AnswerArrays() },
    };

    private sealed class AnswerText : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return reader.GetString();

            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }

    private sealed class AnswerArrays : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsArray;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(AnswerArray<>).MakeGenericType(typeToConvert.GetElementType()!))!;
    }

    private sealed class AnswerArray<T> : JsonConverter<T[]>
    {
        public override T[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // Parse the whole array first. A bad entry can be skipped, a cut array cannot.
            var array = JsonElement.ParseValue(ref reader);
            if (array.ValueKind != JsonValueKind.Array)
                return [];

            var items = new List<T>();
            foreach (var entry in array.EnumerateArray())
            {
                try
                {
                    if (entry.Deserialize<T>(options) is { } item)
                        items.Add(item);
                }
                catch (JsonException)
                {
                    // A malformed score or threshold must not discard its neighbours.
                }
            }
            return [.. items];
        }

        public override void Write(Utf8JsonWriter writer, T[] value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, JsonOptions);
    }
}

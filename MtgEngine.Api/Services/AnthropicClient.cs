using System.Net;
using System.Text;
using System.Text.Json;
using Polly.Timeout;

namespace MtgEngine.Api.Services;

/// <summary>
/// One call to the Anthropic Messages API.
/// </summary>
/// <remarks>
/// There is deliberately no <c>temperature</c>. Opus 5.5 rejects the sampling parameters
/// outright, and Sonnet 5.5 and Haiku 5.5 reject any value but the default — <c>0</c>
/// included — so a request that set one would be a 400 on every model this app runs.
/// Repeatability comes from a byte-stable prompt and a low <see cref="Effort"/>, not sampling.
/// </remarks>
/// <param name="Model">Model id, read from <see cref="AnthropicModels"/> for the caller's role.</param>
/// <param name="MaxTokens">Output ceiling for this call.</param>
/// <param name="Messages">
/// The <c>messages</c> array, as objects shaped like the wire format. Left loosely typed
/// because the blocks genuinely vary -- a plain string for text-only calls, an array of
/// typed blocks when a call carries an image or a cache breakpoint.
/// </param>
public sealed record AnthropicRequest(string Model, int MaxTokens, IReadOnlyList<object> Messages)
{
    /// <summary>
    /// How hard the model may think before answering — <c>low</c>, <c>medium</c>,
    /// <c>high</c>, <c>xhigh</c> or <c>max</c> — or null to take the provider default.
    /// </summary>
    /// <remarks>
    /// **Thinking is billed out of <see cref="MaxTokens"/>, not on top of it**, so effort
    /// and ceiling have to be chosen together. At the default effort a deck build spent all
    /// 16,000 of its tokens reasoning and emitted 1,543 characters of an unterminated JSON
    /// object; the parse failed, the caller read it as zero candidates, and the user was
    /// shown an empty deck with no error. Lowering effort leaves room for the answer.
    /// <para>
    /// This is the thinking control the 5.5 models accept. A <c>thinking.budget_tokens</c> is
    /// rejected outright by them — they reason adaptively and are steered by effort —
    /// so there is deliberately no token-budget knob here.
    /// </para>
    /// </remarks>
    public string? Effort { get; init; }

    /// <summary>Optional <c>system</c> blocks. Omitted from the payload entirely when null.</summary>
    public IReadOnlyList<object>? System { get; init; }

    /// <summary>
    /// Short label for logs, e.g. "refine" or "suggestions". Names which caller failed
    /// when an upstream error is logged, which the shared client cannot otherwise know.
    /// </summary>
    public string Operation { get; init; } = "request";

    /// <summary>
    /// The most retries this call may spend on transient failures, or null for the pipeline's
    /// own limit. Only lowers it: a value above that limit changes nothing.
    /// </summary>
    /// <remarks>
    /// Every retry is a billed call. A caller whose user can simply try again (the card
    /// scanner) caps its retries here rather than inherit the budget sized for a deck build.
    /// Not sent to the provider. <see cref="AnthropicClient"/> shares it with
    /// <see cref="AnthropicResilience"/> across HTTP retries and stream overloads.
    /// </remarks>
    public int? MaxRetries { get; init; }
}

/// <summary>
/// Sends prompts to the Anthropic Messages API.
/// </summary>
/// <remarks>
/// Exists so the AI services depend on an interface they can fake in a test rather than
/// on <see cref="HttpClient"/>. Before this, five services each rebuilt the same request:
/// the auth header, the API version, the error-to-exception mapping and the prompt-cache
/// logging were duplicated at nine call sites and could drift independently.
/// </remarks>
public interface IAnthropicClient
{
    /// <summary>Sends the request and returns the raw response JSON.</summary>
    /// <remarks>
    /// Returns the unparsed body on purpose: callers each want a different shape out of
    /// it and already share <see cref="AnthropicResponse"/> for the parsing.
    /// </remarks>
    /// <exception cref="AiUpstreamException">The provider failed, refused or cut off the answer.</exception>
    /// <exception cref="AiTimeoutException">The provider stopped sending response bytes.</exception>
    Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default);

    /// <summary>
    /// Read provider events during long calls even when the caller only needs the final answer.
    /// </summary>
    Task<string> StreamTextAsync(AnthropicRequest request, CancellationToken ct) =>
        StreamTextAsync(request, static _ => Task.CompletedTask, ct: ct);

    /// <summary>
    /// Sends the request with <c>stream: true</c>, reporting text as it arrives.
    /// </summary>
    /// <remarks>
    /// For calls long enough that a caller has to show progress. A buffered request gives
    /// nothing to report until it finishes, which on a deck build is minutes of a progress
    /// bar sitting on one step while the user wonders whether it has died.
    /// <para>
    /// <paramref name="onText"/> receives only the new text in each delta. It must be
    /// cheap and must not throw — it is called from inside the read loop.
    /// </para>
    /// </remarks>
    /// <returns>The assembled text, stop details and usage in a Messages response envelope.</returns>
    /// <param name="onThinking">
    /// Called as the model reasons, with the running count of thinking characters. Thinking
    /// happens before a single visible token exists — on a deck build that is over two
    /// minutes of a progress bar with nothing to report — so a caller that wants to show
    /// liveness from the first second has to watch this instead.
    /// </param>
    /// <exception cref="AiUpstreamException">The provider failed, refused or cut off the answer.</exception>
    /// <exception cref="AiTimeoutException">The provider stopped sending complete lines or the call deadline elapsed.</exception>
    Task<string> StreamTextAsync(
        AnthropicRequest request,
        Func<string, Task> onText,
        Func<int, Task>? onThinking = null,
        CancellationToken ct = default);
}

public sealed class AnthropicClient : IAnthropicClient
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<AnthropicClient> _logger;
    private readonly TimeProvider _clock;
    private readonly string _apiKey;
    private readonly HashSet<string> _fallbackModels = new(StringComparer.Ordinal);

    private const string ApiVersion = "2023-06-01";

    // A healthy build took 161 seconds to produce text. Pings and empty thinking
    // deltas still count as activity. Allow five minutes between complete lines.
    // https://platform.claude.com/docs/en/build-with-claude/thinking/reference/blocks
    private static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromMinutes(5);

    // AnthropicResilience records a 161 + 8 s build (assessment is a separate 118 s call).
    // Allow its full 900 s header budget plus one 300 s idle window. This also preserves
    // the 1,000 s active stream in AnthropicStopReasonTests. AiBuildService caps thinking
    // and output together at 32,000 tokens. No minimum token rate is known, so this is
    // a policy limit, not a prediction of how long a full-budget answer will take.
    private static readonly TimeSpan StreamDeadline = TimeSpan.FromMinutes(20);

    public AnthropicClient(
        IHttpClientFactory httpFactory, IConfiguration config, ILogger<AnthropicClient> logger, TimeProvider clock)
    {
        _httpFactory = httpFactory;
        _logger = logger;
        _clock = clock;
        _apiKey = SecretConfig.AnthropicApiKey(config);
        foreach (var entry in config.GetSection("Anthropic:FallbackModels").GetChildren())
        {
            var model = entry.Value;
            if (!string.IsNullOrWhiteSpace(model))
                _fallbackModels.Add(model);
        }
    }

    // Wrap only provider I/O. A progress callback can itself fail writing to the caller.
    private static async Task<T> FromProviderAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        try
        {
            return await operation(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new AiUpstreamException("Anthropic", ex);
        }
        // The pipeline's timeout, or the client's own. A caller who left stays a cancellation.
        catch (Exception ex) when (ex is TimeoutRejectedException or TaskCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new AiTimeoutException("Anthropic did not answer in time.", ex);
        }
    }

    // The handler pipeline has finished by the time we read the body. Give each
    // line (including pings and separators) or buffered chunk its own deadline.
    private async Task<T> ReadWithIdleTimeoutAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var idle = new CancellationTokenSource(BodyIdleTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
        try
        {
            return await FromProviderAsync(read, linked.Token);
        }
        catch (OperationCanceledException ex)
        {
            // A disconnect wins even if the timer also fired. Preserve the caller's token.
            ct.ThrowIfCancellationRequested();
            if (idle.IsCancellationRequested)
                throw new AiTimeoutException("Anthropic response body stalled.", ex);
            throw;
        }
    }

    private async Task<string> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        using var stream = await ReadWithIdleTimeoutAsync(content.ReadAsStreamAsync, ct);
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await ReadWithIdleTimeoutAsync(token => stream.ReadAsync(buffer.AsMemory(), token).AsTask(), ct);
            if (count == 0)
                break;
            body.Write(buffer, 0, count);
        }

        // Keep HttpContent's charset and BOM handling, including for error bodies.
        using var buffered = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
        buffered.Headers.ContentType = content.Headers.ContentType;
        return await buffered.ReadAsStringAsync(ct);
    }

    private string SerializeBody(AnthropicRequest request, bool stream)
    {
        var payload = BuildPayload(request);
        if (stream)
            payload["stream"] = true;
        if (_fallbackModels.Contains(request.Model))
            payload["fallbacks"] = "default";
        return JsonSerializer.Serialize(payload);
    }

    private HttpRequestMessage CreateRequest(AnthropicRequest request, string body)
    {
        var httpReq = new HttpRequestMessage(HttpMethod.Post, "v1/messages")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        httpReq.Headers.Add("x-api-key", _apiKey);
        httpReq.Headers.Add("anthropic-version", ApiVersion);
        if (_fallbackModels.Contains(request.Model))
            httpReq.Headers.Add("anthropic-beta", "server-side-fallback-2026-07-01");
        return httpReq;
    }

    public async Task<string> SendAsync(AnthropicRequest request, CancellationToken ct = default)
    {
        var callWatch = System.Diagnostics.Stopwatch.StartNew();
        var http = _httpFactory.CreateClient("AnthropicApi");
        using var httpReq = CreateRequest(request, SerializeBody(request, stream: false));
        if (request.MaxRetries is { } maxRetries)
            httpReq.Options.Set(AnthropicResilience.BudgetKey, new AnthropicResilience.RetryBudget(maxRetries));

        // Default ResponseContentRead would buffer outside the handler's timeouts.
        using var resp = await FromProviderAsync(
            token => http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, token), ct);
        var body = await ReadBodyAsync(resp.Content, ct);

        if (!resp.IsSuccessStatusCode)
            throw ProviderFailure(request, resp, body);

        LogCacheUsage(request.Operation, body);
        CheckStopReason(request, body);
        _logger.LogInformation(
            "Anthropic {Operation} completed in {Elapsed}ms", request.Operation,
            callWatch.ElapsedMilliseconds);
        return body;
    }

    /// <summary>
    /// Rejects a buffered answer when the model stopped before giving a usable answer: it ran out of
    /// budget, or it refused.
    /// </summary>
    /// <remarks>
    /// Both are a 200 with a body that happens to be unfinished or empty, so they reach the
    /// caller looking like a valid — but empty or short — result. Every caller here asks
    /// for JSON, and half an object or none deserialises to nothing, which is then reported
    /// as the model having found nothing. Naming it at the point it happens keeps the
    /// diagnosis from having to start three layers away.
    /// </remarks>
    private void CheckStopReason(AnthropicRequest request, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            var reason = root.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String
                ? sr.GetString()
                : null;
            string? category = null;
            if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                    category ??= TriggerCategory(block);
            }
            WarnOfFallback(request, ReadFallback(root), category, reason);
            CheckStopReason(request, reason, StopDetails(root));
        }
        catch (JsonException)
        {
            // Not our concern here; the caller's own parse reports an unusable body.
        }
    }

    /// <summary>The fallback model that ran, and the tokens of the attempts that were refused.</summary>
    private sealed record FallbackRun(string Model, long CacheRead, long CacheWrite, long Input, long Output);

    // A repeat request can go straight to the second model without a fallback content block.
    // Top-level usage covers only the model that answered; a refused attempt is counted nowhere else.
    private static FallbackRun? ReadFallback(JsonElement holder)
    {
        if (!holder.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object
            || !usage.TryGetProperty("iterations", out var iterations) || iterations.ValueKind != JsonValueKind.Array)
            return null;

        string? fallback = null;
        long cacheRead = 0, cacheWrite = 0, input = 0, output = 0;
        foreach (var entry in iterations.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if (entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.ValueEquals("fallback_message"))
            {
                if (entry.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                    && model.GetString() is { } name && !string.IsNullOrWhiteSpace(name))
                    fallback = name;
                continue;
            }
            cacheRead += ReadCount(entry, "cache_read_input_tokens");
            cacheWrite += ReadCount(entry, "cache_creation_input_tokens");
            input += ReadCount(entry, "input_tokens");
            output += ReadCount(entry, "output_tokens");
        }
        return fallback is null ? null : new FallbackRun(fallback, cacheRead, cacheWrite, input, output);
    }

    /// <summary>Why a model handed over, from the <c>trigger</c> only a fallback block carries.</summary>
    private static string? TriggerCategory(JsonElement block) =>
        block.ValueKind == JsonValueKind.Object
        && block.TryGetProperty("trigger", out var trigger) && trigger.ValueKind == JsonValueKind.Object
            ? RefusalCategory(trigger) : null;

    // A refusal by every model has its own warning. Zero refused tokens without a category means the
    // provider went straight to the fallback model. The name must not start with Log: the mutation
    // gate ignores those calls.
    private void WarnOfFallback(AnthropicRequest request, FallbackRun? run, string? category, string? stopReason)
    {
        if (run is not null && stopReason != "refusal")
            _logger.LogWarning(
                "Anthropic {Operation} asked {Model}; fallback model {Fallback} ran instead. Refused attempts "
                + "(category {Category}): cache_read={Hit} cache_write={Write} uncached_input={In} output={Out}",
                request.Operation,
                request.Model,
                AiExceptionHandler.SafeField(run.Model, _apiKey),
                AiExceptionHandler.SafeField(category ?? "(none)", _apiKey),
                run.CacheRead,
                run.CacheWrite,
                run.Input,
                run.Output);
    }

    /// <summary>The provider's stop details, if present.</summary>
    /// <param name="holder">The element holding <c>stop_details</c>: the response, or a stream delta.</param>
    private static JsonElement? StopDetails(JsonElement holder) =>
        holder.TryGetProperty("stop_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? details : null;

    /// <summary>The <c>stop_details.category</c> a refusal carries, if any.</summary>
    private static string? RefusalCategory(JsonElement? details) =>
        details is { } value && value.TryGetProperty("category", out var category)
        && category.ValueKind == JsonValueKind.String
            ? category.GetString()
            : null;

    /// <summary>A failed status or terminal stream error, logged once with the operation.</summary>
    /// <remarks>
    /// A rate limit is the provider asking for less traffic, not a fault here, so it is a warning.
    /// </remarks>
    private AiUpstreamException ProviderFailure(
        AnthropicRequest request,
        HttpResponseMessage response,
        string body,
        string? errorType = null)
    {
        var status = response.StatusCode;
        bool limited = status == HttpStatusCode.TooManyRequests || errorType == "rate_limit_error";
        _logger.Log(
            limited ? LogLevel.Warning : LogLevel.Error,
            "Anthropic {Operation} {Status}: {Diagnostic}",
            request.Operation,
            // A stream error arrives under a 200, so its own type says what happened.
            errorType is null ? status : (object)AiExceptionHandler.SafeField(errorType, _apiKey),
            AiExceptionHandler.ProviderDiagnostic(body, response.Content.Headers.ContentType?.MediaType, _apiKey));
        return new AiUpstreamException("Anthropic", status, body) { Logged = true };
    }

    /// <summary>One warning and one typed failure for either kind of incomplete answer.</summary>
    private void CheckStopReason(
        AnthropicRequest request,
        string? reason,
        JsonElement? details,
        int? outputTokens = null,
        int chars = 0,
        int thinking = 0)
    {
        if (reason == "refusal")
        {
            _logger.LogWarning(
                "Anthropic {Operation} was refused (category {Category}). There is no answer to use.",
                request.Operation,
                AiExceptionHandler.SafeField(RefusalCategory(details) ?? "(none)", _apiKey));
        }
        else if (reason is "max_tokens" or "model_context_window_exceeded")
        {
            if (outputTokens is null)
            {
                _logger.LogWarning(
                    "Anthropic {Operation} truncated at {Reason} (budget {Budget}, "
                    + "effort {Effort}). The answer is incomplete.",
                    request.Operation,
                    reason,
                    request.MaxTokens,
                    request.Effort);
            }
            else
            {
                _logger.LogWarning(
                    "Anthropic {Operation} truncated at {Reason}: {Output} output tokens "
                    + "(budget {Budget}), {Chars} chars of text, {Thinking} chars of thinking",
                    request.Operation,
                    reason,
                    outputTokens,
                    request.MaxTokens,
                    chars,
                    thinking);
            }
        }
        else
        {
            return;
        }

        throw new AiUpstreamException("Anthropic", HttpStatusCode.OK, reason) { Logged = true };
    }

    // The interface default adapts clients that only implement the callback overload.
    // Here we need to distinguish an unobserved answer from text already handed off.
    public Task<string> StreamTextAsync(AnthropicRequest request, CancellationToken ct) =>
        StreamTextAsync(request, null, ct: ct);

    public async Task<string> StreamTextAsync(
        AnthropicRequest request,
        Func<string, Task>? onText,
        Func<int, Task>? onThinking = null,
        CancellationToken ct = default)
    {
        using var deadline = new CancellationTokenSource(StreamDeadline, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var callWatch = System.Diagnostics.Stopwatch.StartNew();
        var body = SerializeBody(request, stream: true);
        var budget = new AnthropicResilience.RetryBudget(request.MaxRetries);
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                var answer = await StreamAttemptAsync(request, body, budget, callWatch, onText, onThinking, linked.Token);
                if (answer is not null)
                    return answer;

                var delay = AnthropicResilience.BackoffFor(budget.Used);
                budget.RecordRetry();
                _logger.LogWarning("Anthropic {Operation} stream overloaded, retry {Attempt}/{Max} in {Delay}",
                    request.Operation, budget.Used, budget.Limit, delay);
                await Task.Delay(delay, _clock, linked.Token);
            }
        }
        catch (OperationCanceledException ex)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
                throw new AiTimeoutException("Anthropic stream deadline elapsed.", ex);
            throw;
        }
    }

    // Null means an overload we can replay. Dispose this response before waiting and
    // keep text, thinking, stop details and usage local to this attempt.
    private async Task<string?> StreamAttemptAsync(
        AnthropicRequest request, string body, AnthropicResilience.RetryBudget budget,
        System.Diagnostics.Stopwatch callWatch, Func<string, Task>? onText, Func<int, Task>? onThinking,
        CancellationToken ct)
    {
        int thinkingChars = 0;
        bool sawThinking = false;
        var http = _httpFactory.CreateClient("AnthropicApi");
        using var httpReq = CreateRequest(request, body);
        httpReq.Options.Set(AnthropicResilience.BudgetKey, budget);

        // Headers-read, or HttpClient buffers the whole body and the point is lost.
        using var resp = await FromProviderAsync(
            token => http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, token), ct);

        if (!resp.IsSuccessStatusCode)
        {
            var error = await ReadBodyAsync(resp.Content, ct);
            throw ProviderFailure(request, resp, error);
        }

        var assembled = new StringBuilder();

        // The stop reason and final output count arrive on message_delta. Input and
        // cache counts arrive earlier on message_start. Without the stop reason an answer cut
        // at max_tokens is indistinguishable from a short one: the JSON never closes, the
        // caller's deserialiser returns default, and the build reports "0 candidates" with
        // nothing anywhere saying why.
        string? stopReason = null;
        bool messageStopped = false;
        JsonElement? stopDetails = null;
        FallbackRun? fallback = null;
        string? fallbackCategory = null;
        var usage = new Dictionary<string, int>();
        using var stream = await ReadWithIdleTimeoutAsync(resp.Content.ReadAsStreamAsync, ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (await ReadWithIdleTimeoutAsync(token => reader.ReadLineAsync(token).AsTask(), ct) is { } line)
        {
            // Anthropic's stream is SSE. Only the data lines carry anything; the event
            // lines and the blank separators are skipped.
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var json = line[5..].Trim();
            if (json.Length == 0 || json == "[DONE]")
                continue;

            string? delta = null;
            string? thinking = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var type))
                    continue;
                var frameType = type.GetString();

                // The provider failed after the 200 (overloaded, an internal error). What was
                // assembled so far is not an answer: returning it would hand the caller half a
                // deck as if the model had finished.
                if (frameType == "error")
                {
                    var errorType = root.TryGetProperty("error", out var error)
                        && error.ValueKind == JsonValueKind.Object
                        && error.TryGetProperty("type", out var code)
                        && code.ValueKind == JsonValueKind.String
                        ? code.GetString() : "stream_error";
                    if (errorType == "overloaded_error" && budget.CanRetry && (onText is null || assembled.Length == 0))
                        return null;

                    throw ProviderFailure(request, resp, json, errorType);
                }

                if (frameType == "message_stop")
                    messageStopped = true;

                if (frameType == "message_start" && root.TryGetProperty("message", out var message))
                    ReadUsage(message);

                if (frameType == "content_block_start" && root.TryGetProperty("content_block", out var block))
                    fallbackCategory ??= TriggerCategory(block);

                if (frameType == "message_delta")
                {
                    ReadUsage(root);
                    fallback = ReadFallback(root) ?? fallback;
                    if (root.TryGetProperty("delta", out var md)
                        && md.TryGetProperty("stop_reason", out var sr)
                        && sr.ValueKind == JsonValueKind.String)
                    {
                        stopReason = sr.GetString();
                        // Read from the delta, and from the frame itself in case it rides there.
                        var details = StopDetails(md);
                        if (RefusalCategory(details) is null)
                            details = StopDetails(root) ?? details;
                        stopDetails = details?.Clone();
                    }
                }

                if (frameType == "content_block_delta"
                    && root.TryGetProperty("delta", out var d2)
                    && d2.TryGetProperty("type", out var dt2)
                    && dt2.GetString() == "thinking_delta"
                    && d2.TryGetProperty("thinking", out var think))
                {
                    sawThinking = true;
                    thinking = think.GetString();
                }

                // Only content_block_delta carries visible text. Thinking deltas arrive on
                // the same stream and are deliberately not surfaced: they are not the answer,
                // and a caller counting the answer's shape would be misled by them.
                if (frameType == "content_block_delta"
                    && root.TryGetProperty("delta", out var d)
                    && d.TryGetProperty("type", out var dt)
                    && dt.GetString() == "text_delta"
                    && d.TryGetProperty("text", out var text))
                {
                    delta = text.GetString();
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Skipping a corrupt delta can leave valid JSON with part of the answer missing.
                throw new AiUpstreamException("Anthropic", resp.StatusCode, "Unreadable stream event.") { OwnReason = true };
            }

            if (!string.IsNullOrEmpty(thinking))
            {
                // Counted whether or not a caller is listening: the total is what the
                // truncation log reports, and gating it on the callback made a budget
                // problem look like the model had not thought at all.
                thinkingChars += thinking.Length;
                if (onThinking is not null)
                    await onThinking(thinkingChars).WaitAsync(ct);
                continue;
            }

            if (string.IsNullOrEmpty(delta))
                continue;

            assembled.Append(delta);
            if (onText is not null)
                await onText(delta).WaitAsync(ct);
        }

        ct.ThrowIfCancellationRequested();
        if (!messageStopped && string.IsNullOrWhiteSpace(stopReason))
            throw new AiUpstreamException("Anthropic", resp.StatusCode, "Stream ended without a stop signal.") { OwnReason = true };

        var full = assembled.ToString();
        int outputTokens = usage.GetValueOrDefault("output_tokens");
        if (usage.Count > 0)
            LogCacheUsage(request.Operation, name => usage.GetValueOrDefault(name));

        WarnOfFallback(request, fallback, fallbackCategory, stopReason);
        CheckStopReason(request, stopReason, stopDetails, outputTokens, full.Length, thinkingChars);
        _logger.LogInformation(
            "Anthropic {Operation} stream complete in {Elapsed}ms: stop={Stop}, {Output} "
            + "output tokens (budget {Budget}), {Chars} chars of text, {Thinking} chars "
            + "of thinking",
            request.Operation,
            callWatch.ElapsedMilliseconds,
            stopReason ?? "(none)",
            outputTokens,
            request.MaxTokens,
            full.Length,
            thinkingChars);

        // Re-shaped into the same envelope a buffered call returns, so every existing
        // parser works against a streamed response without knowing the difference.
        return JsonSerializer.Serialize(new
        {
            content = new[] { new { type = sawThinking && full.Length == 0 ? "thinking" : "text", text = full } },
            stop_reason = stopReason,
            stop_details = stopDetails,
            usage,
        });

        // Counts are cumulative. Replace only the fields present in each update.
        void ReadUsage(JsonElement holder)
        {
            if (!holder.TryGetProperty("usage", out var update) || update.ValueKind != JsonValueKind.Object)
                return;
            foreach (var field in update.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out var count))
                    usage[field.Name] = count;
            }
        }
    }

    /// <summary>The request body, shared by the buffered and streaming paths.</summary>
    internal static Dictionary<string, object> BuildPayload(AnthropicRequest request)
    {
        // A dictionary rather than an anonymous type so "system" can be left out of the
        // payload when unset, instead of serialising as an explicit null.
        var payload = new Dictionary<string, object>
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens,
            ["messages"] = request.Messages,
        };

        if (request.Effort is { } effort)
            payload["output_config"] = new Dictionary<string, object> { ["effort"] = effort };

        if (request.System is not null)
            payload["system"] = request.System;

        return payload;
    }

    /// <summary>
    /// Reports prompt-cache effectiveness. A read of ~0 across repeated calls with the
    /// same stable prefix means that prefix is not byte-stable and the cache is silently
    /// doing nothing.
    /// </summary>
    private void LogCacheUsage(string operation, string responseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return;

            LogCacheUsage(operation, name => ReadCount(usage, name));
        }
        catch (JsonException)
        {
            // Usage reporting must never break a call whose content parsed fine.
        }
    }

    private static int ReadCount(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private void LogCacheUsage(string operation, Func<string, int> read) =>
        _logger.LogInformation(
            "{Operation} tokens: cache_read={Hit} cache_write={Write} uncached_input={In} output={Out}",
            operation,
            read("cache_read_input_tokens"),
            read("cache_creation_input_tokens"),
            read("input_tokens"),
            read("output_tokens"));
}

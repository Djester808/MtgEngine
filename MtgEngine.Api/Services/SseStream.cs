using System.Text.Json;
using System.Text.Json.Serialization;

namespace MtgEngine.Api.Services;

/// <summary>
/// Runs a long AI call as a <c>text/event-stream</c> response: its events, a keep-alive
/// while it is quiet, and a typed <c>error</c> event when it fails.
/// </summary>
/// <remarks>
/// A stream has already answered 200 by the time most failures happen, so it cannot report
/// one as a status code. It reports it as <c>event: error</c> with the same
/// <c>status</c>, <c>title</c> and <c>detail</c> that <see cref="AiExceptionHandler"/> would
/// have sent, and logs it the same way. The detail is the handler's fixed, safe text: an
/// upstream body or an internal message never reaches the client.
/// <para>
/// A client that closes the stream is not a failure. It is logged at Debug and nothing more
/// is written.
/// </para>
/// </remarks>
public sealed class SseStream(ILogger<SseStream> logger, TimeProvider clock)
{
    /// <summary>
    /// How often a quiet stream sends a comment line.
    /// </summary>
    /// <remarks>
    /// A build can reason for minutes before its first card. Proxies and load balancers close
    /// a connection that has been idle for their timeout, commonly 60 s, and the client then
    /// sees a dropped stream instead of a deck. A comment every 15 s stays well inside that
    /// and is skipped by every SSE reader.
    /// </remarks>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    internal const string KeepAliveFrame = ": keep-alive\n\n";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <param name="response">The response to stream into.</param>
    /// <param name="run">The work. Its events go through the emitter; its result is the <c>final</c> event.</param>
    /// <param name="failureMessage">The detail for a failure this API does not map, such as a bug.</param>
    /// <param name="ct">The request's abort token.</param>
    public async Task RunAsync<T>(HttpResponse response, Func<SuggestionEmit, Task<T>> run,
        string failureMessage, CancellationToken ct)
    {
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        // The keep-alive writes from its own loop, so every write takes the lock: two frames
        // interleaved mid-line would corrupt both.
        using var writeLock = new SemaphoreSlim(1, 1);
        async Task Write(string frame)
        {
            await writeLock.WaitAsync(ct);
            try
            {
                // WriteAsync flushes the body writer itself, so each frame leaves at once.
                await response.WriteAsync(frame, ct);
            }
            finally
            {
                writeLock.Release();
            }
        }
        Task Emit(string name, object payload) =>
            Write($"event: {name}\ndata: {JsonSerializer.Serialize(payload, Json)}\n\n");

        using var stopKeepAlive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var keepAlive = KeepAliveAsync(Write, stopKeepAlive.Token);
        try
        {
            await Emit("final", (await run(Emit))!);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            logger.LogDebug("Client closed the stream on {Path}", response.HttpContext.Request.Path);
        }
        catch (Exception ex)
        {
            await FailAsync(response, ex, failureMessage, Emit, ct);
        }
        finally
        {
            await stopKeepAlive.CancelAsync();
            await keepAlive;
        }
    }

    private async Task FailAsync(
        HttpResponse response, Exception ex, string failureMessage,
        Func<string, object, Task> emit, CancellationToken ct)
    {
        var (status, title, detail) = AiExceptionHandler.Describe(ex);
        if (status == 0)
            (status, title, detail) = (StatusCodes.Status500InternalServerError, "Request failed", failureMessage);

        AiExceptionHandler.LogFailure(logger, response.HttpContext.Request.Path, ex, status);

        try
        {
            await emit("error", new { status, title, detail });
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The client left while the failure was being reported; there is no one to tell.
        }
        catch (IOException)
        {
            // The connection broke under the write; the failure itself is already logged.
        }
    }

    private async Task KeepAliveAsync(Func<string, Task> write, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(KeepAliveInterval, clock);
            while (await timer.WaitForNextTickAsync(ct))
                await write(KeepAliveFrame);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The stream ended, or the client left.
        }
        catch (IOException)
        {
            // The connection broke; the main loop finds out on its next write.
        }
    }
}

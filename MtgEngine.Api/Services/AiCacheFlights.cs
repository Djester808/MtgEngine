using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace MtgEngine.Api.Services;

/// <summary>Shares overlapping cache misses across request scopes in one API host.</summary>
public sealed class AiCacheFlights
{
    private readonly record struct Key(string Kind, string ModelVersion, string Hash, Type AnswerType);

    // Wrap even a null answer to distinguish it from an owner that left without an outcome.
    private sealed record Answer<T>(T Value);

    private sealed class Flight : IDisposable
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Callers { get; set; }
        public object? Outcome { get; set; }

        public void Dispose() => Gate.Dispose();
    }

    private readonly ConcurrentDictionary<Key, Flight> _flights = new();
    private readonly Lock _membership = new();

    internal int Count => _flights.Count;

    internal int WaitingCount
    {
        get
        {
            lock (_membership)
                return _flights.Values.Sum(f => f.Callers - 1);
        }
    }

    // Lookup and joining must be atomic with the last departure. No I/O or waiting
    // for the owner under this lock: unrelated keys can build concurrently.
    private Flight Join(Key key)
    {
        lock (_membership)
        {
            var flight = _flights.GetOrAdd(key, static _ => new Flight());
            flight.Callers++;
            return flight;
        }
    }

    private void Leave(Key key, Flight flight, bool entered)
    {
        lock (_membership)
        {
            if (entered)
                flight.Gate.Release();
            if (--flight.Callers == 0)
            {
                _flights.TryRemove(key, out _);
                // mutation-gate equivalent `;`: a SemaphoreSlim whose AvailableWaitHandle is never read holds nothing to free
                flight.Dispose();
            }
        }
    }

    internal async Task<T> RunAsync<T>(
        string kind,
        string modelVersion,
        string hash,
        Func<Task<T>> build,
        CancellationToken ct)
    {
        var key = new Key(kind, modelVersion, hash, typeof(T));
        var flight = Join(key);
        bool entered = false;
        try
        {
            await flight.Gate.WaitAsync(ct);
            entered = true;

            if (flight.Outcome is Answer<T> answer)
                return answer.Value;
            if (flight.Outcome is ExceptionDispatchInfo failure)
                failure.Throw();

            try
            {
                var value = await build();
                // An owner that left leaves no outcome, even when its answer came in as it went.
                ct.ThrowIfCancellationRequested();
                flight.Outcome = new Answer<T>(value);
                return value;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A provider failure belongs to the whole flight. A caller's cancellation
                // leaves no outcome, so the next waiter can use its own scope and token.
                flight.Outcome = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }
        finally
        {
            Leave(key, flight, entered);
        }
    }
}

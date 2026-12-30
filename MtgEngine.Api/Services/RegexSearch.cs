using System.Text.RegularExpressions;

namespace MtgEngine.Api.Services;

/// <summary>One synchronous scan, including every excluded name pattern in the query.</summary>
/// <param name="match">The engine call; a test replaces it to time out on demand.</param>
internal sealed class RegexSearch(TimeProvider clock, CancellationToken ct, Func<Regex, string, bool>? match = null)
{
    private readonly Func<Regex, string, bool> _match = match ?? (static (regex, name) => regex.IsMatch(name));
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);
    private readonly long _maxMatchTicks = (long)(clock.TimestampFrequency * MatchTimeout.TotalSeconds);
    private long _remaining = 2 * clock.TimestampFrequency;

    /// <summary>The one refusal of a slow pattern; card search answers it as a 400.</summary>
    private static InvalidRequestException TooSlow() => new("This pattern is too slow. Try a simpler one.");

    /// <summary>Card search must refuse an invalid pattern before a minus can invert a failed match.</summary>
    internal Func<string, bool> CompileForCardSearch(string pattern, bool matchCase) =>
        Compile(pattern, matchCase) ?? throw new InvalidRequestException("This pattern is not valid. Check its brackets and symbols.");

    /// <summary>
    /// Compiles a user-supplied name pattern with a hard match timeout, or null if the
    /// pattern is invalid. Compile once per pattern and reuse across the scan. Return
    /// the guarded predicate so no caller can accidentally bypass the search limit.
    /// </summary>
    internal Func<string, bool>? Compile(string pattern, bool matchCase)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var opts = (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase)
                       | RegexOptions.CultureInvariant;
            var regex = new Regex(pattern, opts, MatchTimeout);
            return name => IsMatch(regex, name);
        }
        // A half-typed regex is a normal thing for a user to send.
        catch (ArgumentException) { return null; }
    }

    // The engine's timeout is wall-clock time, so a pause of the computer can trip it. A slow
    // pattern trips it again on the same name; a pause does not. A name is never skipped: a
    // search either answers for every name or is refused.
    private bool IsMatch(Regex regex, string name) =>
        TryMatch(regex, name) ?? TryMatch(regex, name) ?? throw TooSlow();

    /// <summary>One try, charged to the budget; null when it reached the match timeout.</summary>
    private bool? TryMatch(Regex regex, string name)
    {
        ct.ThrowIfCancellationRequested();
        var start = clock.GetTimestamp();
        bool? matched;
        try
        {
            matched = _match(regex, name);
        }
        catch (RegexMatchTimeoutException)
        {
            matched = null;
        }

        // Only charge time inside the engine. Cap a descheduled call at one match
        // timeout so even a long pause cannot consume the entire search budget.
        _remaining -= Math.Min(clock.GetTimestamp() - start, _maxMatchTicks);
        ct.ThrowIfCancellationRequested();
        if (_remaining <= 0)
            throw TooSlow();
        return matched;
    }
}

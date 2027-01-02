using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Services;

/// <summary>
/// How many live Scryfall name lookups deck imports may make, bound from the
/// <c>DeckImport</c> configuration section.
/// </summary>
public sealed class DeckImportOptions
{
    public const string SectionName = "DeckImport";

    /// <summary>Live lookups one import may make. Zero uses the bulk catalogue and the answers already stored.</summary>
    public int LiveLookupsPerImport { get; set; } = 10;

    /// <summary>Live lookups all imports together may make in one minute.</summary>
    public int LiveLookupsPerMinute { get; set; } = 60;

    internal bool IsValid() => LiveLookupsPerImport >= 0 && LiveLookupsPerMinute > 0;
}

/// <summary>
/// The process-wide allowance of live Scryfall name lookups that deck imports share (#28).
/// </summary>
/// <remarks>
/// <para>
/// A name the bulk catalogue does not know falls back to the live API, and every live call
/// in the process queues on <see cref="ScryfallService"/>'s single slot at 110 ms a call. A
/// paste of junk names used to put one call per line in that queue, ahead of every other
/// user's card lookups.
/// </para>
/// <para>
/// This is a rate, not a concurrency limit, on purpose: one import at a time could still hold
/// the slot without a break. A lookup that finds a card the bulk catalogue lacks costs one more
/// live call for its printings, so sixty lookups a minute is at most 120 calls, about 13 seconds
/// of the slot's 60, however many users import at once. A lookup is taken without waiting; when
/// none is left the name is
/// reported unresolved, so an import never queues behind another.
/// </para>
/// </remarks>
public sealed class DeckImportLookupBudget : IDisposable
{
    private readonly FixedWindowRateLimiter _perMinute;

    public DeckImportLookupBudget(IOptions<DeckImportOptions> options)
    {
        PerImport = options.Value.LiveLookupsPerImport;
        _perMinute = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.Value.LiveLookupsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    /// <summary>Live lookups one import may make.</summary>
    public int PerImport { get; }

    /// <summary>Takes one lookup from the shared allowance; false when it is spent.</summary>
    public bool TryTake()
    {
        using var lease = _perMinute.AttemptAcquire();
        return lease.IsAcquired;
    }

    public void Dispose() => _perMinute.Dispose();
}

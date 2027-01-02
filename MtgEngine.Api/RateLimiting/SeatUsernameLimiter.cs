using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.RateLimiting;

/// <summary>
/// Counts life-counter seat sign-ins per name typed, whatever address they come from
/// (<see cref="RateLimitingOptions.SeatUsername"/>).
/// </summary>
/// <remarks>
/// The per-IP policy bounds one address; this bounds guessing one player's password through the
/// seat sign-in from many. App login has only its per-address limit.
/// It counts the name rather than the account, so a name nobody has is refused the same way and
/// the limit does not tell a caller which accounts exist.
/// </remarks>
public sealed class SeatUsernameLimiter(IOptions<RateLimitingOptions> limits) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        name => RateLimitingServiceCollectionExtensions.FixedWindow(name, limits.Value.SeatUsername));

    /// <summary>Takes a permit for a name, read as the password check reads it: trimmed, in any case.</summary>
    public RateLimitLease Acquire(string username) => _limiter.AttemptAcquire(username.Trim().ToLowerInvariant());

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Refuses a seat sign-in past its name's limit with the 429 every other limit answers.</summary>
/// <remarks>
/// A filter and not a rate-limit policy because the name is in the body, which the rate-limiting
/// middleware runs too early to read.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LimitSeatSignInsPerUsernameAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        // mutation-gate equivalent `context.ActionArguments.Values.OfType<SeatTokenRequest>().SingleOrDefault`: the action takes exactly one request and an invalid body is refused before this filter
        var request = context.ActionArguments.Values.OfType<SeatTokenRequest>().Single();

        using var lease = http.RequestServices.GetRequiredService<SeatUsernameLimiter>().Acquire(request.Username);
        if (lease.IsAcquired)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var limits = http.RequestServices.GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        await RateLimitingServiceCollectionExtensions
            .WriteRejectionAsync(new OnRejectedContext { HttpContext = http, Lease = lease }, limits)
            .ConfigureAwait(false);
        context.Result = new EmptyResult();
    }
}

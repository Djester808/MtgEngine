using System.Security.Claims;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Controllers;

/// <summary>Reads the signed-in caller's claims for the controllers.</summary>
public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// The value of a claim the action cannot run without, or a 401 when the token lacks it.
    /// </summary>
    /// <remarks>
    /// A token without the claim is a token this API cannot act on, so the caller is asked to
    /// sign in again (<see cref="AccountAuthenticationException"/>, 401) rather than handed a
    /// bare 500 — which is what the <c>InvalidOperationException</c> each controller used to
    /// throw became.
    /// </remarks>
    public static string RequiredClaim(this ClaimsPrincipal user, string type) =>
        user.FindFirstValue(type) is { Length: > 0 } value
            ? value
            : throw new AccountAuthenticationException("Sign in again to continue.");
}

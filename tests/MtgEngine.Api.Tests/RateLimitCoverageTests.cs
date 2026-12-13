using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.RateLimiting;
using MtgEngine.Api.Services;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Which endpoints carry which rate-limit policy, read from the routed endpoints' metadata,
/// so a new controller action is covered the day it is added.
/// </summary>
/// <remarks>
/// "AI-backed" is worked out from the code: an action is AI-backed when its controller's
/// constructor or one of its <c>[FromServices]</c> parameters needs, through any chain of
/// constructors and interface implementations in the API assembly, an
/// <see cref="IAnthropicClient"/>. A service resolved by hand from
/// <c>IServiceScopeFactory</c> is invisible to this walk. "Metered" means one of
/// <see cref="RateLimitPolicies.ModelMetering"/>.
/// </remarks>
public sealed class RateLimitCoverageTests : IDisposable
{
    private static readonly Assembly Api = typeof(IAnthropicClient).Assembly;

    private readonly ApiFactory _api = new();

    private (Endpoint Endpoint, ControllerActionDescriptor Action, string Name)[] Actions() =>
        [.. _api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<ControllerActionDescriptor>()))
            .Where(x => x.Action is not null)
            .Select(x => (x.Endpoint, x.Action!, $"{x.Action!.ControllerName}.{x.Action.ActionName}"))];

    private static string? Policy(Endpoint endpoint) =>
        endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

    private static bool AiBacked(ControllerActionDescriptor action) =>
        action.ControllerTypeInfo.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .Concat(action.Parameters
                .Where(p => p.BindingInfo?.BindingSource == BindingSource.Services)
                .Select(p => p.ParameterType))
            .Any(t => ReachesAnthropic(t, []));

    private static bool ReachesAnthropic(Type type, HashSet<Type> seen)
    {
        if (type == typeof(IAnthropicClient))
            return true;
        if (!seen.Add(type))
            return false;
        if (type.IsGenericType && type.GetGenericArguments().Any(t => ReachesAnthropic(t, seen)))
            return true;
        if (type.Assembly != Api)
            return false;
        if (type.IsInterface || type.IsAbstract)
        {
            return Api.GetTypes()
                .Where(t => t is { IsAbstract: false, IsInterface: false } && type.IsAssignableFrom(t))
                .Any(t => ReachesAnthropic(t, seen));
        }

        return type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(c => c.GetParameters())
            .Any(p => ReachesAnthropic(p.ParameterType, seen));
    }

    [Fact]
    public void Every_anonymous_endpoint_has_a_rate_limit_policy()
    {
        var anonymous = Actions().Where(x => x.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null).ToArray();

        // So this cannot pass by finding nothing.
        Assert.Contains(anonymous, x => x.Name == "Auth.Login");
        Assert.Contains(anonymous, x => x.Name == "Matches.Record");
        Assert.Contains(anonymous, x => x.Name == "Rules.GetMeta");

        Assert.Empty(anonymous.Where(x => Policy(x.Endpoint) is null).Select(x => x.Name));
    }

    [Fact]
    public void Every_ai_backed_endpoint_uses_a_model_metering_policy()
    {
        var aiBacked = Actions().Where(x => AiBacked(x.Action)).ToArray();

        // The detector must find the endpoints known to call the model, or it proves nothing.
        Assert.Contains(aiBacked, x => x.Name == "Vision.IdentifyCard");
        Assert.Contains(aiBacked, x => x.Name == "Decks.GetSuggestions");
        Assert.Contains(aiBacked, x => x.Name == "Commanders.GetCommanderSuggestions");
        Assert.Contains(aiBacked, x => x.Name == "Cards.Candidates");
        // ...and must not call everything AI-backed.
        Assert.DoesNotContain(aiBacked, x => x.Name == "Rules.GetMeta");

        Assert.Empty(aiBacked
            .Where(x => Policy(x.Endpoint) is not { } policy || !RateLimitPolicies.ModelMetering.Contains(policy))
            .Select(x => x.Name));
    }

    public void Dispose() => _api.Dispose();
}

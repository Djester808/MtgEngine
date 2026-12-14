using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace MtgEngine.Api.Security;

/// <summary>Configuration section <c>Moderation</c> (MtgEngine#139).</summary>
public sealed class ModerationOptions
{
    public const string SectionName = "Moderation";

    /// <summary>
    /// The account ids (the token's NameIdentifier) allowed to work the moderation queue.
    /// Empty by default: nobody is a moderator until one is configured. There is no UI for it.
    /// </summary>
    public string[] ModeratorUserIds { get; set; } = [];

    /// <summary>Reports one member may file in any 24 hours.</summary>
    public int MaxReportsPerDay { get; set; } = 20;

    internal bool IsValid() => MaxReportsPerDay >= 1;
}

/// <summary>
/// The <c>Moderator</c> authorization policy: a signed-in account whose id is listed in
/// <see cref="ModerationOptions.ModeratorUserIds"/>. Anyone else signed in gets 403.
/// </summary>
public static class ModeratorPolicy
{
    public const string Name = "Moderator";

    public static IServiceCollection AddModeration(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ModerationOptions>()
            .Bind(configuration.GetSection(ModerationOptions.SectionName))
            .Validate(o => o.IsValid(), "Moderation:MaxReportsPerDay must be at least 1.")
            .ValidateOnStart();
        services.AddSingleton<IAuthorizationHandler, ModeratorHandler>();
        services.AddAuthorizationBuilder().AddPolicy(Name, policy => policy
            .RequireAuthenticatedUser()
            .AddRequirements(new ModeratorRequirement()));
        return services;
    }

    private sealed class ModeratorRequirement : IAuthorizationRequirement;

    private sealed class ModeratorHandler(IOptionsMonitor<ModerationOptions> options) : AuthorizationHandler<ModeratorRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ModeratorRequirement requirement)
        {
            if (context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } id
                && options.CurrentValue.ModeratorUserIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }
}

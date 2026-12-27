using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MtgEngine.Api.Controllers;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Architecture rule for issue #24: a type an anonymous GET can return has nowhere to put
/// private data. "Counts are public, money is not" — and neither are a card row's notes,
/// tags, condition, language or acquisition snapshot, nor an account id.
/// </summary>
/// <remarks>
/// <see cref="PublicSurfacePrivacyTests"/> checks the JSON of today's endpoints. This one checks
/// the shapes, so a future property added to a public DTO (or a public DTO starting to embed
/// an owner DTO) fails the build even before anyone seeds data that would show the leak.
/// </remarks>
public sealed class PublicDtoPrivacyTests
{
    /// <summary>Property names that belong to the owner, never to an anonymous reader.</summary>
    private static readonly HashSet<string> PrivatePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Notes", "AddedAt", "PriceUsdAtAdd", "PriceUsdFoilAtAdd", "PriceUsdEtchedAtAdd", "PriceAtAdd",
        "FinishData", "Condition", "Tags", "Language", "PurchasePrice", "PurchaseCurrency", "Currency",
        "AuthorId", "OwnerId", "UserId", "Email", "PasswordHash", "CollectionValueUsd", "PrivateStats",
        "ValueUsd", "PricedCopies", "Valuation",
    };

    /// <summary>Owner-side types that must never be reachable from an anonymous response.</summary>
    private static readonly HashSet<Type> PrivateTypes =
    [
        typeof(CollectionCardDto), typeof(CollectionFinishSummary), typeof(MyProfileDto),
        typeof(PrivateStatsDto), typeof(CollectionDetailDto), typeof(CollectionValuePointDto),
        typeof(CollectionValuation), typeof(CollectionInsightDto), typeof(CollectionValueSeries),
        typeof(CollectionInsightPoint),
        typeof(DeckOwnershipDto),
    ];

    /// <summary>
    /// Deliberate exceptions, each with its reason. Keep this short: a new entry is a decision
    /// to publish something, and belongs in the feature doc as well.
    /// </summary>
    private static readonly HashSet<(Type, string)> Allowed =
    [
        // The deck's own strategy tags ("tokens", "aristocrats"), published with the deck on
        // the commander page — not the owner's per-card tags.
        (typeof(CommanderDeckDto), nameof(CommanderDeckDto.Tags)),
    ];

    /// <summary>
    /// Anonymous actions whose return type does not name a payload (<c>IActionResult</c>), each
    /// with its reason. Anything else untyped fails: the walk cannot see what it returns.
    /// </summary>
    private static readonly HashSet<string> UntypedAllowed =
    [
        "AuthController.Logout",   // no body
        "AuthController.Forgot",   // no body
        "AuthController.Reset",    // no body
        "AuthController.RevokeSeatToken", // no body: always 204, holding the token is the authority
        "UsersController.GetAvatar", // image bytes
        "CspReportsController.Report", // no body: always 204
    ];

    [Fact]
    public void Anonymous_responses_have_no_private_fields()
    {
        var actions = AnonymousActions().ToArray();
        var roots = actions.Where(a => a.Payload is not null).Select(a => a.Payload!).Distinct().ToArray();

        // Guard against a vacuous pass: the forum detail and its card row must be in the walk.
        Assert.Contains(typeof(ForumPostDetailDto), roots);
        var reachable = Reachable(roots);
        Assert.Contains(typeof(PublicDeckCardDto), reachable);

        var untyped = actions.Where(a => a.Payload is null && !UntypedAllowed.Contains(a.Name))
            .Select(a => $"{a.Name} is anonymous and returns an untyped result; type it so this rule can see it");
        var violations = roots.SelectMany(Violations).Concat(untyped).Distinct().ToArray();
        Assert.True(violations.Length == 0,
            "Anonymous responses can carry private data:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void Class_level_AllowAnonymous_wins_over_action_Authorize()
    {
        // ASP.NET Core serves an action anonymously when AllowAnonymous is anywhere on its
        // path, [Authorize] notwithstanding, so the walk must not treat [Authorize] as an exit.
        var names = AnonymousActions().Select(a => a.Name).ToArray();
        Assert.Contains("UsersController.GetAvatar", names);
        Assert.Contains("AuthController.Login", names); // a POST is walked too
    }

    [Fact]
    public void The_rule_catches_the_owner_card_row()
    {
        // The shape the forum detail used to return. If this stops being flagged, the rule
        // above has gone blind.
        var violations = Violations(typeof(CollectionCardDto)).ToArray();
        Assert.Contains(violations, v => v.Contains("CollectionCardDto.Notes", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("CollectionCardDto.PriceUsdAtAdd", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("CollectionFinishSummary", StringComparison.Ordinal));
    }

    [Fact]
    public void The_rule_catches_collection_value_however_it_is_wrapped()
    {
        // #118: what a collection is worth, today or on any past day, is money. A public DTO
        // that embedded the value series, or copied its field, would be flagged.
        var series = Violations(typeof(CollectionValuePointDto[])).ToArray();
        Assert.Contains(series, v => v.Contains("reaches owner type CollectionValuePointDto", StringComparison.Ordinal));
        Assert.Contains(series, v => v.Contains("CollectionValuePointDto.ValueUsd", StringComparison.Ordinal));
        Assert.Contains(Violations(typeof(CollectionPageData)), v => v.Contains("reaches owner type CollectionValuation", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every action, of any HTTP verb and including inherited ones, that MVC serves without a
    /// token: <c>[AllowAnonymous]</c> on the action or on its controller (the fallback policy
    /// requires a signed-in user for everything else). <c>[Authorize]</c> beside a class-level
    /// <c>[AllowAnonymous]</c> does not protect an action, so it is not treated as an exit.
    /// </summary>
    private static IEnumerable<(string Name, Type? Payload)> AnonymousActions()
    {
        var api = typeof(ForumController).Assembly;
        var controllers = api.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t));
        foreach (var controller in controllers)
        {
            var classAnonymous = controller.GetCustomAttribute<AllowAnonymousAttribute>(inherit: true) is not null;
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (action.DeclaringType?.Assembly != api || action.IsSpecialName
                    || action.GetCustomAttribute<NonActionAttribute>() is not null)
                    continue;
                if (!classAnonymous && action.GetCustomAttribute<AllowAnonymousAttribute>() is null)
                    continue;
                yield return ($"{controller.Name}.{action.Name}", Unwrap(action.ReturnType));
            }
        }
    }

    /// <summary>
    /// Peels Task, ActionResult and nullable wrappers down to the payload type; null when the
    /// return type names no payload.
    /// </summary>
    private static Type? Unwrap(Type type)
    {
        while (type.IsGenericType)
        {
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(Task<>) || definition == typeof(ValueTask<>)
                || definition == typeof(ActionResult<>) || definition == typeof(Nullable<>))
                type = type.GetGenericArguments()[0];
            else
                break;
        }
        return typeof(IActionResult).IsAssignableFrom(type) || type == typeof(Task) ? null : type;
    }

    private static IEnumerable<Type> Children(Type type)
    {
        if (type.IsArray)
            return [type.GetElementType()!];
        if (type.IsGenericType)
            return type.GetGenericArguments();
        if (!IsOurs(type))
            return [];
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.PropertyType);
    }

    private static bool IsOurs(Type type) =>
        type.Namespace?.StartsWith("MtgEngine", StringComparison.Ordinal) == true && !type.IsEnum;

    private static HashSet<Type> Reachable(IEnumerable<Type> roots)
    {
        var seen = new HashSet<Type>();
        var queue = new Queue<Type>(roots);
        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            if (!seen.Add(type))
                continue;
            foreach (var child in Children(type))
                queue.Enqueue(child);
        }
        return seen;
    }

    private static IEnumerable<string> Violations(Type root)
    {
        foreach (var type in Reachable([root]))
        {
            if (PrivateTypes.Contains(type))
                yield return $"{root.Name} reaches owner type {type.Name}";
            if (type.Namespace == "MtgEngine.Domain.Models")
                yield return $"{root.Name} reaches domain entity {type.Name}";
            if (!IsOurs(type) || type.IsArray || type.IsGenericType)
                continue;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (PrivatePropertyNames.Contains(property.Name) && !Allowed.Contains((type, property.Name)))
                    yield return $"{root.Name} -> {type.Name}.{property.Name}";
            }
        }
    }
}

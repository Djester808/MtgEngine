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
    };

    /// <summary>Owner-side types that must never be reachable from an anonymous response.</summary>
    private static readonly HashSet<Type> PrivateTypes =
    [
        typeof(CollectionCardDto), typeof(CollectionFinishSummary), typeof(MyProfileDto),
        typeof(PrivateStatsDto), typeof(CollectionDetailDto),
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

    [Fact]
    public void Anonymous_GET_responses_have_no_private_fields()
    {
        var roots = AnonymousGetResponseTypes().ToArray();

        // Guard against a vacuous pass: the forum detail and its card row must be in the walk.
        Assert.Contains(typeof(ForumPostDetailDto), roots);
        var reachable = Reachable(roots);
        Assert.Contains(typeof(PublicDeckCardDto), reachable);

        var violations = roots.SelectMany(Violations).Distinct().ToArray();
        Assert.True(violations.Length == 0,
            "Anonymous GET responses can carry private data:\n  " + string.Join("\n  ", violations));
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

    private static IEnumerable<Type> AnonymousGetResponseTypes()
    {
        var controllers = typeof(ForumController).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t));
        foreach (var controller in controllers)
        {
            var classAnonymous = controller.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (action.GetCustomAttribute<HttpGetAttribute>() is null)
                    continue;
                var anonymous = action.GetCustomAttribute<AllowAnonymousAttribute>() is not null
                    || (classAnonymous && action.GetCustomAttribute<AuthorizeAttribute>() is null);
                if (!anonymous)
                    continue;
                var type = Unwrap(action.ReturnType);
                if (type is not null)
                    yield return type;
            }
        }
    }

    /// <summary>Peels Task, ActionResult and nullable wrappers down to the payload type.</summary>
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

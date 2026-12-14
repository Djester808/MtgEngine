using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Dtos;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Every request model the API binds from a body or a query string bounds every string and
/// every list it carries (#67), read from the routed endpoints so a new action is covered the
/// day it is added.
/// </summary>
/// <remarks>
/// A string is bounded by <see cref="StringLengthAttribute"/>, <see cref="MaxLengthAttribute"/>,
/// <see cref="AllowedValuesAttribute"/>, <see cref="CardIdAttribute"/> or an anchored
/// <see cref="RegularExpressionAttribute"/> with no open-ended repeat. A list needs
/// <see cref="MaxLengthAttribute"/> for its count and, when it holds strings,
/// <see cref="EachStringLengthAttribute"/> or <see cref="CardIdAttribute"/> for each entry; a
/// list of objects is checked object by object. Attributes count on the property or on the
/// positional record's constructor parameter of the same name, which is where MVC reads them.
/// </remarks>
public sealed class RequestBoundsTests : IDisposable
{
    private readonly ApiFactory _api = new();

    public void Dispose() => _api.Dispose();

    [Fact]
    public void Every_body_and_query_model_bounds_every_string_and_list()
    {
        var actions = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Select(e => e.Metadata.GetMetadata<ControllerActionDescriptor>())
            .OfType<ControllerActionDescriptor>()
            .ToArray();
        Assert.NotEmpty(actions);

        var problems = new List<string>();
        foreach (var action in actions)
        {
            foreach (var parameter in action.Parameters.OfType<ControllerParameterDescriptor>())
            {
                var source = parameter.BindingInfo?.BindingSource;
                var fromBody = source == BindingSource.Body;
                var queryModel = source == BindingSource.Query && IsModel(parameter.ParameterType);
                if (!fromBody && !queryModel)
                    continue;
                var where = $"{action.ControllerName}.{action.ActionName}({parameter.Name})";
                var name = IsModel(parameter.ParameterType) ? "" : parameter.Name;
                problems.AddRange(Unbounded(parameter.ParameterType, [.. parameter.ParameterInfo.GetCustomAttributes()], name)
                    .Select(p => $"{where}: {p}"));
            }
        }

        var distinct = problems.Distinct().ToArray();
        Assert.True(distinct.Length == 0, "Unbounded request members:\n" + string.Join("\n", distinct));
    }

    [Fact]
    public void The_rule_names_each_unbounded_member_of_a_deliberately_unbounded_dto()
    {
        var problems = Unbounded(typeof(UnboundedRequest), []);

        Assert.Equal(
            [
                "Name",
                "Pattern",
                "Tags (count)",
                "Tags (entry length)",
                "Items (count)",
                "Items[].Text",
                "Names (entry length)",
                "Child.Text",
            ],
            problems);
    }

    [Fact]
    public void The_rule_accepts_every_kind_of_bound()
    {
        Assert.Empty(Unbounded(typeof(BoundedRequest), []));
    }

    [Fact]
    public void An_unbounded_top_level_list_parameter_is_reported()
    {
        Assert.Equal(["oracleIds (count)", "oracleIds (entry length)"], Unbounded(typeof(string[]), [], "oracleIds"));
        Assert.Empty(Unbounded(typeof(string[]), [new MaxLengthAttribute(100), new CardIdAttribute()], "oracleIds"));
    }

    // ---- the rule -------------------------------------------------------------------

    private static string[] Unbounded(Type type, Attribute[] attributes, string name = "") =>
        [.. Member(name, type, attributes, [])];

    private static IEnumerable<string> Member(string name, Type type, Attribute[] attributes, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
        {
            if (!attributes.Any(BoundsString))
                yield return name;
            yield break;
        }

        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            if (!attributes.OfType<MaxLengthAttribute>().Any())
                yield return $"{name} (count)";
            var element = ElementType(type);
            if (element == typeof(string))
            {
                if (!attributes.Any(a => a is EachStringLengthAttribute or CardIdAttribute))
                    yield return $"{name} (entry length)";
            }
            else if (element is not null && IsModel(element))
            {
                foreach (var problem in Model(element, $"{name}[]", seen))
                    yield return problem;
            }
            yield break;
        }

        if (IsModel(type))
        {
            foreach (var problem in Model(type, name, seen))
                yield return problem;
        }
    }

    private static IEnumerable<string> Model(Type type, string prefix, HashSet<Type> seen)
    {
        // Only the types on this path: a type used twice is checked at both places, a type
        // that contains itself is not walked forever.
        if (seen.Contains(type))
            yield break;
        seen = [.. seen, type];
        var parameters = type.GetConstructors().SelectMany(c => c.GetParameters()).ToArray();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.SetMethod is not { IsPublic: true } || property.IsDefined(typeof(JsonIgnoreAttribute)))
                continue;
            Attribute[] attributes =
            [
                .. property.GetCustomAttributes(),
                .. parameters.Where(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(p => p.GetCustomAttributes()),
            ];
            var name = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
            foreach (var problem in Member(name, property.PropertyType, attributes, seen))
                yield return problem;
        }
    }

    private static bool BoundsString(Attribute attribute) => attribute switch
    {
        StringLengthAttribute or MaxLengthAttribute or AllowedValuesAttribute or CardIdAttribute => true,
        RegularExpressionAttribute regex => regex.Pattern.StartsWith('^') && regex.Pattern.EndsWith('$')
            && regex.Pattern.IndexOfAny(['*', '+']) < 0 && !regex.Pattern.Contains(",}", StringComparison.Ordinal),
        _ => false,
    };

    private static Type? ElementType(Type type) =>
        type.IsArray
            ? type.GetElementType()
            : type.GetInterfaces().Append(type)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments()[0];

    /// <summary>A type bound member by member: a class or record of ours, not a framework type.</summary>
    private static bool IsModel(Type type) =>
        type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type)
        && type.Namespace?.StartsWith("System", StringComparison.Ordinal) != true
        && type.Namespace?.StartsWith("Microsoft", StringComparison.Ordinal) != true;

    // ---- fixtures for the rule itself -----------------------------------------------

    private sealed record UnboundedRequest(
        string Name,
        [RegularExpression("^.*$")] string Pattern,
        string[] Tags,
        NestedText[] Items,
        [StringLength(10)] string Ok,
        [MaxLength(2)] string[] Names,
        int Count,
        NestedText? Child);

    private sealed record NestedText(string Text);

    private sealed record BoundedRequest(
        [StringLength(10)] string A,
        [MaxLength(10)] string B,
        [AllowedValues("x", "y")] string C,
        [CardId] string D,
        [RegularExpression("^[0-9]{6}$")] string E,
        [MaxLength(5), EachStringLength(5)] string[] F,
        [MaxLength(5), CardId] string[] G,
        [MaxLength(5)] BoundedNested[] H,
        [MaxLength(5)] Guid[] I)
    {
        [StringLength(10)] public string? J { get; init; }

        [JsonIgnore] public string Ignored { get; set; } = string.Empty;
    }

    private sealed record BoundedNested([StringLength(4)] string Text);
}

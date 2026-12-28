using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MtgEngine.Api.Services;
using MtgEngine.Domain.ValueObjects;
using NetArchTest.Rules;

namespace MtgEngine.Api.Tests;

/// <summary>
/// Executable layering rules. These encode the invariants documented in the repo
/// CLAUDE.md so a drift fails the build instead of a review. If one of these fails,
/// the design regressed — fix the code, not the test.
/// </summary>
public class ArchitectureTests
{
    private static readonly Assembly Domain = typeof(ManaCost).Assembly;
    private static readonly Assembly Api = typeof(AiExceptionHandler).Assembly;

    [Fact]
    public void Api_does_not_depend_on_a_game_executor()
    {
        Assert.DoesNotContain(Api.GetReferencedAssemblies(), a => a.Name is "MtgEngine.Rules" or "MtgEngine.Cards");
        Assert.DoesNotContain(Domain.GetTypes(), t => t.Name is "GameTableLobby" or "PersistedGame"
            or "PersistedGameEvent" or "PersistedGameLobby" or "GameReport");
        Assert.DoesNotContain(Api.GetTypes(), t => t.Name is "GameSessionService" or "GameHub"
            or "GamesController" or "GameLobbiesController" or "CardsImplementationController");
    }

    private static void AssertPasses(TestResult result)
    {
        Assert.True(
            result.IsSuccessful,
            "Offending types:\n  " + string.Join("\n  ", result.FailingTypeNames ?? []));
    }

    // ---- The domain is the leaf: nothing infrastructural leaks into it ----

    [Fact]
    public void Domain_does_not_depend_on_the_Api()
    {
        AssertPasses(Types.InAssembly(Domain)
            .ShouldNot().HaveDependencyOn("MtgEngine.Api")
            .GetResult());
    }

    [Fact]
    public void Domain_does_not_depend_on_EntityFrameworkCore()
    {
        AssertPasses(Types.InAssembly(Domain)
            .ShouldNot().HaveDependencyOn("Microsoft.EntityFrameworkCore")
            .GetResult());
    }

    [Fact]
    public void Domain_does_not_depend_on_AspNetCore()
    {
        AssertPasses(Types.InAssembly(Domain)
            .ShouldNot().HaveDependencyOn("Microsoft.AspNetCore")
            .GetResult());
    }

    // ---- Layering inside the Api: services sit below controllers ----

    [Fact]
    public void Services_do_not_depend_on_Controllers()
    {
        AssertPasses(Types.InAssembly(Api)
            .That().ResideInNamespace("MtgEngine.Api.Services")
            .ShouldNot().HaveDependencyOn("MtgEngine.Api.Controllers")
            .GetResult());
    }

    // ---- The EF context is service-layer infrastructure ----

    [Fact]
    public void Data_does_not_depend_on_Services()
    {
        const string data = "MtgEngine.Api.Data";
        const string services = "MtgEngine.Api.Services";
        AssertPasses(Types.InAssembly(Api)
            .That().ResideInNamespace(data)
            .ShouldNot().HaveDependencyOn(services)
            .GetResult());

        // The async save hook's calls live on a generated nested type with an empty namespace.
        using var module = ModuleDefinition.ReadModule(Api.Location);
        var calls = module.Types.Where(t => t.Namespace == data || t.Namespace.StartsWith(data + ".", StringComparison.Ordinal))
            .SelectMany(WithNested).SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions).Select(i => i.Operand).OfType<MethodReference>().ToArray();
        Assert.Contains(calls, c => c.Name == "SaveChangesAsync");
        Assert.DoesNotContain(calls, c => c.DeclaringType.FullName.StartsWith(services + ".", StringComparison.Ordinal));
    }

    // PreferencesController was the last one to query it (#66); its reads and writes are
    // PreferencesService now.
    [Fact]
    public void Controllers_do_not_depend_on_the_DbContext()
    {
        AssertPasses(Types.InAssembly(Api)
            .That().ResideInNamespace("MtgEngine.Api.Controllers")
            .ShouldNot().HaveDependencyOn("MtgEngine.Api.Data")
            .GetResult());
    }

    [Fact]
    public void Mapping_does_not_depend_on_the_DbContext()
    {
        AssertPasses(Types.InAssembly(Api)
            .That().ResideInNamespace("MtgEngine.Api.Mapping")
            .ShouldNot().HaveDependencyOn("MtgEngine.Api.Data")
            .GetResult());
    }

    // ---- Errors: services throw, AiExceptionHandler formats; controllers do neither ----

    [Fact]
    public void Controllers_have_no_catch()
    {
        var catches = CatchSites(Api, "MtgEngine.Api.Controllers");

        Assert.True(catches.Length == 0, "A catch in a controller; throw a typed exception and map it in AiExceptionHandler:\n  "
            + string.Join("\n  ", catches));
    }

    [Fact]
    public void The_catch_rule_names_each_written_catch_and_none_the_compiler_wrote()
    {
        var catches = CatchSites(typeof(ArchitectureTests).Assembly, "MtgEngine.Api.Tests.ArchitectureFixtures.Catches");

        Assert.Equal(
            ["AsyncCatch", "AsyncEmptyBareCatch", "FilteredCatch", "LambdaCatch", "SyncCatch"],
            catches.Select(c => c.Split(' ')[0]).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Every catch block a developer wrote in the types of <paramref name="ns"/>, nested types
    /// included, as <c>Type (File.cs:line)</c>.
    /// </summary>
    /// <remarks>
    /// Read from the compiled IL, so a catch inside a lambda, a local function or an async
    /// method counts as much as one in a plain method. The compiler writes catches of its own:
    /// every async method's state machine has one that hands the exception to the task, and an
    /// <c>await using</c> or an <c>await</c> in a <c>finally</c> has one that holds the exception
    /// until the awaited cleanup is done. Neither is in the source, so the PDB maps none of
    /// their instructions to a line; a catch the developer wrote always maps the
    /// <c>catch</c> keyword, even when its block is empty.
    /// </remarks>
    private static string[] CatchSites(Assembly assembly, string ns)
    {
        using var module = ModuleDefinition.ReadModule(assembly.Location, new ReaderParameters { ReadSymbols = true });
        var sites = new List<string>();
        foreach (var type in module.Types.Where(t => t.Namespace == ns))
        {
            foreach (var method in WithNested(type).SelectMany(t => t.Methods).Where(m => m.HasBody))
            {
                foreach (var handler in method.Body.ExceptionHandlers
                    .Where(h => h.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter))
                {
                    var start = (handler.FilterStart ?? handler.HandlerStart).Offset;
                    var end = handler.HandlerEnd?.Offset ?? int.MaxValue;
                    var line = method.DebugInformation.SequencePoints
                        .FirstOrDefault(p => !p.IsHidden && p.Offset >= start && p.Offset < end);
                    if (line is not null)
                        sites.Add($"{type.Name} ({Path.GetFileName(line.Document.Url)}:{line.StartLine})");
                }
            }
        }
        return [.. sites];
    }

    private static IEnumerable<TypeDefinition> WithNested(TypeDefinition type) =>
        type.NestedTypes.SelectMany(WithNested).Prepend(type);

    // ---- Cancellation: a service that cannot take a token cannot forward one ----

    // A method without a token is a request the caller cannot cancel past that point.
    [Fact]
    public void Async_service_methods_take_a_CancellationToken() =>
        Assert.Empty(MissingCancellationToken(Api, "MtgEngine.Api.Services"));

    // An action without a token cannot pass the client's disconnect on to the service.
    [Fact]
    public void Async_controller_actions_take_a_CancellationToken() =>
        Assert.Empty(ActionsWithoutToken(Api, "MtgEngine.Api.Controllers"));

    [Fact]
    public void The_action_rule_names_each_async_action_without_a_token()
    {
        Assert.Equal(
            ["MixedActions.Drops", "MixedActions.DropsValue", "MixedActions.InheritedAsync"],
            ActionsWithoutToken(typeof(ArchitectureTests).Assembly, "MtgEngine.Api.Tests.ArchitectureFixtures.Actions"));
    }

    /// <summary>
    /// The async actions of the concrete controllers in <paramref name="ns"/> that take no
    /// <see cref="CancellationToken"/>, as <c>Controller.Action</c>, sorted. Inherited actions
    /// count against the controller that serves them; <c>[NonAction]</c> and static methods are not actions.
    /// </summary>
    private static string[] ActionsWithoutToken(Assembly assembly, string ns) =>
        [.. assembly.GetTypes()
            .Where(t => t.Namespace == ns && !t.IsAbstract && t.IsSubclassOf(typeof(Microsoft.AspNetCore.Mvc.ControllerBase)))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.DeclaringType!.IsSubclassOf(typeof(Microsoft.AspNetCore.Mvc.ControllerBase))
                    && !m.IsDefined(typeof(Microsoft.AspNetCore.Mvc.NonActionAttribute))
                    && IsAsync(m.ReturnType)
                    && !m.GetParameters().Any(p => p.ParameterType == typeof(CancellationToken)))
                .Select(m => $"{t.Name}.{m.Name}"))
            .Distinct()
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void The_token_rule_names_each_async_method_without_a_token()
    {
        Assert.Equal(
            ["ConcreteService.IdentifyAsync", "ConcreteService.WarmAsync", "IDropsTokens.CountAsync",
                "IDropsTokens.SaveAsync", "IDropsTokens.StreamAsync", "INestedDropsTokens.LoadAsync"],
            MissingCancellationToken(typeof(ArchitectureTests).Assembly, "MtgEngine.Api.Tests.ArchitectureFixtures.Tokens"));
    }

    /// <summary>
    /// The public asynchronous methods in <paramref name="ns"/> and the namespaces under it
    /// that take no <see cref="CancellationToken"/>, as <c>Type.Method</c>, sorted.
    /// </summary>
    /// <remarks>
    /// Interfaces and classes both count, so a service registered without an interface
    /// cannot slip past. A class method that implements an interface method is skipped:
    /// the interface already answers for it, and a framework interface (such as
    /// <see cref="IAsyncDisposable"/>) is not ours to change.
    /// </remarks>
    private static string[] MissingCancellationToken(Assembly assembly, string ns) =>
        [.. assembly.GetTypes()
            .Where(t => (t.IsInterface || (t.IsClass && !t.IsSubclassOf(typeof(Delegate))))
                && (t.Namespace == ns || t.Namespace?.StartsWith(ns + ".", StringComparison.Ordinal) == true)
                && !t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute)))
            .SelectMany(t => PublicMethods(t).Select(m => (Type: t, Method: m)))
            .Where(x => IsAsync(x.Method.ReturnType)
                && !x.Method.GetParameters().Any(p => p.ParameterType == typeof(CancellationToken)))
            .Select(x => $"{x.Type.Name}.{x.Method.Name}")
            .Distinct()
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// The public methods a type declares itself, less those that implement an interface.
    /// </summary>
    private static IEnumerable<MethodInfo> PublicMethods(Type type)
    {
        var declared = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        if (type.IsInterface)
            return declared;
        var implemented = type.GetInterfaces()
            .SelectMany(i => type.GetInterfaceMap(i).TargetMethods)
            .ToHashSet();
        return declared.Where(m => !implemented.Contains(m));
    }

    private static bool IsAsync(Type type) =>
        type == typeof(Task) || type == typeof(ValueTask)
        || (type.IsGenericType && type.GetGenericTypeDefinition() is var open
            && (open == typeof(Task<>) || open == typeof(ValueTask<>) || open == typeof(IAsyncEnumerable<>)));
}

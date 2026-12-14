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

    // The service methods that predate the rule. Each is a request the caller cannot cancel
    // past this point: thread a token through and delete its line. A new method may not join.
    private static readonly string[] TokenlessServiceMethods =
    [
        "ICollectionReader.GetCollectionAsync",
        "ICollectionService.AddCardToCollectionAsync",
        "ICollectionService.CreateCollectionAsync",
        "ICollectionService.CreateDeckAsync",
        "ICollectionService.DeleteCollectionAsync",
        "ICollectionService.DeleteDeckAsync",
        "ICollectionService.GetDeckAsync",
        "ICollectionService.GetUserCollectionsAsync",
        "ICollectionService.GetUserDecksAsync",
        "ICollectionService.RemoveCardByOracleAsync",
        "ICollectionService.RemoveCardFromCollectionAsync",
        "ICollectionService.UpdateCollectionAsync",
        "ICollectionService.UpdateCollectionCardAsync",
        "ICollectionService.UpdateDeckAsync",
        "ICommanderStatsService.GetCommanderCardsAsync",
        "ICommanderStatsService.GetCommanderDecksAsync",
        "ICommanderStatsService.GetCommanderHistoryAsync",
        "ICommanderStatsService.GetCommanderProfileAsync",
        "ICommanderStatsService.GetSimilarCommandersAsync",
        "ICommanderStatsService.GetTopCommandersAsync",
        "IForumService.AddCommentAsync",
        "IForumService.DeleteCommentAsync",
        "IForumService.DeletePostAsync",
        "IForumService.PublishDeckAsync",
        "IForumService.UpdateCommentAsync",
    ];

    [Fact]
    public void Async_service_methods_take_a_CancellationToken()
    {
        var missing = MissingCancellationToken(Api, "MtgEngine.Api.Services");

        var added = missing.Except(TokenlessServiceMethods).ToArray();
        var fixedSince = TokenlessServiceMethods.Except(missing).ToArray();
        Assert.True(added.Length == 0 && fixedSince.Length == 0,
            "Async service methods without a CancellationToken; add one:\n  " + string.Join("\n  ", added)
            + "\nNow take a token; delete them from TokenlessServiceMethods:\n  " + string.Join("\n  ", fixedSince));
    }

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

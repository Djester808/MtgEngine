// Deliberate violations of the rules in ArchitectureTests. Each rule runs over these
// namespaces as well as over the API, so a rule that stops seeing what it guards against
// fails instead of passing quietly. Nothing outside ArchitectureTests may use them.

using System.Globalization;

namespace MtgEngine.Api.Tests.ArchitectureFixtures.Catches
{
    internal static class SyncCatch
    {
        public static int Run(string text)
        {
            try
            {
                return int.Parse(text, CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
                return -1;
            }
        }
    }

    internal static class AsyncCatch
    {
        public static async Task<int> RunAsync(Func<Task<int>> work)
        {
            try
            {
                return await work();
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }

    internal static class AsyncEmptyBareCatch
    {
        public static async Task RunAsync(Func<Task> work)
        {
            try
            {
                await work();
            }
            catch
            {
            }
        }
    }

    internal static class FilteredCatch
    {
        public static int Run(Func<int> work)
        {
            try
            {
                return work();
            }
            catch (InvalidOperationException e) when (e.Message.Length > 0)
            {
                return -1;
            }
        }
    }

    internal static class LambdaCatch
    {
        public static Func<string, int> Parser() => text =>
        {
            try
            {
                return int.Parse(text, CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
                return -1;
            }
        };
    }

    // ---- What the compiler writes a catch for, that no developer did ----

    internal static class AsyncWithoutCatch
    {
        public static async Task<int> RunAsync(Func<Task<int>> work) => await work() + 1;
    }

    internal static class AwaitUsingWithoutCatch
    {
        public static async Task<long> RunAsync(Func<Stream> open)
        {
            await using var stream = open();
            await stream.FlushAsync();
            return stream.Length;
        }
    }

    internal static class TryFinallyWithoutCatch
    {
        public static async Task RunAsync(Func<Task> work, Action after)
        {
            try
            {
                await work();
            }
            finally
            {
                after();
            }
        }
    }
}

namespace MtgEngine.Api.Tests.ArchitectureFixtures.Tokens
{
    internal interface IForwardsTokens
    {
        Task SaveAsync(int id, CancellationToken ct);
        Task<int> CountAsync(CancellationToken ct = default);
        int Count();
    }

    internal interface IDropsTokens
    {
        Task SaveAsync(int id);
        ValueTask<int> CountAsync();
        IAsyncEnumerable<int> StreamAsync();
        Task ForwardsAsync(CancellationToken ct);
    }

    // Its tokenless methods are IDropsTokens' to answer for, so they are not named twice.
    internal sealed class ImplementsDropsTokens : IDropsTokens, IAsyncDisposable
    {
        public Task SaveAsync(int id) => Task.CompletedTask;
        public ValueTask<int> CountAsync() => ValueTask.FromResult(0);
        public IAsyncEnumerable<int> StreamAsync() => AsyncEnumerable.Empty<int>();
        public Task ForwardsAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // A delegate's Invoke is the caller's signature, not a service method.
    internal delegate Task Emit(string line);

    // A service registered without an interface, as CardVisionService was.
    internal sealed class ConcreteService
    {
        public Task<int> IdentifyAsync(string image) => Task.FromResult(image.Length);
        public static Task WarmAsync() => Task.CompletedTask;
        public Task<int> ForwardsAsync(string image, CancellationToken ct) => Task.FromResult(image.Length);
        public int Count() => 0;
        private Task HiddenAsync() => Task.CompletedTask;
        internal Task InternalAsync() => HiddenAsync();
    }
}

namespace MtgEngine.Api.Tests.ArchitectureFixtures.Tokens.Nested
{
    internal interface INestedDropsTokens
    {
        Task LoadAsync();
    }
}

// Internal, so MVC never discovers these as real endpoints.
namespace MtgEngine.Api.Tests.ArchitectureFixtures.Actions
{
    using Microsoft.AspNetCore.Mvc;

    internal abstract class BaseActions : ControllerBase
    {
        public Task<IActionResult> InheritedAsync() => Task.FromResult<IActionResult>(Ok());
    }

    internal sealed class MixedActions : BaseActions
    {
        public async Task<IActionResult> Drops(int id) { await Task.Yield(); return Ok(id); }
        public ValueTask<int> DropsValue() => ValueTask.FromResult(0);
        public Task<IActionResult> Takes(int id, CancellationToken ct) => Task.FromResult<IActionResult>(Ok(id));
        public IActionResult Sync() => Ok();
        [NonAction]
        public Task NotAnAction() => Task.CompletedTask;
        public static Task StaticHelper() => Task.CompletedTask;
    }

    // Not a controller: the rule is about actions, not every class in the namespace.
    internal sealed class Helper
    {
        public Task RunAsync() => Task.CompletedTask;
    }
}

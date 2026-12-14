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
}

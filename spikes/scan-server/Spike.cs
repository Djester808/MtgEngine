using System.Diagnostics;

namespace ScanServerSpike;

/// <summary>
/// dotnet run -c Release -- &lt;batch|single|rules|catalogue|vision&gt; &lt;work folder&gt;
/// The work folder holds generated card data and throw-away databases; it is never the repository.
/// </summary>
public static class Spike
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("usage: <batch|single|rules|catalogue|vision> <work folder>");
            return 2;
        }
        var work = Directory.CreateDirectory(args[1]).FullName;
        switch (args[0])
        {
            case "batch":
                await BatchMeasure.RunAsync(work);
                break;
            case "single":
                await SingleMeasure.RunAsync(work);
                break;
            case "rules":
                return await BatchRules.RunAsync(work);
            case "catalogue":
                await CatalogueMeasure.RunAsync(work);
                break;
            case "vision":
                VisionCost.Run();
                break;
            default:
                return 2;
        }
        return 0;
    }

    public static async Task<double> MsAsync(Func<Task> work)
    {
        var sw = Stopwatch.StartNew();
        await work();
        return sw.Elapsed.TotalMilliseconds;
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    public static double Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Min(sorted.Length - 1, Math.Floor(sorted.Length * p))];
    }
}

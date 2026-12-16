using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Build.Locator;
using SolutionSearch.Models;

namespace SolutionSearch;

internal static class Program
{
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                SolutionSearch <solution.sln|solution.slnx> [--configuration Release] [--platform NAME] [--workers N]
                    [--runs N] [--text literal]... [--regex pattern]... [--ignore-case]
                    [--allow-partial] [--ram] [--json new-report.json]

                Evaluate C# Compile items from a trusted solution. No build of the target solution.
                Add --ram to compare file and in-memory searches with and without the index.
                Use a stable working tree. Omit queries for a built-in mix. Matches are per line.
                """);
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            var options = Options.Parse(args);
            var discovery = VisualStudioInstanceQueryOptions.Default;
            discovery.WorkingDirectory = Path.GetDirectoryName(options.SolutionPath)!;
            var instance = MSBuildLocator.QueryVisualStudioInstances(discovery)
                .First(sdk => sdk.DiscoveryType == DiscoveryType.DotNetSdk);
            MSBuildLocator.RegisterInstance(instance);
            Run(options, Path.GetFileName(instance.MSBuildPath));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetBaseException().Message);
            return 1;
        }
    }

    private static void PrintLoad(SolutionSources sources, double loadMs)
    {
        bool partial = sources.FailedProjects > 0 || sources.MissingFiles > 0;
        Console.WriteLine(
            $"Load {loadMs:F1} ms, platform {sources.SolutionPlatform}, C# projects {sources.Projects}, other projects {sources.OtherProjects}, " +
            $"evaluations {sources.Evaluations}, Compile items {sources.CompileItems}, unique files {sources.Paths.Length}, " +
            $"{sources.Bytes / 1048576d:F2} MiB");
        if (partial)
        {
            Console.Error.WriteLine($"PARTIAL: failed projects {sources.FailedProjects}, missing files {sources.MissingFiles}.");
        }
    }

    private static void Run(Options options, string sdk)
    {
        Console.WriteLine($"SDK {sdk}, {RuntimeInformation.RuntimeIdentifier}, {options.Workers} workers, {options.Runs} runs");
        Console.WriteLine($"Evaluating {options.Configuration}...");
        var start = Stopwatch.GetTimestamp();
        var sources = SolutionSources.Load(options);
        double loadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        PrintLoad(sources, loadMs);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Workers };
        var queries = SearchQuery.Create(options, sources.Paths);
        Console.WriteLine(options.Ram ? "Benchmarking file index, cache and in-memory index..." : "Building index...");
        var inputs = new BenchmarkInputs(sources, options, parallel);
        PrintInputs(inputs, sources.Bytes);
        var results = MeasureQueries(sources, inputs, parallel, queries, options.Runs);
        sources.CheckSnapshot();
        WriteReport(options, sdk, sources, loadMs, inputs, results);
        Console.WriteLine("All comparisons passed. Source sizes and timestamps unchanged.");
    }

    private static void PrintInputs(BenchmarkInputs inputs, long bytes)
    {
        var index = inputs.Index;
        Console.WriteLine(
            $"File index {inputs.BuildMs:F1} ms, {bytes / 1048576d * 1000 / inputs.BuildMs:F2} MiB/s, " +
            $"postings {index.Postings}, payload {index.PayloadBytes / 1048576d:F2} MiB, " +
            $"managed delta ~{inputs.ManagedDeltaBytes / 1048576d:F2} MiB, Unicode fallback files {index.UnicodeFallbackFiles}");
        if (inputs.Ram is { } ram)
        {
            Console.WriteLine(
                $"RAM cache {ram.CacheLoadMs:F1} ms + index {ram.IndexBuildMs:F1} ms = {ram.ReadyMs:F1} ms, " +
                $"combined payload {ram.PayloadBytes / 1048576d:F2} MiB, managed delta ~{ram.ManagedDeltaBytes / 1048576d:F2} MiB");
        }
    }

    private static void WriteReport(
        Options options,
        string sdk,
        SolutionSources sources,
        double loadMs,
        BenchmarkInputs inputs,
        List<QueryResult> results)
    {
        var index = inputs.Index;
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"Peak working set {process.PeakWorkingSet64 / 1048576d:F2} MiB (whole process)");
        var report = new
        {
            FormatVersion = 2,
            Sdk = sdk,
            Configuration = options.Configuration is "Release" or "Debug" ? options.Configuration : "Custom",
            SolutionPlatform = sources.SolutionPlatform is "Any CPU" or "AnyCPU" or "x86" or "x64" or "ARM64"
                ? sources.SolutionPlatform
                : "Custom",
            Runtime = RuntimeInformation.FrameworkDescription,
            Platform = RuntimeInformation.RuntimeIdentifier,
            Environment.ProcessorCount,
            options.Workers,
            options.Runs,
            options.IgnoreCase,
            Partial = sources.FailedProjects > 0 || sources.MissingFiles > 0,
            sources.Projects,
            sources.OtherProjects,
            sources.FailedProjects,
            sources.Evaluations,
            sources.CompileItems,
            sources.MissingFiles,
            UniqueFiles = sources.Paths.Length,
            sources.Bytes,
            LoadMs = loadMs,
            inputs.BuildMs,
            BuildMiBPerSecond = sources.Bytes / 1048576d * 1000 / inputs.BuildMs,
            index.Postings,
            index.OccupiedBuckets,
            index.PayloadBytes,
            index.UnicodeFallbackFiles,
            inputs.AllocatedBytes,
            inputs.ManagedDeltaBytes,
            inputs.Ram,
            PeakWorkingSetBytes = process.PeakWorkingSet64,
            Queries = results
        };

        if (options.ReportPath is { } path)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, report, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush();
            Console.WriteLine("Aggregate JSON report written.");
        }
    }

    private static List<QueryResult> MeasureQueries(
        SolutionSources sources,
        BenchmarkInputs inputs,
        ParallelOptions parallel,
        SearchQuery[] queries,
        int runs)
    {
        var benchmark = new QueryBenchmark(sources.Paths, inputs, parallel);
        var results = new List<QueryResult>();
        foreach (var query in queries)
        {
            Console.Write($"{query.Label} ({query.Mode}) ");
            var result = benchmark.Run(query, runs);
            results.Add(result);
            Console.Write(
                $"files={result.Candidates}/{sources.Paths.Length} lines={result.MatchingLines} " +
                $"names={result.MatchingFileNames} in {result.FileNamesP50Ms:F3} ms " +
                $"scan p50/p95={result.ScanP50Ms:F3}/{result.ScanP95Ms:F3} ms ");
            if (result.IndexP50Ms is not null)
            {
                Console.Write(
                    $"index p50/p95={result.IndexP50Ms:F3}/{result.IndexP95Ms:F3} ms " +
                    $"select={result.SelectP50Ms:F3} ms file speedup={result.Speedup:F2}x " +
                    $"break-even={result.BreakEvenQueries?.ToString() ?? "none"} ");
            }
            else
            {
                Console.Write("full scan (no safe selective key) ");
            }

            if (result.RamScanP50Ms is not null)
            {
                Console.Write($"RAM scan p50/p95={result.RamScanP50Ms:F3}/{result.RamScanP95Ms:F3} ms ");
            }

            if (result.RamIndexP50Ms is not null)
            {
                Console.Write($"RAM index p50/p95={result.RamIndexP50Ms:F3}/{result.RamIndexP95Ms:F3} ms");
            }

            Console.WriteLine();
        }

        return results;
    }
}

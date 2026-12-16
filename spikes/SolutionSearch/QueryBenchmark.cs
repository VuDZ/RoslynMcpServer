using System.Diagnostics;
using SolutionSearch.Models;

namespace SolutionSearch;

internal sealed class QueryBenchmark(string[] paths, BenchmarkInputs inputs, ParallelOptions parallel)
{
    internal QueryResult Run(SearchQuery query, int runs)
    {
        var expected = Search(query, inputs.Files, null);
        int[]? candidates = inputs.Index.Candidates(query.Required);
        var scan = new Samples(inputs.Files, runs, useIndex: false);
        var index = candidates is null ? null : new Samples(inputs.Files, runs, useIndex: true);
        var ramScan = inputs.Memory is null ? null : new Samples(inputs.Memory, runs, useIndex: false);
        var ramIndex = candidates is null || inputs.Memory is null ? null : new Samples(inputs.Memory, runs, useIndex: true);
        var modes = new[] { scan, index, ramScan, ramIndex }.OfType<Samples>().ToArray();
        foreach (var mode in modes.Skip(1))
        {
            Verify(expected, Search(query, mode.Source, mode.UseIndex ? candidates : null), query.Label);
        }

        int matchingNames = _names.Count(query.IsMatch);
        double namesMs = MeasureRounds(query, expected, modes, matchingNames, runs);
        double scanMs = Median(scan.Times);
        double? indexMs = index is null ? null : Median(index.Times);
        return new QueryResult(
            query.Label,
            query.Mode,
            candidates is null ? "full-scan" : "trigrams",
            candidates?.Length ?? paths.Length,
            expected.Values.Sum(lines => (long)lines.Count),
            matchingNames,
            namesMs,
            scanMs,
            P95(scan.Times),
            index is null ? null : Median(index.Selections),
            indexMs,
            index is null ? null : P95(index.Times),
            indexMs > 0 ? scanMs / indexMs : null,
            indexMs < scanMs ? Math.Ceiling(inputs.BuildMs / (scanMs - indexMs.Value)) : null,
            ramScan is null ? null : Median(ramScan.Times),
            ramScan is null ? null : P95(ramScan.Times),
            ramIndex is null ? null : Median(ramIndex.Selections),
            ramIndex is null ? null : Median(ramIndex.Times),
            ramIndex is null ? null : P95(ramIndex.Times));
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
    }

    private static double P95(double[] sorted) => sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];

    private static void Verify(Dictionary<int, List<int>> expected, Dictionary<int, List<int>> actual, string label)
    {
        if (actual.Count != expected.Count || expected.Any(pair =>
                !actual.TryGetValue(pair.Key, out var lines) || !pair.Value.SequenceEqual(lines)))
        {
            throw new InvalidOperationException($"Mismatch in {label}. Check for concurrent edits or a filter bug.");
        }
    }

    private double MeasureRounds(
        SearchQuery query,
        Dictionary<int, List<int>> expected,
        Samples[] modes,
        int matchingNames,
        int runs)
    {
        var names = new double[runs];
        for (var i = 0; i < runs; i++)
        {
            var start = Stopwatch.GetTimestamp();
            int found = _names.Count(query.IsMatch);
            names[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (found != matchingNames)
            {
                throw new InvalidOperationException("Inconsistent filename results.");
            }

            // Rotate the starting mode to distribute warm-cache and GC effects across the runs.
            for (var j = 0; j < modes.Length; j++)
            {
                Measure(query, expected, modes[(i + j) % modes.Length], i);
            }
        }

        return Median(names);
    }

    private void Measure(SearchQuery query, Dictionary<int, List<int>> expected, Samples mode, int run)
    {
        var start = Stopwatch.GetTimestamp();
        int[]? ids = null;
        if (mode.UseIndex)
        {
            ids = inputs.Index.Candidates(query.Required);
            mode.Selections[run] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        var actual = Search(query, mode.Source, ids);
        mode.Times[run] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Verify(expected, actual, query.Label);
    }

    private Dictionary<int, List<int>> Search(SearchQuery query, SourceContent source, int[]? ids)
    {
        var results = new List<int>?[ids?.Length ?? paths.Length];
        Parallel.For(0, results.Length, parallel, i =>
        {
            int id = ids?[i] ?? i;
            var number = 0;
            List<int>? lines = null;
            using var reader = source.Open(id);
            while (reader.ReadLine() is { } line)
            {
                number++;
                if (query.IsMatch(line))
                {
                    (lines ??= []).Add(number);
                }
            }

            results[i] = lines;
        });

        var matches = new Dictionary<int, List<int>>();
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] is { } lines)
            {
                matches.Add(ids?[i] ?? i, lines);
            }
        }

        return matches;
    }

    private sealed class Samples(SourceContent source, int runs, bool useIndex)
    {
        internal SourceContent Source { get; } = source;
        internal bool UseIndex { get; } = useIndex;
        internal double[] Times { get; } = new double[runs];
        internal double[] Selections { get; } = new double[runs];
    }

    private readonly string[] _names = paths.Select(path => Path.GetFileName(path)).ToArray();
}

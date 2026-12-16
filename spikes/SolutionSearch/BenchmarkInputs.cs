using System.Diagnostics;
using SolutionSearch.Models;

namespace SolutionSearch;

internal sealed class BenchmarkInputs
{
    internal SourceContent Files { get; }
    internal SourceContent? Memory { get; }
    internal TrigramIndex Index { get; }
    internal double BuildMs { get; }
    internal long AllocatedBytes { get; }
    internal long ManagedDeltaBytes { get; }
    internal RamMetrics? Ram { get; }

    internal BenchmarkInputs(SolutionSources sources, Options options, ParallelOptions parallel)
    {
        Files = new SourceContent(sources.Paths);
        var diskIndex = BuildFileIndex(Files, options, parallel, out var fileStats);
        BuildMs = fileStats.ElapsedMs;
        AllocatedBytes = fileStats.AllocatedBytes;
        ManagedDeltaBytes = fileStats.ManagedDeltaBytes;
        if (diskIndex is not null)
        {
            Index = diskIndex;
            return;
        }

        // Release the file build before measuring the resident bytes of cache + one index.
        Memory = Measure(() => SourceContent.Cache(sources.Paths, parallel), out var cacheStats);
        long cacheBytes = Memory.CachedBytes;
        if (cacheBytes != sources.Bytes)
        {
            throw new IOException("Cached byte count changed. Discard these results and rerun.");
        }

        Index = Measure(() => new TrigramIndex(Memory, options.IgnoreCase, parallel), out var indexStats);
        Ram = new RamMetrics(
            cacheBytes,
            cacheStats.ElapsedMs,
            cacheStats.AllocatedBytes,
            cacheStats.ManagedDeltaBytes,
            indexStats.ElapsedMs,
            indexStats.AllocatedBytes,
            indexStats.ManagedDeltaBytes,
            cacheBytes + Index.PayloadBytes);
    }

    private static TrigramIndex? BuildFileIndex(
        SourceContent files,
        Options options,
        ParallelOptions parallel,
        out Measurement stats)
    {
        var index = Measure(() => new TrigramIndex(files, options.IgnoreCase, parallel), out stats);
        // In the four-way comparison both indexed searches use the same index built from cached bytes.
        return options.Ram ? null : index;
    }

    private static T Measure<T>(Func<T> build, out Measurement stats)
    {
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        T value = build();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        long retainedBytes = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        stats = new Measurement(elapsed, allocatedBytes, retainedBytes);
        return value;
    }

    private readonly record struct Measurement(double ElapsedMs, long AllocatedBytes, long ManagedDeltaBytes);
}

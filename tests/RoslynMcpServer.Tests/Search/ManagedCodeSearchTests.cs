using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Services;
using RoslynMcpServer.Services.Models;
using Xunit;

namespace RoslynMcpServer.Tests.Search;

public sealed class ManagedCodeSearchTests
{
    [Theory]
    [InlineData(".cs", 3)]
    [InlineData(".absent", 0)]
    public async Task Each_included_directory_is_enumerated_once_even_without_eligible_files(string extension, int expected)
    {
        var visits = new ConcurrentDictionary<string, int>();
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            visits.AddOrUpdate(directory, 1, static (_, count) => count + 1);
            return directory switch
            {
                "root" => [Child("nested"), FileEntry("root.cs"), Child("skip"), FileEntry("root.log")],
                "nested" => [FileEntry("nested.cs")],
                "second" => [FileEntry("second.cs"), FileEntry("second.md")],
                _ => throw new InvalidOperationException($"Unexpected directory {directory}.")
            };
        }

        var session = new CodeSearchSession(
            ["root", "second"],
            new HashSet<string> { "skip" },
            (false, [extension]),
            0,
            TimeProvider.System);
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            10,
            _ => true,
            Enumerate,
            static _ => new StringReader("found"));

        await scan.ScanAsync(CancellationToken.None);

        Assert.Equal(3, scan.DirectoriesVisited);
        Assert.Equal(3, visits.Count);
        Assert.All(visits.Values, count => Assert.Equal(1, count));
        Assert.Equal(5, scan.FilesEnumerated);
        Assert.Equal(expected, scan.FilesScanned);
        Assert.Equal(expected, scan.Matches.Count);
    }

    [Fact]
    public async Task Root_only_exclusions_prune_each_root_without_enumerating_the_skipped_trees()
    {
        var session = new CodeSearchSession(["first", "second"], new HashSet<string>(), (true, []), 0, TimeProvider.System)
        {
            ExtraExclusions = new HashSet<string> { "./Properties" }
        };
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            10,
            _ => true,
            directory => directory is "first" or "second"
                ? [Child(Path.Combine(directory, "Properties"))]
                : throw new InvalidOperationException($"Unexpected directory {directory}."));

        await scan.ScanAsync(CancellationToken.None);

        Assert.Equal(2, scan.DirectoriesVisited);
        Assert.Equal(2, scan.SkippedDirectories);
    }

    [Fact]
    public async Task Hidden_and_system_entries_and_an_explicitly_named_excluded_root_are_searched()
    {
        var directory = Directory.CreateTempSubdirectory("SearchTree-");
        try
        {
            var root = directory.CreateSubdirectory("skip");
            var child = root.CreateSubdirectory(".hidden");
            var file = Path.Combine(child.FullName, ".file.cs");
            File.WriteAllText(file, "found");
            if (OperatingSystem.IsWindows())
            {
                child.Attributes |= FileAttributes.Hidden | FileAttributes.System;
                File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.System);
            }

            var session = new CodeSearchSession(
                [root.FullName],
                new HashSet<string> { "skip" },
                (false, [".cs"]),
                0,
                TimeProvider.System);
            var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true);

            await scan.ScanAsync(CancellationToken.None);

            Assert.Equal($"{file}:1 | found", Assert.Single(scan.Matches));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Directory_and_file_operations_overlap_and_lines_keep_their_order_per_file()
    {
        using var directories = new Barrier(ManagedCodeSearch.WorkerCount);
        using var files = new Barrier(ManagedCodeSearch.WorkerCount);
        var names = Enumerable.Range(1, ManagedCodeSearch.WorkerCount).Select(i => $"d{i}").ToArray();
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            if (directory == "root")
            {
                return names.Select(Child);
            }

            Meet(directories);
            return [FileEntry(directory + ".cs")];
        }

        TextReader Open(string file)
        {
            Meet(files);
            return new StringReader("first\nsecond\nthird");
        }

        var scan = CreateScan(Enumerate, Open);

        await scan.ScanAsync(CancellationToken.None);

        foreach (var name in names)
        {
            var file = name + ".cs";
            Assert.Equal(
                [$"{file}:1 | first", $"{file}:2 | second", $"{file}:3 | third"],
                scan.Matches.Where(line => line.StartsWith(file, StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Wide_and_deep_branches_complete_without_dropping_work_when_the_queue_fills()
    {
        const int Width = ManagedCodeSearch.QueueCapacity * 8;
        const int Depth = 4096;
        static IEnumerable<SearchEntry> Enumerate(string directory)
        {
            if (directory == "root")
            {
                return Enumerable.Range(1, Width).Select(i => Child($"leaf{i}")).Append(Child("1"));
            }

            if (int.TryParse(directory, out var level) && level < Depth)
            {
                return [Child((level + 1).ToString())];
            }

            return [FileEntry(directory + ".cs")];
        }

        var scan = CreateScan(Enumerate, static _ => new StringReader("found"));

        await scan.ScanAsync(CancellationToken.None);

        Assert.Equal(1 + Width + Depth, scan.DirectoriesVisited);
        Assert.Equal(Width + 1, scan.FilesScanned);
        Assert.Equal(Width + 1, scan.Matches.Distinct().Count());
        Assert.Contains($"{Depth}.cs:1 | found", scan.Matches);
    }

    [Fact]
    public async Task Concurrent_directory_and_file_failures_are_counted_and_sampled_once()
    {
        using var errors = new Barrier(ManagedCodeSearch.WorkerCount);
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            if (directory == "root")
            {
                return [Child("one"), FileEntry("two.cs"), Child("three"), FileEntry("four.cs")];
            }

            Meet(errors);
            throw new UnauthorizedAccessException("Synthetic directory failure.");
        }

        TextReader Open(string file)
        {
            Meet(errors);
            throw new IOException("Synthetic read failure.");
        }

        var scan = CreateScan(Enumerate, Open);

        await scan.ScanAsync(CancellationToken.None);

        Assert.True(scan.HasFailures);
        Assert.Equal(2, scan.DirectoryEnumerationErrors);
        Assert.Equal(2, scan.FileReadErrors);
        Assert.Equal(3, scan.FailureExamples.Distinct().Count());
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task Stopping_during_parallel_reads_bounds_lookahead_and_joins_every_worker(string reason)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ScanClock();
        var closed = 0;
        using var readers = new Barrier(
            ManagedCodeSearch.WorkerCount,
            _ =>
            {
                if (reason == "cancel")
                {
                    cancellation.Cancel();
                }
                else if (reason == "timeout")
                {
                    clock.Expire();
                }
            });

        TextReader Open(string file)
        {
            Meet(readers);
            return new TrackingReader(() => Interlocked.Increment(ref closed));
        }

        var scan = CreateScan(
            static _ => Enumerable.Range(1, 100000).Select(i => FileEntry($"{i}.cs")),
            Open,
            limit: 1,
            clock);

        if (reason == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.ScanAsync(cancellation.Token));
        }
        else
        {
            await scan.ScanAsync(cancellation.Token);
        }

        Assert.Equal(ManagedCodeSearch.WorkerCount, closed);
        Assert.Equal(closed, scan.FilesScanned);
        Assert.InRange(scan.FilesEnumerated, closed, ManagedCodeSearch.QueueCapacity + closed);
        Assert.Equal(reason == "limit" ? 1 : 0, scan.Matches.Count);
        Assert.Equal(reason == "timeout", scan.TimedOut);
    }

    [Fact]
    public async Task An_unexpected_fault_wakes_idle_workers_and_reaches_the_caller()
    {
        var scan = CreateScan(
            static _ => [FileEntry("fault.cs")],
            static _ => throw new InvalidOperationException("Unexpected fault."));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scan.ScanAsync(CancellationToken.None));

        Assert.Equal("Unexpected fault.", error.Message);
        Assert.Equal(0, scan.FileReadErrors);
    }

    [Fact]
    public async Task An_empty_directory_can_cross_the_deadline_on_the_last_MoveNext()
    {
        var clock = new ScanClock();
        var scan = CreateScan(
            _ =>
            {
                clock.Expire();
                return [];
            },
            _ => throw new InvalidOperationException("No files expected."),
            clock: clock);

        await scan.ScanAsync(CancellationToken.None);

        Assert.True(scan.TimedOut);
        Assert.Empty(scan.Matches);
    }

    private static ManagedCodeSearch CreateScan(
        Func<string, IEnumerable<SearchEntry>> enumerate,
        Func<string, TextReader> openFile,
        int limit = 500,
        TimeProvider? clock = null)
    {
        var session = new CodeSearchSession(["root"], new HashSet<string>(), (true, []), 1, clock ?? new ScanClock());
        return new ManagedCodeSearch(NullLogger.Instance, session, limit, _ => true, enumerate, openFile);
    }

    private static SearchEntry Child(string path) => new(path, IsDirectory: true);

    private static SearchEntry FileEntry(string path) => new(path, IsDirectory: false);

    private static void Meet(Barrier barrier)
    {
        // The barrier proves overlap. The timeout only prevents a deadlocked implementation hanging the suite.
        Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(30)), "The parallel operations did not rendezvous.");
    }

    private sealed class TrackingReader(Action closed) : StringReader("first\nsecond")
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            closed();
        }
    }

    private sealed class ScanClock : TimeProvider
    {
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        internal void Expire() => Interlocked.Exchange(ref _timestamp, TimestampFrequency);

        private long _timestamp;
    }
}

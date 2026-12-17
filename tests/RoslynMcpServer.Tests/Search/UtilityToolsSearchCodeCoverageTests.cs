using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Services;
using RoslynMcpServer.Services.Models;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Search;

public sealed class UtilityToolsSearchCodeCoverageTests : IDisposable
{
    [Theory]
    [InlineData("cs")]
    [InlineData(".cs")]
    [InlineData("*.cs")]
    [InlineData("*.CS, props; .targets")]
    [InlineData("*")]
    public async Task Common_extensions_find_regex_matches_under_tests(string extensions)
    {
        var root = _directory.CreateSubdirectory("tests/Example.Tests").FullName;
        File.WriteAllText(Path.Combine(root, "Example.cs"), "TestMethodAttribute");

        var report = await _tools.SearchCode("TestMethod|Example", root, extensions, useRegex: true);

        Assert.Contains("Example.cs:1 | TestMethodAttribute", report);
        Assert.Contains("Match mode: regex.", report);
        Assert.Contains("Scanned files: 1.", report);
    }

    [Theory]
    [InlineData("AssemblyInfo.cs")]
    [InlineData("*.xaml.cs")]
    [InlineData("*.c?")]
    [InlineData("*.*")]
    [InlineData("*.cs, *")]
    [InlineData("cs, [ab]")]
    [InlineData("foo/bar")]
    [InlineData(".")]
    [InlineData(@"dir\file")]
    [InlineData(",;")]
    public async Task Invalid_filter_is_rejected_before_selecting_engine(string extensions)
    {
        foreach (var useRipgrep in new[] { false, true })
        {
            var report = await _tools.SearchCode("name", _directory.FullName, extensions, useRipgrep: useRipgrep);

            Assert.Contains("Error: Invalid `includeExtensions`", report);
            Assert.Contains("cs, .cs, *.cs", report);
            Assert.DoesNotContain("No matches found", report);
        }
    }

    [Fact]
    public async Task Empty_filter_scope_and_completed_literal_miss_are_distinct()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "Example.cs"), "First");

        var empty = await _tools.SearchCode("First", _directory.FullName, ".props");
        var miss = await _tools.SearchCode("First|Second", _directory.FullName);

        Assert.Contains("No eligible files", empty);
        Assert.Contains("Scanned files: 0.", empty);
        Assert.DoesNotContain("No matches found", empty);
        Assert.Contains("No matches found", miss);
        Assert.Contains("Match mode: literal.", miss);
        Assert.Contains("Scanned files: 1.", miss);
        Assert.DoesNotContain("partial", miss);
    }

    [Fact]
    public async Task Count_only_ignores_the_result_limit_but_keeps_extension_case_and_regex_filters()
    {
        File.WriteAllLines(Path.Combine(_directory.FullName, "Many.cs"), Enumerable.Repeat("value value", 501));
        File.WriteAllText(Path.Combine(_directory.FullName, "Other.cs"), "VALUE\nvalue\nunrelated");
        File.WriteAllText(Path.Combine(_directory.FullName, "Other.txt"), "value");

        var report = await _tools.SearchCode(
            "val.e",
            _directory.FullName,
            useRegex: true,
            caseSensitive: true,
            maxResults: 1,
            countOnly: true);

        Assert.Contains("Matching lines: 502.", report);
        Assert.Contains("Scanned files: 2.", report);
        Assert.Contains("maxResults does not apply.", report);
        Assert.DoesNotContain("partial", report);
        Assert.DoesNotContain(" | ", report);
    }

    [Fact]
    public async Task Count_only_distinguishes_empty_scope_a_miss_and_cancellation()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "One.cs"), "value");

        var empty = await _tools.SearchCode("value", _directory.FullName, ".props", countOnly: true);
        var miss = await _tools.SearchCode("val.e", _directory.FullName, countOnly: true);
        var cancelled = await _tools.SearchCode(
            "value",
            _directory.FullName,
            countOnly: true,
            cancellationToken: new CancellationToken(true));

        Assert.Contains("Matching lines: 0.", empty);
        Assert.Contains("No eligible files", empty);
        Assert.Contains("Scanned files: 0.", empty);
        Assert.Contains("Matching lines: 0.", miss);
        Assert.Contains("No matches found", miss);
        Assert.Contains("Scanned files: 1.", miss);
        Assert.Contains("SearchCode was cancelled.", cancelled);
        Assert.DoesNotContain("Matching lines:", cancelled);
    }

    [Fact]
    public async Task Result_limit_and_cancellation_remain_distinct()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "Example.cs"), "value\nvalue");

        var limited = await _tools.SearchCode("value", _directory.FullName, maxResults: 1);
        var cancelled = await _tools.SearchCode("value", _directory.FullName, cancellationToken: new CancellationToken(true));

        Assert.Contains("Results are partial.", limited);
        Assert.Contains("Reached maxResults limit (1)", limited);
        Assert.Contains("Found at least 1 match(es)", limited);
        Assert.Contains("countOnly=true", limited);
        Assert.DoesNotContain("Scan timing:", limited);
        Assert.DoesNotContain("Scan timing:", cancelled);
        Assert.Contains("SearchCode was cancelled.", cancelled);
        Assert.DoesNotContain("partial", cancelled);
    }

    [Fact]
    public async Task Mid_read_failure_preserves_earlier_matches_and_continues_to_next_file()
    {
        var report = await ScanAsync(
            _ => [FileEntry("broken.cs"), FileEntry("good.cs")],
            file => file == "broken.cs" ? new StreamReader(new BrokenStream()) : new StringReader("first\nsecond"));

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 1. Directory enumeration errors: 0.", report);
        Assert.Contains("broken.cs (IOException", report);
        Assert.Contains("Found at least 3 match(es)", report);
        Assert.Contains("broken.cs:1 | first", report);
        Assert.Contains("good.cs:2 | second", report);
    }

    [Fact]
    public async Task Count_only_keeps_a_lower_bound_after_mid_read_failure_without_retaining_rows()
    {
        var session = new CodeSearchSession(
            [_directory.FullName],
            new HashSet<string>(),
            (true, []),
            0,
            TimeProvider.System,
            countOnly: true);
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            1,
            _ => true,
            _ => [FileEntry("broken.cs"), FileEntry("good.cs")],
            file => file == "broken.cs" ? new StreamReader(new BrokenStream()) : new StringReader("first\nsecond"));

        await scan.ScanAsync(CancellationToken.None);
        var report = UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", 0);

        Assert.Empty(scan.Matches);
        Assert.False(scan.LimitReached);
        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 1.", report);
        Assert.Contains("broken.cs (IOException", report);
        Assert.Contains("Matching lines: at least 3.", report);
        Assert.DoesNotContain(" | ", report);
    }

    [Fact]
    public async Task First_match_limit_does_not_read_past_a_successful_byte_block()
    {
        using var stream = new BrokenStream();
        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 0, TimeProvider.System);
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            1,
            _ => true,
            _ => [FileEntry("broken.cs")],
            _ => new StreamReader(stream));

        await scan.ScanAsync(CancellationToken.None);

        Assert.Equal("broken.cs:1 | first", Assert.Single(scan.Matches));
        Assert.True(scan.LimitReached);
        Assert.False(scan.HasFailures);
        Assert.False(stream.ReadPastEnd);
    }

    [Fact]
    public async Task Mid_enumeration_failure_preserves_matches_and_visits_queued_children()
    {
        var child = _directory.CreateSubdirectory("child").FullName;
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            if (directory == child)
            {
                yield return FileEntry("child.cs");
                yield break;
            }

            yield return FileEntry("parent.cs");
            yield return new SearchEntry(child, IsDirectory: true);
            throw new UnauthorizedAccessException("Synthetic directory failure.");
        }

        var report = await ScanAsync(Enumerate, _ => new StringReader("match"));

        Assert.Contains("File read errors: 0. Directory enumeration errors: 1.", report);
        Assert.Contains("UnauthorizedAccessException", report);
        Assert.Contains("parent.cs:1 | match", report);
        Assert.Contains("child.cs:1 | match", report);
    }

    [Fact]
    public async Task Unreadable_files_do_not_prove_absence_and_samples_are_bounded()
    {
        var files = new[] { "first.cs", "second.cs", "third.cs", "fourth.cs" };
        var report = await ScanAsync(
            _ => files.Select(FileEntry),
            _ => throw new UnauthorizedAccessException("Synthetic file failure."));

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 4.", report);
        Assert.Equal(3, files.Count(file => report.Contains(file, StringComparison.Ordinal)));
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
    }

    [Fact]
    public async Task Failure_summary_groups_both_sources_by_exception_type_and_hresult()
    {
        const int AccessDenied = unchecked((int)0x80070005);
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            if (directory != _directory.FullName)
            {
                throw new UnauthorizedAccessException("Synthetic directory failure.");
            }

            return [
                new SearchEntry("child", IsDirectory: true),
                FileEntry("one.cs"),
                FileEntry("two.cs"),
                FileEntry("three.cs")
            ];
        }

        var report = await ScanAsync(
            Enumerate,
            path => throw new IOException("Synthetic read failure.", path == "one.cs" ? 1 : AccessDenied));

        Assert.Contains("File read errors: 3. Directory enumeration errors: 1.", report);
        Assert.Contains("I/O failures by type and HRESULT:", report);
        Assert.Contains("UnauthorizedAccessException (0x80070005): 1.", report);
        Assert.Contains("IOException (0x80070005): 2.", report);
        Assert.Contains("IOException (0x00000001): 1.", report);
        Assert.DoesNotContain("Other failures:", report);
    }

    [Fact]
    public async Task Failure_summary_caps_distinct_groups_and_counts_every_remaining_failure()
    {
        const int ExtraGroups = 7;
        var files = Enumerable.Range(0, ManagedCodeSearch.MaxFailureGroups + ExtraGroups)
            .Select(index => FileEntry($"{(char)('a' + index)}.cs"))
            .ToArray();
        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 0, TimeProvider.System);
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            10,
            _ => true,
            _ => files.Concat(files),
            file => throw new IOException("Synthetic read failure.", file[0]));

        await scan.ScanAsync(CancellationToken.None);
        var report = UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", 0);

        Assert.Equal(3, scan.FailureExamples.Count);
        var counts = scan.FailureCounts;
        Assert.NotNull(counts);
        Assert.Equal(ManagedCodeSearch.MaxFailureGroups, counts.Count);
        Assert.All(counts.Values, count => Assert.Equal(2, count));
        Assert.Contains($"File read errors: {files.Length * 2}.", report);
        Assert.Contains($"Other failures: {ExtraGroups * 2}.", report);
        Assert.Equal(ManagedCodeSearch.MaxFailureGroups, report.Split("): 2.").Length - 1);
    }

    [Fact]
    public async Task Timeout_after_a_counted_hit_reports_the_reason_and_a_lower_bound()
    {
        var clock = new ScanClock();
        bool Match(ReadOnlySpan<char> line)
        {
            if (line.SequenceEqual("slow"))
            {
                clock.Advance();
                return false;
            }

            return true;
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 1, clock, countOnly: true);
        var scan = new ManagedCodeSearch(
            NullLogger.Instance,
            session,
            1,
            Match,
            _ => [FileEntry("slow.cs")],
            _ => new StringReader("first\nslow\nlast"));
        await scan.ScanAsync(CancellationToken.None);
        clock.Advance();

        var report = UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", 1);

        Assert.Contains("Results are partial.", report);
        Assert.Contains("Search timed out after 1s.", report);
        Assert.Contains($"scanId={session.Id} elapsedMs=1000 (wall time)", report);
        Assert.Contains("Parallel worker totals: traversalMs=", report);
        Assert.Contains("readMs=1000.", report);
        Assert.Contains("Totals can exceed wall time.", report);
        Assert.Contains("Matching lines: at least 1.", report);
        Assert.DoesNotContain("Reached maxResults", report);
        Assert.Empty(scan.Matches);
    }

    [Fact]
    public async Task Timeout_during_file_read_does_not_report_a_complete_miss()
    {
        var clock = new ScanClock();
        TextReader OpenFile(string file)
        {
            clock.Advance();
            return new StringReader("too late");
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 1, clock);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true, _ => [FileEntry("slow.cs")], OpenFile);
        await scan.ScanAsync(CancellationToken.None);

        var report = UtilityTools.FormatManagedSearch(scan, "late", _directory.FullName, "Match mode: literal.", maxScanSeconds: 1);

        Assert.Contains("Search timed out after 1s.", report);
        Assert.Contains("Results are partial.", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
    }

    [Fact]
    public async Task Directory_failure_reports_traversal_time_without_a_read_or_a_group_summary()
    {
        var clock = new ScanClock();
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            clock.Advance();
            throw new IOException("Synthetic directory failure.");
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 0, clock);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true, Enumerate);
        await scan.ScanAsync(CancellationToken.None);

        var report = UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", 0);

        Assert.Contains("File read errors: 0. Directory enumeration errors: 1.", report);
        Assert.Contains($"scanId={session.Id} elapsedMs=1000 (wall time)", report);
        Assert.Contains("Parallel worker totals: traversalMs=1000 readMs=0.", report);
        Assert.DoesNotContain("I/O failures by type", report);
    }

    [Fact]
    public async Task Case_mode_and_effective_limit_are_visible_even_when_results_fit()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "Example.cs"), "Example");

        var hit = await _tools.SearchCode("example", _directory.FullName, maxResults: 5000);
        var miss = await _tools.SearchCode("example", _directory.FullName, useRegex: true, caseSensitive: true, maxResults: 12);

        Assert.Contains("Match mode: literal. Matching is case-insensitive.", hit);
        Assert.Contains("maxResults: 500 (clamped from 5000).", hit);
        Assert.DoesNotContain("partial", hit);
        Assert.DoesNotContain("Scan timing:", hit);
        Assert.DoesNotContain("Scan timing:", miss);
        Assert.Contains("Match mode: regex. Matching is case-sensitive.", miss);
        Assert.Contains("maxResults: 12.", miss);
        Assert.Contains("No matches found", miss);
    }

    [Fact]
    public async Task Oversized_request_still_caps_the_combined_result_at_500()
    {
        File.WriteAllLines(Path.Combine(_directory.FullName, "Many.cs"), Enumerable.Repeat("example", 501));

        var report = await _tools.SearchCode("example", _directory.FullName, maxResults: 5000);

        Assert.Contains("Reached maxResults limit (500)", report);
        Assert.Contains("maxResults: 500 (clamped from 5000).", report);
        Assert.Contains("Many.cs:500 | example", report);
        Assert.DoesNotContain("Many.cs:501", report);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task File_as_directory_has_actionable_guidance_before_engine_selection(bool useRipgrep)
    {
        var file = Path.Combine(_directory.FullName, "Example.cs");
        File.WriteAllText(file, "example");

        var report = await _tools.SearchCode("example", file, useRipgrep: useRipgrep);

        Assert.Contains("`directoryPath` points to a file", report);
        Assert.Contains($"containing directory `{_directory.FullName}`", report);
        Assert.DoesNotContain("Directory not found", report);
    }

    [Fact]
    public async Task Traversal_and_reading_are_measured_separately_during_one_filtered_walk()
    {
        var clock = new ScanClock();
        var child = _directory.CreateSubdirectory("nested").FullName;
        var excluded = _directory.CreateSubdirectory("obj").FullName;
        IEnumerable<SearchEntry> Enumerate(string directory)
        {
            clock.Advance();
            yield return FileEntry("unrelated.txt");
            if (directory == child)
            {
                yield return FileEntry("item.cs");
                yield break;
            }

            yield return new SearchEntry(excluded, IsDirectory: true);
            yield return new SearchEntry(child, IsDirectory: true);
        }

        TextReader OpenFile(string file)
        {
            clock.Advance();
            return new StringReader("match");
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string> { "obj" }, (false, [".cs"]), 0, clock);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true, Enumerate, OpenFile);
        await scan.ScanAsync(CancellationToken.None);

        Assert.Equal(2, scan.DirectoriesVisited);
        Assert.Equal(3, scan.FilesEnumerated);
        Assert.Equal(1, scan.FilesScanned);
        // Each directory advances time by one second. The root's final MoveNext can overlap both the
        // child and the read (up to two more seconds), and the child's final MoveNext can overlap the read.
        Assert.InRange(scan.TraversalTime, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(1), scan.ReadingTime);
        Assert.Equal(TimeSpan.FromSeconds(3), session.Elapsed);
    }

    [Fact]
    public async Task Progress_identifies_the_scan_even_when_every_file_is_filtered_out()
    {
        var logger = new WorkspaceRecordingLogger();
        var session = new CodeSearchSession(
            [_directory.FullName],
            new HashSet<string>(),
            (false, [".cs"]),
            0,
            TimeProvider.System);
        var scan = new ManagedCodeSearch(
            logger,
            session,
            10,
            _ => true,
            _ => Enumerable.Repeat(FileEntry("ignored.txt"), 10000),
            _ => throw new InvalidOperationException("Filtered files must not be read."));

        await scan.ScanAsync(CancellationToken.None);

        var progress = Assert.Single(logger.Messages);
        Assert.Contains($"scanId={session.Id}", progress);
        Assert.Contains("directories=1 enumerated=10000 scanned=0", progress);
        Assert.Contains("traversalMs=", progress);
        Assert.Contains("readMs=0", progress);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private static SearchEntry FileEntry(string path) => new(path, IsDirectory: false);

    private async Task<string> ScanAsync(
        Func<string, IEnumerable<SearchEntry>> enumerate,
        Func<string, TextReader> openFile)
    {
        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 0, TimeProvider.System);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true, enumerate, openFile);
        await scan.ScanAsync(CancellationToken.None);
        return UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", maxScanSeconds: 0);
    }

    private sealed class BrokenStream : MemoryStream
    {
        internal bool ReadPastEnd { get; private set; }

        // Exactly 4096 UTF-8 bytes but only 2051 characters. A bulk character read can fail
        // before reporting the complete first line, even with a fully buffered byte block.
        internal BrokenStream() : base(Encoding.UTF8.GetBytes("first\n" + new string('\u044F', 2045)))
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            CheckPosition();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            CheckPosition();
            return base.Read(buffer);
        }

        private void CheckPosition()
        {
            if (Position == Length)
            {
                ReadPastEnd = true;
                throw new IOException("Synthetic read failure.");
            }
        }
    }

    private sealed class ScanClock : TimeProvider
    {
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        internal void Advance() => Interlocked.Add(ref _timestamp, TimestampFrequency);

        private long _timestamp;
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SearchCoverage-");
    private readonly UtilityTools _tools = new(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
}

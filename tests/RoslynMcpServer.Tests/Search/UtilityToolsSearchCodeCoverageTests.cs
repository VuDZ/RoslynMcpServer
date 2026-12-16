using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Services;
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
    public async Task Result_limit_and_cancellation_remain_distinct()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "Example.cs"), "value\nvalue");

        var limited = await _tools.SearchCode("value", _directory.FullName, maxResults: 1);
        var cancelled = await _tools.SearchCode("value", _directory.FullName, cancellationToken: new CancellationToken(true));

        Assert.Contains("Results are partial.", limited);
        Assert.Contains("Reached maxResults limit (1)", limited);
        Assert.Contains("Found 1 match(es)", limited);
        Assert.Contains("SearchCode was cancelled.", cancelled);
        Assert.DoesNotContain("partial", cancelled);
    }

    [Fact]
    public void Mid_read_failure_preserves_earlier_matches_and_continues_to_next_file()
    {
        static IEnumerable<string> ReadLines(string file)
        {
            yield return "first";
            if (file == "broken.cs")
            {
                throw new IOException("Synthetic read failure.");
            }

            yield return "second";
        }

        var report = Scan(_ => ["broken.cs", "good.cs"], ReadLines);

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 1. Directory enumeration errors: 0.", report);
        Assert.Contains("broken.cs (IOException", report);
        Assert.Contains("Found 3 match(es)", report);
        Assert.Contains("broken.cs:1 | first", report);
        Assert.Contains("good.cs:2 | second", report);
    }

    [Fact]
    public void Mid_enumeration_failure_preserves_matches_and_visits_queued_children()
    {
        var child = _directory.CreateSubdirectory("child").FullName;
        IEnumerable<string> Enumerate(string directory)
        {
            if (directory == child)
            {
                yield return "child.cs";
                yield break;
            }

            yield return "parent.cs";
            throw new UnauthorizedAccessException("Synthetic directory failure.");
        }

        var report = Scan(Enumerate, _ => ["match"]);

        Assert.Contains("File read errors: 0. Directory enumeration errors: 1.", report);
        Assert.Contains("UnauthorizedAccessException", report);
        Assert.Contains("parent.cs:1 | match", report);
        Assert.Contains("child.cs:1 | match", report);
    }

    [Fact]
    public void Unreadable_files_do_not_prove_absence_and_samples_are_bounded()
    {
        var report = Scan(
            _ => ["first.cs", "second.cs", "third.cs", "fourth.cs"],
            _ => throw new UnauthorizedAccessException("Synthetic file failure."));

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 4.", report);
        Assert.Contains("third.cs", report);
        Assert.DoesNotContain("fourth.cs", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
    }

    [Fact]
    public void Timeout_during_file_read_does_not_report_a_complete_miss()
    {
        var clock = new ScanClock();
        IEnumerable<string> ReadLines(string file)
        {
            clock.Advance();
            yield return "too late";
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 1, clock);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true);
        scan.Scan(_ => ["slow.cs"], ReadLines, CancellationToken.None);

        var report = UtilityTools.FormatManagedSearch(scan, "late", _directory.FullName, "Match mode: literal.", maxScanSeconds: 1);

        Assert.Contains("Search timed out after 1s.", report);
        Assert.Contains("Results are partial.", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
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
    public void Traversal_and_reading_are_measured_separately_during_one_filtered_walk()
    {
        var clock = new ScanClock();
        var child = _directory.CreateSubdirectory("nested").FullName;
        _directory.CreateSubdirectory("obj");
        IEnumerable<string> Enumerate(string directory)
        {
            clock.Advance();
            yield return "unrelated.txt";
            if (directory == child)
            {
                yield return "item.cs";
            }
        }

        IEnumerable<string> ReadLines(string file)
        {
            clock.Advance();
            yield return "match";
        }

        var session = new CodeSearchSession([_directory.FullName], new HashSet<string> { "obj" }, (false, [".cs"]), 0, clock);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true);
        scan.Scan(Enumerate, ReadLines, CancellationToken.None);

        Assert.Equal(2, scan.DirectoriesVisited);
        Assert.Equal(3, scan.FilesEnumerated);
        Assert.Equal(1, scan.FilesScanned);
        Assert.Equal(TimeSpan.FromSeconds(2), scan.TraversalTime);
        Assert.Equal(TimeSpan.FromSeconds(1), scan.ReadingTime);
        Assert.Equal(TimeSpan.FromSeconds(3), session.Elapsed);
    }

    [Fact]
    public void Progress_identifies_the_scan_even_when_every_file_is_filtered_out()
    {
        var logger = new WorkspaceRecordingLogger();
        var session = new CodeSearchSession(
            [_directory.FullName],
            new HashSet<string>(),
            (false, [".cs"]),
            0,
            TimeProvider.System);
        var scan = new ManagedCodeSearch(logger, session, 10, _ => true);

        scan.Scan(
            _ => Enumerable.Repeat("ignored.txt", 10000),
            _ => throw new InvalidOperationException("Filtered files must not be read."),
            CancellationToken.None);

        var progress = Assert.Single(logger.Messages);
        Assert.Contains($"scanId={session.Id}", progress);
        Assert.Contains("directories=1 enumerated=10000 scanned=0", progress);
        Assert.Contains("traversalMs=", progress);
        Assert.Contains("readMs=0", progress);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private string Scan(
        Func<string, IEnumerable<string>> enumerateFiles,
        Func<string, IEnumerable<string>> readLines)
    {
        var session = new CodeSearchSession([_directory.FullName], new HashSet<string>(), (true, []), 0, TimeProvider.System);
        var scan = new ManagedCodeSearch(NullLogger.Instance, session, 10, _ => true);
        scan.Scan(enumerateFiles, readLines, CancellationToken.None);
        return UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, "Match mode: literal.", maxScanSeconds: 0);
    }

    private sealed class ScanClock : TimeProvider
    {
        public override long GetTimestamp() => _timestamp;

        internal void Advance() => _timestamp += TimestampFrequency;

        private long _timestamp;
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SearchCoverage-");
    private readonly UtilityTools _tools = new(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
}

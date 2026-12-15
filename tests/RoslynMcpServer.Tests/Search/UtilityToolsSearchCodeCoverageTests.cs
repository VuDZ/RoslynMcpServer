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

        var scan = new ManagedCodeSearch(NullLogger.Instance, 10, 1, _ => true, clock);
        scan.Scan(
            [_directory.FullName],
            new HashSet<string>(),
            (true, []),
            _ => ["slow.cs"],
            ReadLines,
            CancellationToken.None);

        var report = UtilityTools.FormatManagedSearch(scan, "late", _directory.FullName, useRegex: false, maxScanSeconds: 1);

        Assert.Contains("Search timed out after 1s.", report);
        Assert.Contains("Results are partial.", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private string Scan(
        Func<string, IEnumerable<string>> enumerateFiles,
        Func<string, IEnumerable<string>> readLines)
    {
        var scan = new ManagedCodeSearch(NullLogger.Instance, 10, 0, _ => true, TimeProvider.System);
        scan.Scan(
            [_directory.FullName],
            new HashSet<string>(),
            (true, []),
            enumerateFiles,
            readLines,
            CancellationToken.None);
        return UtilityTools.FormatManagedSearch(scan, "match", _directory.FullName, useRegex: false, maxScanSeconds: 0);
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

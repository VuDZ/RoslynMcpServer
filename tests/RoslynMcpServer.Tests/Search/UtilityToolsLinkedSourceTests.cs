using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Search;

public sealed class UtilityToolsLinkedSourceTests : IDisposable
{
    public UtilityToolsLinkedSourceTests()
    {
        _root = _directory.CreateSubdirectory("repo").FullName;
        var shared = _directory.CreateSubdirectory("repo-shared");
        _linked = Write(shared.FullName, "Linked.CS");
        _ = Write(shared.FullName, "Neighbor.cs");
        var local = Write(_root, "Local.cs");
        var excluded = Write(shared.CreateSubdirectory("obj").FullName, "Generated.cs");
        var other = Write(shared.FullName, "Other.txt");

        var solution = _workspace.CurrentSolution;
        foreach (var name in new[] { "First", "Second" })
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                id,
                VersionStamp.Create(),
                name,
                name,
                LanguageNames.CSharp,
                filePath: Path.Combine(_root, name + ".csproj")));

            foreach (var file in new[] { local, _linked, excluded, other })
            {
                solution = solution.AddDocument(
                    DocumentId.CreateNewId(id),
                    Path.GetFileName(file),
                    SourceText.From("in-memory text"),
                    filePath: file);
            }
        }

        _solution = solution;
        typeof(SolutionManager).GetField("_solution", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_manager, solution);
        _tools = new UtilityTools(NullLogger<UtilityTools>.Instance, _manager);
    }

    [Fact]
    public async Task Default_search_reads_each_physical_source_once_without_its_neighbors()
    {
        var report = await _tools.SearchCode("disk marker");

        Assert.Contains("Found 2 match(es)", report);
        Assert.Contains("Scanned files: 2.", report);
        Assert.Contains("1 linked source file(s)", report);
        Assert.Contains("Local.cs:1 | disk marker", report);
        Assert.Contains("Linked.CS:1 | disk marker", report);
        Assert.DoesNotContain("Neighbor.cs", report);
        Assert.DoesNotContain("Generated.cs", report);
        Assert.DoesNotContain("Other.txt", report);
    }

    [Fact]
    public async Task Explicit_directory_filter_and_global_result_limit_also_govern_linked_sources()
    {
        var explicitRoot = await _tools.SearchCode("disk marker", _root);
        var filtered = await _tools.SearchCode("disk marker", includeExtensions: "*.txt");
        var limited = await _tools.SearchCode("disk marker", maxResults: 1);

        Assert.Contains("Local.cs:1 | disk marker", explicitRoot);
        Assert.DoesNotContain("Linked.CS", explicitRoot);
        Assert.Contains("Scanned files: 1.", explicitRoot);
        Assert.Contains("Other.txt:1 | disk marker", filtered);
        Assert.Contains("Scanned files: 1.", filtered);
        Assert.Contains("Reached maxResults limit (1)", limited);
        Assert.Contains("Scanned files: 1.", limited);
    }

    [Fact]
    public async Task Missing_linked_source_reports_a_partial_miss()
    {
        File.Delete(_linked);

        var report = await _tools.SearchCode("absent");

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 1.", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("No matches found", report);
    }

    [Fact]
    public async Task Unavailable_project_root_keeps_external_linked_hits_and_marks_the_scan_partial()
    {
        Directory.Move(_root, Path.Combine(_directory.FullName, "repo-moved"));

        var report = await _tools.SearchCode("disk marker");
        var explicitRoot = await _tools.SearchCode("disk marker", _root);
        var inputs = RipgrepRunner.GetSearchPaths(CreateSession(), [], CancellationToken.None);

        Assert.Contains("Results are partial.", report);
        Assert.Contains("Found 1 match(es)", report);
        Assert.Contains("Scanned files: 1.", report);
        Assert.Contains("Linked.CS:1 | disk marker", report);
        Assert.DoesNotContain("Neighbor.cs", report);
        Assert.DoesNotContain("Local.cs", report);
        Assert.Contains("Error: Directory not found", explicitRoot);
        Assert.Equal([_linked], inputs.Paths);
        Assert.Equal(0, inputs.SkippedLinkedDirectories);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_discovering_links_takes_precedence_over_missing_project_roots(bool useRipgrep)
    {
        Directory.Move(_root, Path.Combine(_directory.FullName, "repo-moved"));
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, _manager)
        {
            SearchClock = new AdvancingClock(),
        };

        var report = await tools.SearchCode("disk marker", maxScanSeconds: 1, useRipgrep: useRipgrep);

        Assert.Contains("Search timed out after 1s.", report);
        Assert.Contains("Results are partial.", report);
        Assert.Contains("Absence is inconclusive.", report);
        Assert.DoesNotContain("Directory not found", report);
    }

    [Fact]
    public void Ripgrep_receives_only_existing_roots_and_exact_filtered_linked_paths()
    {
        var session = CreateSession();

        var inputs = RipgrepRunner.GetSearchPaths(session, [_root], CancellationToken.None);

        Assert.Equal([_root, _linked], inputs.Paths);
        Assert.Equal(0, inputs.SkippedLinkedDirectories);
    }

    [Fact]
    public async Task Stale_link_replaced_by_directory_preserves_other_ripgrep_inputs()
    {
        var session = CreateSession();
        File.Delete(_linked);
        Directory.CreateDirectory(_linked);

        var inputs = RipgrepRunner.GetSearchPaths(session, [_root], CancellationToken.None);

        Assert.Equal([_root], inputs.Paths);
        Assert.Equal(1, inputs.SkippedLinkedDirectories);

        // No usable roots or files remain, so rg must never start and fall back to its working directory.
        var skipped = await RipgrepRunner.RunAsync(
            "unavailable-rg",
            session,
            [],
            "disk marker",
            useRegex: false,
            caseSensitive: false,
            maxResults: 10,
            CancellationToken.None);

        Assert.Empty(skipped.Matches);
        Assert.Equal(1, skipped.SkippedLinkedDirectories);
    }

    public void Dispose()
    {
        _workspace.Dispose();
        _directory.Delete(recursive: true);
    }

    private static string Write(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "disk marker");
        return path;
    }

    private CodeSearchSession CreateSession()
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs" };
        var session = new CodeSearchSession(
            [_root],
            new HashSet<string> { "obj" },
            (false, extensions),
            0,
            TimeProvider.System);
        session.IncludeLinkedSources(_solution, CancellationToken.None);
        return session;
    }

    private sealed class AdvancingClock : TimeProvider
    {
        public override long GetTimestamp() => _timestamp += TimestampFrequency;

        private long _timestamp;
    }

    private readonly SolutionManager _manager = SolutionManagerTestFactory.Create();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SearchLinks-");
    private readonly AdhocWorkspace _workspace = new();
    private readonly string _root;
    private readonly string _linked;
    private readonly Solution _solution;
    private readonly UtilityTools _tools;
}

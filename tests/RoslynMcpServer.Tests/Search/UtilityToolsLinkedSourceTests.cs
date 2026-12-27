using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tests.Testing;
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
    public async Task Source_scopes_use_unique_disk_documents_of_the_selected_snapshot_only()
    {
        var extra = Write(_root, "Extra.cs");
        _ = Write(_root, "Unlisted.cs");
        var first = _solution.Projects.First();
        var changed = _solution.AddDocument(
            DocumentId.CreateNewId(first.Id),
            "Extra.cs",
            SourceText.From("other"),
            filePath: extra);
        SetSnapshot(changed);

        var all = await _tools.SearchCode("disk marker", solutionOnly: true);
        var project = await _tools.SearchCode("disk marker", project: "second");
        var byPath = await _tools.SearchCode("disk marker", project: "First.csproj");
        var file = await _tools.SearchCode("disk marker", filePath: "Extra.cs");
        var filter = await _tools.SearchCode("disk marker", solutionOnly: true, excludeDirectories: "repo-shared");
        var projectFilter = await _tools.SearchCode("disk marker", project: "First", excludeDirectories: "repo-shared");
        var count = await _tools.SearchCode("disk marker", solutionOnly: true, countOnly: true, maxResults: 1);

        Assert.Contains("Found 3 match(es)", all);
        Assert.Contains("Scanned files: 3.", all);
        Assert.DoesNotContain("Unlisted.cs", all);
        Assert.DoesNotContain("Neighbor.cs", all);
        Assert.Contains("Found 2 match(es)", project);
        Assert.Contains("Linked.CS:1", project);
        Assert.DoesNotContain("Extra.cs", project);
        Assert.Contains("Extra.cs:1", byPath);
        Assert.Contains("Scanned files: 1.", file);
        Assert.Contains("Extra.cs:1", file);
        Assert.DoesNotContain("Linked.CS", filter);
        Assert.Contains("External linked files excluded: 1.", filter);
        Assert.Contains("External linked files excluded: 1.", projectFilter);
        Assert.Contains("Scanned files: 3.", count);
        Assert.DoesNotContain("Extra.cs:1", count);
    }

    [Fact]
    public async Task Explicit_disk_roots_and_paged_masks_do_not_repeat_nested_files()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "Web")).FullName;
        var a = Write(_root, "AController.cs");
        var b = Write(nested, "BController.cs");
        var config = Write(nested, "appsettings.dev.json");
        var roots = new[] { _root, nested, Path.Combine(nested, "..", "Web") + Path.DirectorySeparatorChar };
        var scan = await _tools.SearchCode("disk marker", directoryPaths: roots);
        var page = await _tools.ListDirectoryTree(filePattern: "**/*Controller.cs", directoryPaths: roots, maxResults: 1);
        var next = await _tools.ListDirectoryTree(filePattern: "**/*Controller.cs", directoryPaths: roots, after: a);
        var settings = await _tools.ListDirectoryTree(_root, filePattern: "**/appsettings*.json");
        var excluded = await _tools.ListDirectoryTree(_root, filePattern: "*.json", excludeDirectories: "./Web");
        var tree = await _tools.ListDirectoryTree(_root, maxDepth: 0);

        Assert.Contains("Scanned files: 3.", scan);
        Assert.DoesNotContain("Linked.CS", scan);
        Assert.Contains("Found 2 file(s)", page);
        Assert.Contains($"`after`=`{a}`", page);
        Assert.DoesNotContain(b, page);
        Assert.Contains(b, next);
        Assert.DoesNotContain(a, next);
        Assert.DoesNotContain("More files", next);
        Assert.Contains(config, settings);
        Assert.Contains("Found 0 file(s)", excluded);
        Assert.Equal("repo", tree);
    }

    [Fact]
    public async Task Owner_lookup_for_disk_and_project_masks_follows_the_current_snapshot()
    {
        var linked = _solution.Projects.Last().Documents.Single(document => document.FilePath == _linked);
        var local = Path.GetDirectoryName(_linked)!;
        var disk = await _tools.ListDirectoryTree(local, filePattern: "Linked.CS");
        var source = await _tools.ListDirectoryTree(filePattern: "*", project: "First");
        var all = await _tools.ListDirectoryTree(filePattern: "*", solutionOnly: true);
        SetSnapshot(_solution.RemoveDocument(linked.Id));
        var updated = await _tools.ListDirectoryTree(local, filePattern: "Linked.CS");

        Assert.Contains("Found 1 file(s)", disk);
        Assert.Contains($"{_linked} (Projects: First, Second)", disk);
        Assert.Contains($"{_linked} (Projects: First, Second)", source);
        Assert.Contains("Found 3 file(s)", all);
        Assert.DoesNotContain("Neighbor.cs", all);
        Assert.DoesNotContain("Generated.cs", all);
        Assert.Contains($"{_linked} (Projects: First)", updated);
        Assert.DoesNotContain("Second", updated);
    }

    [Fact]
    public async Task Invalid_or_unavailable_scopes_never_fall_back_to_the_default_walk()
    {
        var second = _solution.Projects.Last();
        SetSnapshot(_solution.WithProjectName(second.Id, "First"));
        var ambiguous = await _tools.SearchCode("disk marker", project: "first");
        var unknown = await _tools.SearchCode("disk marker", project: "Missing");
        var conflict = await _tools.SearchCode("disk marker", _root, filePath: _linked);
        var roots = await _tools.SearchCode("disk marker", directoryPaths: [_root, _linked]);
        var empty = await _tools.SearchCode("disk marker", directoryPaths: []);
        var engine = await _tools.SearchCode("disk marker", useRipgrep: true, solutionOnly: true);
        var invalid = await _tools.ListDirectoryTree(_root, filePattern: "../*.cs");
        var mixed = await _tools.ListDirectoryTree(filePattern: "*", project: "First", solutionOnly: true);

        Assert.Contains("ambiguous", ambiguous);
        Assert.Contains("was not found", unknown);
        Assert.Contains("exactly one", conflict);
        Assert.Contains("Directory not found", roots);
        Assert.Contains("at least one", empty);
        Assert.Contains("managed walk", engine);
        Assert.Contains("Error:", invalid);
        Assert.Contains("exactly one", mixed);
    }

    [Fact]
    public async Task Disk_scopes_do_not_require_a_workspace_or_bypass_cancellation_and_timeouts()
    {
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
        var timed = new UtilityTools(NullLogger<UtilityTools>.Instance, _manager) { SearchClock = new AdvancingClock() };
        var cancelled = new CancellationToken(true);

        Assert.Contains("No published workspace", await tools.SearchCode("marker", solutionOnly: true));
        Assert.Contains("No published workspace", await tools.ListDirectoryTree(filePattern: "*", project: "First"));
        Assert.Contains("Found 1 match(es)", await tools.SearchCode("marker", filePath: _linked));
        Assert.Contains("Found 1 file(s)", await tools.ListDirectoryTree(_root, filePattern: "*.cs"));
        Assert.Contains("cancelled", await _tools.SearchCode("marker", project: "First", cancellationToken: cancelled));
        Assert.Contains("cancelled", await _tools.ListDirectoryTree(_root, filePattern: "*", cancellationToken: cancelled));
        Assert.Contains("partial", await timed.SearchCode("marker", solutionOnly: true, maxScanSeconds: 1));
        Assert.Contains("partial", await timed.ListDirectoryTree(filePattern: "*", solutionOnly: true, maxScanSeconds: 1));
    }

    [Fact]
    public async Task Project_suffix_suggestions_are_bounded_and_never_select_a_scope()
    {
        var first = _solution.Projects.First();
        var second = _solution.Projects.Last();
        var single = _solution.WithProjectName(first.Id, "Sample.netcore");
        SetSnapshot(single);
        Assert.Contains("project=Sample.netcore", await _tools.SearchCode("marker", project: "sample"));
        var pair = single.WithProjectName(second.Id, "Sample.netlegacy");
        SetSnapshot(pair);
        foreach (var response in new[]
        {
            await _tools.SearchCode("marker", project: "Sample"),
            await _tools.ListDirectoryTree(filePattern: "*.cs", project: "Sample"),
            await _tools.GetProjectGraph(project: "Sample"),
        })
        {
            Assert.Contains("was not found", response);
            Assert.Contains("Sample.netcore", response);
            Assert.Contains("Sample.netlegacy", response);
            Assert.DoesNotContain("disk marker", response);
        }

        Assert.Contains("Found 2 match(es)", await _tools.SearchCode("marker", project: "sample.netcore"));
        var many = pair;
        for (var index = 0; index < 6; index++)
        {
            many = many.AddProject(ProjectId.CreateNewId(), $"Sample.{index}", $"Sample.{index}", LanguageNames.CSharp);
        }

        SetSnapshot(many);
        var bounded = await _tools.SearchCode("marker", project: "Sample");
        Assert.Contains("3 more", bounded);
        Assert.DoesNotContain("Sample.5", bounded);
        SetSnapshot(pair.WithProjectName(first.Id, "Sample"));
        Assert.Contains("Found 2 match(es)", await _tools.SearchCode("marker", project: "Sample"));
    }

    [Theory]
    [InlineData("xaml")]
    [InlineData("json")]
    [InlineData("csproj")]
    public async Task Empty_non_source_queries_suggest_disk_scope_without_searching_it(string extension)
    {
        var name = $"Outside.{extension}";
        _ = Write(_root, name);
        var text = await _tools.SearchCode("disk marker", includeExtensions: extension, solutionOnly: true);
        var files = await _tools.ListDirectoryTree(filePattern: $"*.{extension}", project: "First");
        foreach (var response in new[] { text, files })
        {
            Assert.Contains("`directoryPath`", response);
            Assert.DoesNotContain(name, response);
        }

        Assert.Contains(name, await _tools.ListDirectoryTree(_root, filePattern: $"*.{extension}"));
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(501, 500)]
    public async Task Search_options_report_limits_invalid_timeouts_and_tree_mode(int requested, int limit)
    {
        var text = await _tools.SearchCode("marker", _root, maxResults: requested);
        var files = await _tools.ListDirectoryTree(_root, filePattern: "*.cs", maxResults: requested);
        foreach (var response in new[] { text, files })
        {
            Assert.Contains($"maxResults: {limit} (clamped from {requested}). Valid range: 1-500.", response);
        }

        Assert.Contains("`maxScanSeconds` must be >= 0", await _tools.SearchCode("marker", _root, maxScanSeconds: -1));
        Assert.Contains("`maxScanSeconds` must be >= 0", await _tools.ListDirectoryTree(_root, filePattern: "*", maxScanSeconds: -1));
        var tree = await _tools.ListDirectoryTree(_root, maxResults: requested);
        Assert.Contains("require `filePattern`", tree);
        Assert.Contains("Tree mode accepts only", tree);
    }

    [Fact]
    public async Task Large_root_sets_are_summarized_without_restricting_the_scan()
    {
        var solution = _solution;
        for (var index = 0; index < 6; index++)
        {
            var name = $"AdditionalProject{index}";
            var root = _directory.CreateSubdirectory(name).FullName;
            _ = Write(root, "Example.cs");
            solution = solution.AddProject(ProjectInfo.Create(
                ProjectId.CreateNewId(),
                VersionStamp.Create(),
                name,
                name,
                LanguageNames.CSharp,
                filePath: Path.Combine(root, name + ".csproj")));
        }

        typeof(SolutionManager).GetField("_solution", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_manager, solution);

        var report = await _tools.SearchCode("disk marker", countOnly: true);

        Assert.Contains("7 search roots", report);
        Assert.Contains("1 linked source file(s)", report);
        Assert.Contains("Matching lines: 8.", report);
        Assert.Contains("Scanned files: 8.", report);
        Assert.InRange(report.Split("AdditionalProject").Length - 1, 0, 1);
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
        Assert.Contains("Local.cs:1 | disk marker", limited);
        Assert.DoesNotContain("Linked.CS", limited);
    }

    [Fact]
    public async Task Default_count_includes_each_link_once_and_reports_a_stale_link_even_after_a_hit()
    {
        var complete = await _tools.SearchCode("disk marker", maxResults: 1, countOnly: true);
        File.Delete(_linked);
        var incomplete = await _tools.SearchCode("disk marker", maxResults: 1, countOnly: true);

        Assert.Contains("Matching lines: 2.", complete);
        Assert.Contains("Scanned files: 2.", complete);
        Assert.DoesNotContain(" | ", complete);
        Assert.Contains("Matching lines: at least 1.", incomplete);
        Assert.Contains("Results are partial.", incomplete);
        Assert.Contains("File read errors: 1.", incomplete);
    }

    [Fact]
    public async Task Extra_directory_names_apply_to_external_link_ancestors()
    {
        var rootOnly = await _tools.SearchCode("disk marker", excludeDirectories: "./repo-shared");
        var report = await _tools.SearchCode("disk marker", excludeDirectories: "repo-shared");

        Assert.Contains("Linked.CS:1 | disk marker", rootOnly);
        Assert.Contains("External linked files excluded: 1.", report);

        Assert.Contains("Scanned files: 1.", report);
        Assert.Contains("Local.cs:1 | disk marker", report);
        Assert.DoesNotContain("Linked.CS", report);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Git_filter_checks_each_link_in_its_own_worktree_without_searching_neighbors(bool separateWorktrees)
    {
        var shared = Path.GetDirectoryName(_linked)!;
        var roots = separateWorktrees ? new[] { _root, shared } : [_directory.FullName];
        foreach (var root in roots)
        {
            var init = await GitChangedFilesHelper.RunGitAsync(root, "init --template=", CancellationToken.None);
            Assert.True(init.Success, init.Error);
        }

        File.WriteAllText(Path.Combine(shared, ".gitignore"), "Linked.CS\n");
        var ignored = await _tools.SearchCode("disk marker", respectGitIgnore: true);
        var add = await GitChangedFilesHelper.RunGitAsync(shared, "add -f Linked.CS", CancellationToken.None);
        Assert.True(add.Success, add.Error);
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(separateWorktrees ? shared : _directory.FullName);
        var tracked = await _tools.SearchCode("disk marker", respectGitIgnore: true);

        Assert.Contains("Scanned files: 1.", ignored);
        Assert.Contains("Local.cs:1 | disk marker", ignored);
        Assert.DoesNotContain("Linked.CS", ignored);
        Assert.Contains("Scanned files: 2.", tracked);
        Assert.Contains("Linked.CS:1 | disk marker", tracked);
        Assert.DoesNotContain("Neighbor.cs", tracked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broader_parent_listing_cannot_override_nested_worktree_ignores(bool nestedRoot)
    {
        var parent = _directory.FullName;
        var shared = Path.GetDirectoryName(_linked)!;
        var root = _directory.CreateSubdirectory("Папка").FullName;
        var local = Write(root, "Keep.cs");
        var init = await GitChangedFilesHelper.RunGitAsync(parent, "init --template=", CancellationToken.None);
        Assert.True(init.Success, init.Error);
        var add = await GitChangedFilesHelper.RunGitAsync(parent, "add -f repo-shared/Linked.CS", CancellationToken.None);
        Assert.True(add.Success, add.Error);
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(parent);

        // Linked.CS is tracked in the parent index but ignored by the worktree that now owns its path.
        var nested = await GitChangedFilesHelper.RunGitAsync(shared, "init --template=", CancellationToken.None);
        Assert.True(nested.Success, nested.Error);
        File.WriteAllText(Path.Combine(shared, ".gitignore"), "Linked.CS\n");

        string[] roots = nestedRoot ? [root, shared] : [root];
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs" };
        var session = new CodeSearchSession(roots, new HashSet<string> { "obj" }, (false, extensions), 0, TimeProvider.System);
        session.IncludeLinkedSources(_solution, CancellationToken.None);
        Assert.Equal(!nestedRoot, session.LinkedFiles.Contains(_linked, InputPathCanon.Comparer));

        var error = await session.ApplyGitIgnoreAsync(roots, CancellationToken.None);

        Assert.Null(error);
        Assert.True(session.Includes(local));
        Assert.False(session.Includes(_linked));
        Assert.DoesNotContain(_linked, session.LinkedFiles, InputPathCanon.Comparer);
        Assert.Equal(nestedRoot, session.Includes(Path.Combine(shared, "Neighbor.cs")));

        var combined = await _tools.SearchCode(
            "disk marker",
            respectGitIgnore: true,
            excludeDirectories: "./repo-shared",
            directoryPaths: nestedRoot ? [parent, shared] : [shared, parent]);
        Assert.Contains("Keep.cs:1 | disk marker", combined);
        Assert.Contains("Neighbor.cs:1 | disk marker", combined);
        Assert.DoesNotContain("Linked.CS:1", combined);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nested_git_subdirectory_keeps_parent_matches_outside_its_scope(bool parentFirst)
    {
        var parent = _directory.CreateSubdirectory("parent");
        var nested = parent.CreateSubdirectory("nested");
        var source = nested.CreateSubdirectory("src");
        var keep = Write(nested.FullName, "Keep.cs");
        var ignored = Write(source.FullName, "Linked.cs");
        var other = Write(source.FullName, "Other.cs");

        await RunGitAsync(parent, "init --template=");
        await RunGitAsync(parent, "add -f nested/Keep.cs nested/src/Linked.cs");
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(parent.FullName);
        await RunGitAsync(nested, "init --template=");
        await RunGitAsync(nested, "add -f Keep.cs");
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(nested.FullName);
        File.WriteAllText(Path.Combine(nested.FullName, ".gitignore"), "src/Linked.cs\n");

        var report = await _tools.SearchCode(
            "disk marker",
            respectGitIgnore: true,
            directoryPaths: parentFirst ? [parent.FullName, source.FullName] : [source.FullName, parent.FullName]);

        Assert.Contains("Scanned files: 2.", report);
        Assert.Contains($"{keep}:1 | disk marker", report);
        Assert.Contains($"{other}:1 | disk marker", report);
        Assert.DoesNotContain(ignored, report);

        static async Task RunGitAsync(DirectoryInfo directory, string command)
        {
            var result = await GitChangedFilesHelper.RunGitAsync(directory.FullName, command, CancellationToken.None);
            Assert.True(result.Success, result.Error);
        }
    }

    [Fact]
    public async Task Git_filter_matches_linked_source_casing_by_platform()
    {
        var init = await GitChangedFilesHelper.RunGitAsync(_directory.FullName, "init --template=", CancellationToken.None);
        Assert.True(init.Success, init.Error);

        // The workspace snapshot still points to Linked.CS even if the spelling on disk changed.
        File.Delete(_linked);
        var shared = Path.GetDirectoryName(_linked)!;
        var name = OperatingSystem.IsWindows() ? "linked.cs" : "Linked.CS";
        _ = Write(shared, name);
        var add = await GitChangedFilesHelper.RunGitAsync(shared, $"add -f {name}", CancellationToken.None);
        Assert.True(add.Success, add.Error);
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(_directory.FullName);

        var report = await _tools.SearchCode("disk marker", respectGitIgnore: true);

        Assert.Contains("Scanned files: 2.", report);
        Assert.Contains("Linked.CS:1 | disk marker", report);
        Assert.DoesNotContain("Neighbor.cs", report);
    }

    [Fact]
    public async Task Git_filter_keeps_tracked_and_untracked_non_ascii_links_without_including_neighbors()
    {
        var init = await GitChangedFilesHelper.RunGitAsync(_directory.FullName, "init --template=", CancellationToken.None);
        Assert.True(init.Success, init.Error);
        var shared = Path.GetDirectoryName(_linked)!;
        var tracked = Write(shared, "Связь.cs");
        var untracked = Write(shared, "Другой.cs");
        var add = await GitChangedFilesHelper.RunGitAsync(shared, "add -f Связь.cs", CancellationToken.None);
        Assert.True(add.Success, add.Error);
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(_directory.FullName);

        var solution = _solution;
        foreach (var file in new[] { tracked, untracked })
        {
            var name = Path.GetFileName(file);
            var spelling = OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;
            solution = solution.AddDocument(
                DocumentId.CreateNewId(solution.ProjectIds[0]),
                name,
                SourceText.From("in-memory text"),
                filePath: Path.Combine(shared, spelling));
        }

        var session = new CodeSearchSession([_root], new HashSet<string> { "obj" }, (true, []), 0, TimeProvider.System);
        session.IncludeLinkedSources(solution, CancellationToken.None);
        var error = await session.ApplyGitIgnoreAsync([_root], CancellationToken.None);

        Assert.Null(error);
        Assert.Contains(tracked, session.LinkedFiles, InputPathCanon.Comparer);
        Assert.Contains(untracked, session.LinkedFiles, InputPathCanon.Comparer);
        Assert.False(session.Includes(Path.Combine(shared, "Neighbor.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Git_filter_reports_unavailable_links_without_expanding_directories(bool replacedByDirectory)
    {
        var init = await GitChangedFilesHelper.RunGitAsync(_directory.FullName, "init --template=", CancellationToken.None);
        Assert.True(init.Success, init.Error);
        File.Delete(_linked);
        if (replacedByDirectory)
        {
            _ = Write(Directory.CreateDirectory(_linked).FullName, "Neighbor.cs");
        }

        var report = await _tools.SearchCode("disk marker", respectGitIgnore: true);

        Assert.Contains("Results are partial.", report);
        Assert.Contains("File read errors: 1.", report);
        Assert.Contains("Local.cs:1 | disk marker", report);
        Assert.DoesNotContain("Neighbor.cs", report);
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
        Assert.Contains("Found at least 1 match(es)", report);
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
        Assert.Equal(!useRipgrep, report.Contains("traversalMs=0 readMs=0.", StringComparison.Ordinal));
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

    private void SetSnapshot(Solution solution)
    {
        typeof(SolutionManager).GetField("_solution", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_manager, solution);
        typeof(SolutionManager).GetField("_loadedPath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_manager, Path.Combine(_root, "Loaded.slnx"));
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

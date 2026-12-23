using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tests.Testing;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Search;

public sealed class UtilityToolsSearchFilterTests : IDisposable
{
    [Fact]
    public async Task Extra_names_skip_only_whole_child_directories_for_one_request()
    {
        Write("artifacts/Deep/Generated.cs");
        Write("src/vendor/Dependency.cs");
        Write("src/vendor2/Local.cs");
        Write("src/obj/Excluded.cs");
        Write("src/vendor.cs");

        var filtered = await _tools.SearchCode("marker", _directory.FullName, excludeDirectories: "ARTIFACTS, vendor");
        var ordinary = await _tools.SearchCode("marker", _directory.FullName);
        var explicitRoot = await _tools.SearchCode(
            "marker",
            Path.Combine(_directory.FullName, "artifacts"),
            excludeDirectories: "artifacts");

        Assert.Contains("Scanned files: 2.", filtered);
        Assert.Contains("Local.cs:1 | marker", filtered);
        Assert.Contains("vendor.cs:1 | marker", filtered);
        Assert.DoesNotContain("Generated.cs", filtered);
        Assert.DoesNotContain("Dependency.cs", filtered);
        Assert.DoesNotContain("Excluded.cs", filtered);
        Assert.Contains("Scanned files: 4.", ordinary);
        Assert.Contains("Generated.cs:1 | marker", ordinary);
        Assert.Contains("Dependency.cs:1 | marker", ordinary);
        Assert.Contains("Generated.cs:1 | marker", explicitRoot);
    }

    [Fact]
    public async Task Root_only_exclusions_preserve_nested_names_and_report_pruned_directories()
    {
        Write("Properties/Generated.cs");
        Write("Feature/Properties/Model.cs");
        Write("Feature/Services/Properties/Hidden.cs");
        Write("obj/Generated.cs");

        var rootOnly = await _tools.SearchCode("marker", _directory.FullName, excludeDirectories: "./PROPERTIES, Services");
        var recursive = await _tools.SearchCode("marker", _directory.FullName, excludeDirectories: "Properties", countOnly: true);

        Assert.Contains("Model.cs:1 | marker", rootOnly);
        Assert.Contains("Scanned files: 1.", rootOnly);
        Assert.Contains("Directories skipped by excludeDirectories: 2.", rootOnly);
        Assert.Contains("Matching lines: 0.", recursive);
        Assert.Contains("Directories skipped by excludeDirectories: 3.", recursive);
        Assert.Contains("any depth", recursive);
        Assert.Contains("./", recursive);
    }

    [Theory]
    [InlineData("./")]
    [InlineData("./..")]
    [InlineData("./*")]
    [InlineData("./dir/child")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("cache,,other")]
    [InlineData("cache,")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("**")]
    [InlineData("dir?")]
    [InlineData("dir/[test]")]
    [InlineData(@"some\child")]
    [InlineData("C:")]
    [InlineData("a\0b")]
    public async Task Rejects_empty_names_paths_and_masks(string exclusions)
    {
        var report = await _tools.SearchCode("marker", _directory.FullName, excludeDirectories: exclusions);

        Assert.Contains("Error: Invalid `excludeDirectories`", report);
    }

    [Theory]
    [InlineData("other", false)]
    [InlineData(null, true)]
    public async Task Managed_filters_cannot_silently_change_ripgrep_behavior(string? exclusions, bool useGit)
    {
        var report = await _tools.SearchCode(
            "marker",
            _directory.FullName,
            useRipgrep: true,
            excludeDirectories: exclusions,
            respectGitIgnore: useGit);

        Assert.Contains("require the managed walk", report);
    }

    [Fact]
    public async Task Git_rules_match_check_ignore_and_keep_tracked_descendants()
    {
        await GitAsync("init --template=");
        Write(".gitignore", "ignored/\n*.generated.cs\n");
        Write("nested/.gitignore", "!Keep.generated.cs\nLocal.cs\n");
        Write("ignored/Tracked.cs");
        Write("ignored/Other.cs");
        Write("nested/Keep.generated.cs");
        Write("nested/Skip.generated.cs");
        Write("nested/Local.cs");
        Write("nested/Normal.cs");
        await GitAsync("add -f ignored/Tracked.cs");
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(_directory.FullName);

        var ignored = await GitAsync(
            "check-ignore -- ignored/Tracked.cs ignored/Other.cs nested/Keep.generated.cs nested/Skip.generated.cs nested/Local.cs nested/Normal.cs");
        var ordinary = await _tools.SearchCode("marker", _directory.FullName);
        var filtered = await _tools.SearchCode("marker", _directory.FullName, respectGitIgnore: true);
        var combined = await _tools.SearchCode(
            "marker",
            _directory.FullName,
            excludeDirectories: "ignored",
            respectGitIgnore: true);

        Assert.Equal(
            ["ignored/Other.cs", "nested/Skip.generated.cs", "nested/Local.cs"],
            ignored.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Scanned files: 6.", ordinary);
        Assert.Contains("Scanned files: 3.", filtered);
        Assert.Contains("Keep.generated.cs:1 | marker", filtered);
        Assert.Contains("Tracked.cs:1 | marker", filtered);
        Assert.Contains("Normal.cs:1 | marker", filtered);
        Assert.DoesNotContain("Other.cs", filtered);
        Assert.DoesNotContain("Skip.generated.cs", filtered);
        Assert.DoesNotContain("Local.cs", filtered);
        Assert.Contains("Scanned files: 2.", combined);
        Assert.DoesNotContain("Tracked.cs", combined);
    }

    [Theory]
    [InlineData("Source", "source")]
    [InlineData("Папка", "папка")]
    [InlineData("src/Папка", "SRC/ПАПКА")]
    public async Task Git_filter_matches_explicit_root_casing_by_platform_for_tracked_and_untracked_files(
        string directory,
        string windowsSpelling)
    {
        await GitAsync("init --template=");
        Write($"{directory}/Tracked.cs");
        Write($"{directory}/Nested/Other.cs");
        Write($"{directory}-extra/Neighbor.cs");
        await GitAsync($"add -f {directory}/Tracked.cs");
        BaselineLifecycleFixture.ClearReadOnlyGitObjects(_directory.FullName);

        var root = Path.Combine(_directory.FullName, OperatingSystem.IsWindows() ? windowsSpelling : directory);
        var report = await _tools.SearchCode("marker", root, respectGitIgnore: true);

        Assert.Contains("Scanned files: 2.", report);
        Assert.Contains("Tracked.cs:1 | marker", report);
        Assert.Contains("Other.cs:1 | marker", report);
        Assert.DoesNotContain("Neighbor.cs", report);
    }

    [Fact]
    public async Task Explicit_root_uses_ancestor_git_rules_and_literal_path_names()
    {
        await GitAsync("init --template=");
        Write(".gitignore", "*.generated.cs\n");
        Write("[sub dir]/Skip.generated.cs");
        Write("[sub dir]/Keep.cs");
        Write("Outside.cs");

        var root = Path.Combine(_directory.FullName, "[sub dir]") + Path.DirectorySeparatorChar;
        var report = await _tools.SearchCode("marker", root, maxScanSeconds: 0, respectGitIgnore: true);

        Assert.Contains("Scanned files: 1.", report);
        Assert.Contains("Keep.cs:1 | marker", report);
        Assert.DoesNotContain("Skip.generated.cs", report);
        Assert.DoesNotContain("Outside.cs", report);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_unusable_worktree_fails_instead_of_searching_unfiltered(bool invalidWorktree)
    {
        Write("Example.cs");
        if (invalidWorktree)
        {
            Write(".git", "gitdir: nonexistent-directory");
        }

        var report = await _tools.SearchCode("marker", _directory.FullName, respectGitIgnore: true);

        Assert.Contains("Error: Cannot apply `respectGitIgnore`", report);
        Assert.DoesNotContain("Example.cs", report);
        Assert.DoesNotContain("No matches found", report);
    }

    [Fact]
    public async Task Git_filter_observes_the_shared_deadline_and_preserves_caller_cancellation()
    {
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create())
        {
            SearchClock = new AdvancingClock(),
        };

        var timeout = await tools.SearchCode("marker", _directory.FullName, maxScanSeconds: 1, respectGitIgnore: true);
        var cancelled = await tools.SearchCode(
            "marker",
            _directory.FullName,
            respectGitIgnore: true,
            cancellationToken: new CancellationToken(true));

        Assert.Contains("Search timed out after 1s.", timeout);
        Assert.Contains("Absence is inconclusive.", timeout);
        Assert.Contains("traversalMs=0 readMs=0.", timeout);
        Assert.Contains("SearchCode was cancelled.", cancelled);
        Assert.DoesNotContain("timed out", cancelled);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private void Write(string relativePath, string content = "marker")
    {
        var path = Path.Combine(_directory.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<string> GitAsync(string arguments)
    {
        var result = await GitChangedFilesHelper.RunGitAsync(_directory.FullName, arguments, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        return result.Output;
    }

    private sealed class AdvancingClock : TimeProvider
    {
        public override long GetTimestamp() => _timestamp += TimestampFrequency;

        private long _timestamp;
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("SearchScope-");
    private readonly UtilityTools _tools = new(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
}

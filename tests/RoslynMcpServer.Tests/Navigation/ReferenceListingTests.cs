using Microsoft.CodeAnalysis;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

[Collection("NavigationOverflowStore")]
public sealed class ReferenceListingTests : IClassFixture<ReferenceWorkspaceFixture>
{
    public ReferenceListingTests(ReferenceWorkspaceFixture workspace)
    {
        _workspace = workspace;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Linked_extension_calls_keep_both_spans_and_projects_across_pages(bool alias)
    {
        var tools = _workspace.Tools;
        var first = alias
            ? await tools.FindUsages("Demo.Commands.Render", maxResults: 1, preview: true)
            : await tools.FindSymbolReferences("Render", maxResults: 1, preview: true);

        Assert.Contains("Found **1** declaration group(s), **2** location(s)", first, StringComparison.Ordinal);
        Assert.Contains("`Demo.Commands.Render` (method, 2 location(s))", first, StringComparison.Ordinal);
        Assert.Contains("Showing 1 of 2 location(s)", first, StringComparison.Ordinal);
        AssertCoverageNote(first);

        var cursor = first.Split('`').Single(part => Guid.TryParseExact(part, "N", out _));
        var last = alias
            ? await tools.FindUsages("Render", overflowCursor: cursor)
            : await tools.FindSymbolReferences(overflowCursor: cursor);
        var (line, column) = _workspace.Position("Render();");
        var secondColumn = column + "Render(); child.".Length;
        Assert.Contains($"{_workspace.SharedPath}:{line}:{column} |", first, StringComparison.Ordinal);
        Assert.Contains($"{_workspace.SharedPath}:{line}:{secondColumn} |", last, StringComparison.Ordinal);
        foreach (var page in new[] { first, last })
        {
            Assert.Contains("child.Render(); child.Render();", page, StringComparison.Ordinal);
            Assert.Contains("Projects: App, Linked", page, StringComparison.Ordinal);
            Assert.DoesNotContain("Broken.cs", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Overloads_distinguish_arity_ref_and_qualified_parameter_types_across_compilations()
    {
        var methods = await _workspace.Tools.FindSymbolReferences("Dispatch");
        Assert.Contains("`Demo.Commands.Dispatch` (method, 5 overloads, 0 location(s))", methods, StringComparison.Ordinal);

        var type = await _workspace.Tools.FindUsages("Left.Key");
        Assert.DoesNotContain("overloads", type, StringComparison.Ordinal);
        Assert.Contains("**4** location(s)", type, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Linked_calls_bound_to_a_base_and_its_override_count_once()
    {
        var result = await _workspace.Tools.FindUsages("Visit", preview: true);
        Assert.Contains("Found **2** declaration group(s), **3** location(s)", result);
        Assert.Contains("parent.Visit();` (Projects: App, Linked)", result);
        Assert.Contains("child.Visit();` (Projects: App, Linked)", result);
        Assert.Contains("selected.Visit();` (Projects: App, Linked)", result);
    }

    [Fact]
    public async Task One_linked_span_can_select_different_virtual_overloads()
    {
        var tools = _workspace.Tools;
        var (line, column) = _workspace.Position("Score(value);");
        var address = $"{_workspace.SharedPath}:{line}:{column}";
        var result = await tools.FindUsages("Score");
        Assert.Contains("Found **2** declaration group(s), **2** location(s)", result);
        Assert.Contains($"`Demo.Base.Score` {address} (Projects: Linked)", result);
        Assert.Contains($"`Demo.Derived.Score` {address} (Projects: App)", result);

        var qualified = await tools.FindSymbolReferences("Demo.Base.Score");
        Assert.Contains("Found **1** declaration group(s), **2** location(s)", qualified);
        Assert.Contains($"{address} (Projects: Linked)", qualified);
        Assert.Contains($"{address} (Projects: App)", qualified);
    }

    [Fact]
    public async Task One_span_can_bind_to_different_declaration_groups()
    {
        var result = await _workspace.Tools.FindUsages("Ping");
        Assert.Contains("Found **2** declaration group(s), **2** location(s)", result, StringComparison.Ordinal);
        var (line, column) = _workspace.Position("Ping();");
        var address = $"{_workspace.SharedPath}:{line}:{column}";
        Assert.Contains($"`Demo.First.Ping` {address} (Projects: App)", result, StringComparison.Ordinal);
        Assert.Contains($"`Demo.Second.Ping` {address} (Projects: Linked)", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Linked_projects_with_the_same_name_keep_distinct_paths_after_filtering()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var sharedPath = Path.Combine(Path.GetTempPath(), "Shared.cs");
        var firstPath = Path.Combine(Path.GetTempPath(), "A", "App.csproj");
        var secondPath = Path.Combine(Path.GetTempPath(), "B", "App.csproj");
        var firstId = AddProject(firstPath);
        var secondId = AddProject(secondPath);
        var first = solution.GetDocument(firstId)!;
        var second = solution.GetDocument(secondId)!;

        Assert.Equal($"App ({firstPath})", NavigationListingHelper.FormatReferenceProjects(first, [first.Project]));
        Assert.Equal($"App ({secondPath})", NavigationListingHelper.FormatReferenceProjects(second, [second.Project]));
        Assert.Equal(
            $"App ({firstPath}), App ({secondPath})",
            NavigationListingHelper.FormatReferenceProjects(second, [second.Project, first.Project]));

        DocumentId AddProject(string path)
        {
            var id = DocumentId.CreateNewId(ProjectId.CreateNewId());
            var project = ProjectInfo.Create(
                id.ProjectId,
                VersionStamp.Create(),
                "App",
                "App",
                LanguageNames.CSharp,
                filePath: path);
            solution = solution.AddProject(project).AddDocument(id, "Shared.cs", "", filePath: sharedPath);
            return id;
        }
    }

    [Fact]
    public async Task Position_search_counts_linked_direct_and_virtual_calls_once()
    {
        var (line, column) = _workspace.Position("override void Visit");
        var result = await _workspace.Tools.FindSymbolReferences(
            filePath: _workspace.SharedPath,
            line: line,
            column: column + "override void ".Length,
            preview: true,
            directOnly: true);

        Assert.Contains("Found 2 usages for 'Visit'", result, StringComparison.Ordinal);
        Assert.Contains("Kept 2 direct reference location(s)", result, StringComparison.Ordinal);
        Assert.Contains("removed 1 virtual-dispatch location(s)", result, StringComparison.Ordinal);
        Assert.Contains("child.Visit();` (Projects: App, Linked)", result, StringComparison.Ordinal);
        Assert.Contains("selected.Visit();` (Projects: App)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("parent.Visit();", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_arity_calls_are_excluded_but_nameof_member_groups_remain()
    {
        var tools = _workspace.Tools;
        var byName = await tools.FindSymbolReferences("CheckShape", preview: true);
        Assert.Contains("**1** location(s)", byName, StringComparison.Ordinal);

        var (line, column) = _workspace.Position("CheckShape(this");
        var byPosition = await tools.FindSymbolReferences(
            filePath: _workspace.SharedPath,
            line: line,
            column: column,
            preview: true);
        Assert.Contains("Found 1 usages for 'CheckShape'", byPosition, StringComparison.Ordinal);

        foreach (var result in new[] { byName, byPosition })
        {
            Assert.Contains("nameof(Commands.CheckShape)", result, StringComparison.Ordinal);
            Assert.DoesNotContain("CheckShape(1)", result, StringComparison.Ordinal);
            AssertCoverageNote(result);
        }
    }

    [Fact]
    public async Task Unbound_textual_calls_are_not_reported_as_semantic_references()
    {
        var result = await _workspace.Tools.FindUsages("Unbound");
        Assert.Contains("No in-source references were returned.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Broken.cs", result, StringComparison.Ordinal);
        AssertCoverageNote(result);

        var (line, column) = _workspace.Position("Unbound(this");
        var byPosition = await _workspace.Tools.FindSymbolReferences(filePath: _workspace.SharedPath, line: line, column: column);
        Assert.Contains("No usages found for `Unbound`.", byPosition, StringComparison.Ordinal);
        AssertCoverageNote(byPosition);
    }

    private static void AssertCoverageNote(string result)
    {
        Assert.Contains("extension methods", result, StringComparison.Ordinal);
        Assert.Contains("receiver types", result, StringComparison.Ordinal);
        Assert.Contains("get_diagnostics_for_file", result, StringComparison.Ordinal);
        Assert.Contains("CS0518", result, StringComparison.Ordinal);
        Assert.Contains("search_code", result, StringComparison.Ordinal);
    }

    private readonly ReferenceWorkspaceFixture _workspace;
}

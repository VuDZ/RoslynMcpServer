using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class ProjectGraphTests
{
    [Fact]
    public async Task Tool_keeps_the_unfiltered_contract_and_uses_the_loaded_project_for_relative_paths()
    {
        MsBuildBootstrapper.Register();
        var directory = Directory.CreateTempSubdirectory("rmcp-graph-");
        var manager = SolutionManagerTestFactory.Create();
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, manager);
        try
        {
            var path = Path.Combine(directory.FullName, "Library.csproj");
            var source = Path.Combine(directory.FullName, "Source.cs");
            File.WriteAllText(path, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(source, "public class Source { }");

            Assert.Equal("Library -> (none)", await tools.GetProjectGraph(path, default));
            var details = await tools.GetProjectGraph(" ", project: "Library.csproj", includeDocuments: true);
            Assert.Contains($"Project: Library ({path})", details, StringComparison.Ordinal);
            Assert.Contains(source, details, StringComparison.Ordinal);
            Assert.DoesNotContain("Metadata references", details, StringComparison.Ordinal);
            Assert.Equal(details, await tools.GetProjectGraph(project: path, includeDocuments: true));
            Assert.DoesNotContain("Compilation health", details);

            var page = await tools.GetProjectGraph(project: path, includeDocuments: true, pageSize: 1);
            File.WriteAllText(source, "#warning SavedChange\npublic class Source { }");
            manager.RequestRefreshAllDocumentsForTests();
            var health = await tools.GetProjectGraph(
                path,
                project: "Library",
                includeDocuments: true,
                pageSize: 1,
                includeCompilationHealth: true);
            Assert.StartsWith(page + Environment.NewLine + "Compilation health", health);
            Assert.Contains("Warning CS1030 (1)", health);
            Assert.Contains("SavedChange", health);

            var missing = await tools.GetProjectGraph(project: "Missing", includeCompilationHealth: true);
            Assert.Contains("not found", missing);
            Assert.DoesNotContain("Compilation health", missing);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Direct_edges_keep_paths_and_exclude_transitive_dependents()
    {
        using var workspace = new AdhocWorkspace();
        var library = Project("Library");
        var app = Project("App");
        var tests = Project("Tests");
        var solution = workspace.CurrentSolution
            .AddProject(tests)
            .AddProject(app)
            .AddProject(library)
            .AddProjectReference(tests.Id, new ProjectReference(app.Id))
            .AddProjectReference(app.Id, new ProjectReference(library.Id));

        var overview = ProjectGraphReport.Overview(solution, CancellationToken.None);
        Assert.Equal(string.Join(Environment.NewLine, "App -> Library", "Library -> (none)", "Tests -> App"), overview);

        var appReport = Report(solution, "app");
        Assert.Contains($"Direct dependencies (1):{Environment.NewLine}- Library ({library.FilePath})", appReport);
        Assert.Contains($"Direct dependents (1):{Environment.NewLine}- Tests ({tests.FilePath})", appReport);
        Assert.DoesNotContain("Source documents", appReport);
        Assert.DoesNotContain("Metadata references", appReport);

        var libraryReport = Report(solution, "Library");
        Assert.Contains($"- App ({app.FilePath})", libraryReport);
        Assert.DoesNotContain("Tests", libraryReport);
    }

    [Fact]
    public void Ambiguous_names_return_paged_candidates_and_paths_select_the_right_project()
    {
        using var workspace = new AdhocWorkspace();
        var first = Project("Shared", "A");
        var second = Project("Shared", "B");
        var consumer = Project("Consumer");
        var solution = workspace.CurrentSolution
            .AddProject(second)
            .AddProject(first)
            .AddProject(consumer)
            .AddProjectReference(consumer.Id, new ProjectReference(first.Id));

        var page = Report(solution, "Shared", pageSize: 1, expectSuccess: false);
        Assert.Contains("ambiguous", page);
        Assert.Contains(first.FilePath!, page);
        Assert.DoesNotContain(second.FilePath!, page);
        Assert.Contains("offset=1", page);
        var next = Report(solution, "Shared", offset: 1, pageSize: 1, expectSuccess: false);
        Assert.Contains(second.FilePath!, next);
        Assert.DoesNotContain(first.FilePath!, next);
        Assert.DoesNotContain("Continue", next);

        Assert.Contains(consumer.FilePath!, Report(solution, first.FilePath!));
        Assert.DoesNotContain(consumer.FilePath!, Report(solution, Path.Combine("B", "Shared.csproj")));
        Assert.Contains("not found", Report(solution, "Share", expectSuccess: false));
    }

    [Fact]
    public void Paging_spans_edges_loaded_documents_and_metadata_in_a_stable_order()
    {
        using var workspace = new AdhocWorkspace();
        var app = Project("App");
        var library = Project("Library");
        var first = Path.Combine(_root, "Shared", "A.cs");
        var last = Path.Combine(_root, "Shared", "Z.cs");
        var metadata = typeof(object).Assembly.Location;
        var solution = workspace.CurrentSolution
            .AddProject(app)
            .AddProject(library)
            .AddProjectReference(app.Id, new ProjectReference(library.Id))
            .AddDocument(DocumentId.CreateNewId(app.Id), "Z.cs", SourceText.From(""), filePath: last)
            .AddDocument(DocumentId.CreateNewId(app.Id), "A.cs", SourceText.From(""), filePath: first)
            .AddAdditionalDocument(DocumentId.CreateNewId(app.Id), "Other.txt", SourceText.From(""))
            .AddMetadataReference(app.Id, MetadataReference.CreateFromFile(metadata));

        var page = Report(solution, "App", includeDocuments: true, includeMetadataReferences: true, pageSize: 2);
        Assert.Contains(library.FilePath!, page);
        Assert.Contains(first, page);
        Assert.DoesNotContain(last, page);
        Assert.DoesNotContain(metadata, page);
        Assert.Contains("Showing 2 of 4 rows", page);
        Assert.Contains("offset=2", page);

        var next = Report(solution, "App", includeDocuments: true, includeMetadataReferences: true, offset: 2, pageSize: 2);
        Assert.Contains(last, next);
        Assert.Contains(metadata, next);
        Assert.DoesNotContain(first, next);
        Assert.DoesNotContain("Continue", next);
        Assert.DoesNotContain("Other.txt", next);
        Assert.DoesNotContain("Source documents", Report(solution, "App", includeMetadataReferences: true));
    }

    [Theory]
    [InlineData(-1, 100)]
    [InlineData(0, 0)]
    [InlineData(0, 501)]
    public async Task Invalid_paging_is_rejected_before_loading(int offset, int pageSize)
    {
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
        var result = await tools.GetProjectGraph(project: "App", offset: offset, pageSize: pageSize);
        Assert.Contains("between 1 and 500", result);
    }

    [Fact]
    public async Task Input_lists_require_a_project()
    {
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
        Assert.Contains("Supply `project`", await tools.GetProjectGraph(includeDocuments: true));
        Assert.Contains("Supply `project`", await tools.GetProjectGraph(includeMetadataReferences: true));
    }

    [Fact]
    public async Task Compilation_health_requires_a_project_and_honors_cancellation()
    {
        var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
        var invalid = await tools.GetProjectGraph(project: " ", includeCompilationHealth: true);
        Assert.Contains("Supply `project`", invalid);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.GetProjectGraph(
            project: "App",
            includeCompilationHealth: true,
            cancellationToken: new CancellationToken(canceled: true)));
    }

    private static ProjectInfo Project(string name, string folder = "") =>
        ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Create(),
            name,
            name,
            LanguageNames.CSharp,
            filePath: Path.Combine(_root, folder, name + ".csproj"));

    private static string Report(
        Solution solution,
        string project,
        bool includeDocuments = false,
        bool includeMetadataReferences = false,
        int offset = 0,
        int pageSize = 100,
        bool expectSuccess = true)
    {
        var (selected, text) = ProjectGraphReport.ForProject(
            solution,
            Path.Combine(_root, "Workspace.slnx"),
            project,
            includeDocuments,
            includeMetadataReferences,
            offset,
            pageSize,
            CancellationToken.None);
        Assert.Equal(expectSuccess, selected is not null);
        return text;
    }

    private static readonly string _root = Path.Combine(Path.GetTempPath(), "SyntheticWorkspace");
}

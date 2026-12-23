using Microsoft.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Services;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class WorkspaceHealthReporterTests
{
    [Fact]
    public void Loaded_workspace_recommends_available_search_tools_without_reloading()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddRoslynMcpCoreServices(new McpToolProfileOptions { Profile = "lite" })
            .BuildServiceProvider();
        using var workspace = new AdhocWorkspace();
        var activation = services.GetRequiredService<McpToolActivationService>();

        var health = WorkspaceHealthReporter.BuildHealthSection("App.sln", workspace.CurrentSolution, activation);

        Assert.Contains("`find_usages`", health, StringComparison.Ordinal);
        Assert.DoesNotContain("find_references", health, StringComparison.Ordinal);
        Assert.DoesNotContain("load_workspace", health, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_distinguishes_empty_references_from_missing_core_types_without_compiling_projects()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddRoslynMcpCoreServices(new McpToolProfileOptions { Profile = "full" })
            .BuildServiceProvider();
        using var workspace = new AdhocWorkspace();
        var empty = workspace.AddProject("NoReferences", LanguageNames.CSharp);
        var partial = workspace.AddProject("NoCore", LanguageNames.CSharp);
        var healthy = workspace.AddProject("Healthy", LanguageNames.CSharp);
        var solution = workspace.CurrentSolution
            .AddMetadataReference(partial.Id, MetadataReference.CreateFromFile(typeof(AdhocWorkspace).Assembly.Location))
            .AddMetadataReference(healthy.Id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddProjectReference(healthy.Id, new ProjectReference(empty.Id));

        var health = WorkspaceHealthReporter.BuildHealthSection(
            "App.sln", solution, services.GetRequiredService<McpToolActivationService>());

        Assert.Contains("NoReferences", health);
        Assert.Contains("Affected projects: 2", health);
        Assert.Contains("Projects with zero metadata references: 1", health);
        Assert.Contains("NoCore", health);
        Assert.Contains("System.Object", health);
        Assert.Contains("System.Boolean", health);
        Assert.Contains("includeCompilationHealth", health);
        Assert.DoesNotContain("Healthy", health);
        Assert.All(solution.Projects, project => Assert.False(project.TryGetCompilation(out _)));
    }

    [Fact]
    public void Reference_warning_counts_all_affected_projects_but_limits_examples()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddRoslynMcpCoreServices(new McpToolProfileOptions { Profile = "full" })
            .BuildServiceProvider();
        using var workspace = new AdhocWorkspace();
        for (var i = 0; i < 7; i++)
        {
            workspace.AddProject($"Missing{i}", LanguageNames.CSharp);
        }

        var health = WorkspaceHealthReporter.BuildHealthSection(
            "App.sln", workspace.CurrentSolution, services.GetRequiredService<McpToolActivationService>());

        Assert.Contains("Projects with zero metadata references: 7", health);
        Assert.Equal(5, health.Split('\n').Count(line => line.Contains("`Missing", StringComparison.Ordinal)));
        Assert.Contains("Other affected projects: 2", health);
    }

    [Fact]
    public void HasRestoreAssets_missing_obj_does_not_throw()
    {
        var root = CreateTempRoot();
        try
        {
            var projectDir = Path.Combine(root, "src", "App");
            Directory.CreateDirectory(projectDir);
            var project = Path.Combine(projectDir, "App.csproj");
            File.WriteAllText(project, "<Project />");

            var found = WorkspaceHealthReporter.HasRestoreAssets(project, outputFilePath: null);

            Assert.False(found);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void HasRestoreAssets_finds_sdk_obj_beside_project()
    {
        var root = CreateTempRoot();
        try
        {
            var projectDir = Path.Combine(root, "src", "App");
            Directory.CreateDirectory(Path.Combine(projectDir, "obj"));
            var project = Path.Combine(projectDir, "App.csproj");
            File.WriteAllText(project, "<Project />");
            File.WriteAllText(Path.Combine(projectDir, "obj", "project.assets.json"), "{}");

            Assert.True(WorkspaceHealthReporter.HasRestoreAssets(project, outputFilePath: null));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void HasRestoreAssets_finds_arcade_artifacts_obj()
    {
        var root = CreateTempRoot();
        try
        {
            var projectDir = Path.Combine(root, "src", "Compilers", "CSharp", "Portable");
            Directory.CreateDirectory(projectDir);
            var project = Path.Combine(projectDir, "Microsoft.CodeAnalysis.CSharp.csproj");
            File.WriteAllText(project, "<Project />");
            var assetsDir = Path.Combine(root, "artifacts", "obj", "Microsoft.CodeAnalysis.CSharp");
            Directory.CreateDirectory(assetsDir);
            File.WriteAllText(Path.Combine(assetsDir, "project.assets.json"), "{}");

            Assert.True(WorkspaceHealthReporter.HasRestoreAssets(project, outputFilePath: null));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void HasRestoreAssets_finds_obj_sibling_of_output_bin()
    {
        var root = CreateTempRoot();
        try
        {
            var projectDir = Path.Combine(root, "src", "App");
            Directory.CreateDirectory(projectDir);
            var project = Path.Combine(projectDir, "App.csproj");
            File.WriteAllText(project, "<Project />");
            var assetsDir = Path.Combine(root, "custom", "obj", "App");
            Directory.CreateDirectory(assetsDir);
            File.WriteAllText(Path.Combine(assetsDir, "project.assets.json"), "{}");
            var output = Path.Combine(root, "custom", "bin", "App", "Debug", "net10.0", "App.dll");

            Assert.True(WorkspaceHealthReporter.HasRestoreAssets(project, output));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "rms-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Hosting;

namespace RoslynMcpServer.Services.Workspace;

/// <summary>Compact workspace health block for <c>load_workspace</c> responses.</summary>
public static class WorkspaceHealthReporter
{
    public static string BuildHealthSection(
        string workspacePath,
        Solution solution,
        McpToolActivationService activation,
        string? configuration = null,
        string? platform = null,
        string? targetFramework = null,
        string? buildArgs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activation);
        var fullPath = Path.GetFullPath(workspacePath);
        var workDir = WorkspaceRootResolver.ResolveDotNetWorkingDirectory(fullPath);
        var globalJson = GlobalJsonSdkReader.FindGlobalJsonPath(workDir);
        var requestedSdk = GlobalJsonSdkReader.TryGetPinnedSdkVersion(workDir);
        var registeredMsBuild = MsBuildEnvironmentInfo.SelectedMsBuildPath ?? MsBuildEnvironmentInfo.RegisteredMsBuildPath;

        var sb = new StringBuilder();
        sb.AppendLine("### Workspace health");
        sb.AppendLine($"- **Solution/project:** `{fullPath}`");
        sb.AppendLine($"- **DotNet working directory:** `{workDir}`");
        sb.AppendLine($"- **Projects loaded:** {solution.Projects.Count()}");
        sb.AppendLine(
            $"- **MSBuild Configuration:** {(string.IsNullOrWhiteSpace(configuration) ? "(SDK/workspace default)" : $"`{configuration}`")}");
        sb.AppendLine(
            $"- **MSBuild Platform:** {(string.IsNullOrWhiteSpace(platform) ? "(SDK/workspace default)" : $"`{platform}`")}");
        sb.AppendLine(
            $"- **MSBuild TargetFramework:** {(string.IsNullOrWhiteSpace(targetFramework) ? "(SDK/workspace default)" : $"`{targetFramework}`")}");
        sb.AppendLine($"- **BuildArgs:** {DotNetBuildArguments.FormatMetadata(buildArgs)}");
        sb.AppendLine($"- **global.json:** {(globalJson is null ? "(not found)" : $"`{globalJson}`")}");
        sb.AppendLine($"- **Requested SDK (global.json):** {(requestedSdk ?? "(none)")}");
        sb.AppendLine($"- **Process-wide MSBuild directory:** {(registeredMsBuild ?? "(not registered)")}");
        sb.AppendLine($"- **Restore assets:** {DescribeRestoreAssets(solution)}");
        AppendReferenceWarnings(sb, solution, cancellationToken);
        sb.AppendLine($"- **Tool profile:** `{activation.Profile}`");
        sb.AppendLine($"- **Startup tool groups:** {activation.FormatStartupGroupsMarkdown()}");
        sb.AppendLine($"- **Dynamic tool groups:** {activation.FormatDynamicGroupsMarkdown()}");
        sb.AppendLine($"- **Registered MCP tools:** {activation.CurrentToolCount} (use `get_mcp_server_info` for server assembly identity)");
        sb.AppendLine();
        sb.AppendLine(
            "> **Workflow:** Use `find_symbol_definition` for declarations, `find_usages` for symbol uses "
            + "and `search_code` for text. Build with `run_dotnet_build` and test with `run_dotnet_test`.");
        return sb.ToString().TrimEnd();
    }

    private static void AppendReferenceWarnings(StringBuilder sb, Solution solution, CancellationToken cancellationToken)
    {
        const int ExampleLimit = 5;
        var examples = new List<string>();
        var affected = 0;
        var empty = 0;
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (project.Language != LanguageNames.CSharp)
            {
                continue;
            }

            var references = project.MetadataReferences;
            var missing = MissingFromReferences(references);
            if (missing.Count == 0)
            {
                continue;
            }

            affected++;
            if (references.Count == 0)
            {
                empty++;
            }

            if (examples.Count < ExampleLimit)
            {
                var reason = references.Count == 0 ? "zero metadata references, " : "";
                examples.Add($"  - `{project.Name}` — {reason}missing {string.Join(", ", missing)}");
            }
        }

        if (affected == 0)
        {
            return;
        }

        sb.AppendLine($"- **Warning:** Missing core types in C# metadata references. Affected projects: {affected}. "
            + $"Projects with zero metadata references: {empty}. Semantic navigation and reference counts may be incomplete.");
        foreach (var example in examples)
        {
            sb.AppendLine(example);
        }

        if (affected > examples.Count)
        {
            sb.AppendLine($"  - Other affected projects: {affected - examples.Count}.");
        }

        sb.AppendLine("  Check targeting packs and restored dependencies. Inspect an affected project with "
            + "`get_project_graph`, `includeMetadataReferences=true` and `includeCompilationHealth=true`.");
    }

    private static IReadOnlyList<string> MissingFromReferences(IReadOnlyList<MetadataReference> references)
    {
        // RF-064 / RF-057: missing core types in one library can hide references in its consumers. See docs/tools.md#workspace--roslyn.
        // Probe metadata only. Requesting every project compilation here would also run source generators.
        var probe = CSharpCompilation.Create("ReferenceCheck", references: references);
        return CompilationHealthReport.MissingCoreTypes(probe);
    }

    private static string DescribeRestoreAssets(Solution solution)
    {
        var projects = solution.Projects
            .Where(p => !string.IsNullOrWhiteSpace(p.FilePath))
            .ToList();

        if (projects.Count == 0)
        {
            return "unknown (no project paths)";
        }

        var withAssets = 0;
        foreach (var project in projects)
        {
            var outputPath = project.CompilationOutputInfo.AssemblyPath ?? project.OutputFilePath;
            if (HasRestoreAssets(project.FilePath!, outputPath))
            {
                withAssets++;
            }
        }

        return withAssets == projects.Count
            ? $"ok ({withAssets}/{projects.Count} projects have project.assets.json)"
            : $"incomplete ({withAssets}/{projects.Count} — run `dotnet restore` at solution root, then `reset_workspace` + `load_workspace`)";
    }

    /// <summary>
    /// SDK projects keep <c>project.assets.json</c> under <c>obj</c> next to the project.
    /// Arcade and other redirected layouts put it under <c>artifacts/obj/&lt;ProjectName&gt;</c>
    /// or beside the <c>bin</c> folder of <paramref name="outputFilePath"/>.
    /// A missing directory is "no assets", not a failed <c>load_workspace</c>.
    /// </summary>
    internal static bool HasRestoreAssets(string projectFilePath, string? outputFilePath)
    {
        var projectDir = Path.GetDirectoryName(projectFilePath);
        if (projectDir is not null && DirectoryContainsAssets(Path.Combine(projectDir, "obj")))
        {
            return true;
        }

        if (OutputBinHasSiblingObjAssets(outputFilePath))
        {
            return true;
        }

        return ArcadeArtifactsHasAssets(projectFilePath);
    }

    private static bool DirectoryContainsAssets(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            if (File.Exists(Path.Combine(directory, "project.assets.json")))
            {
                return true;
            }

            return Directory.EnumerateFiles(directory, "project.assets.json", SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool OutputBinHasSiblingObjAssets(string? outputFilePath)
    {
        if (string.IsNullOrWhiteSpace(outputFilePath))
        {
            return false;
        }

        var current = Path.GetDirectoryName(outputFilePath);
        string? child = null;
        while (!string.IsNullOrEmpty(current))
        {
            if (string.Equals(Path.GetFileName(current), "bin", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(child))
            {
                var parent = Path.GetDirectoryName(current);
                if (parent is null)
                {
                    return false;
                }

                return DirectoryContainsAssets(Path.Combine(parent, "obj", child));
            }

            child = Path.GetFileName(current);
            var parentDir = Path.GetDirectoryName(current);
            if (string.Equals(parentDir, current, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            current = parentDir;
        }

        return false;
    }

    private static bool ArcadeArtifactsHasAssets(string projectFilePath)
    {
        var projectName = Path.GetFileNameWithoutExtension(projectFilePath);
        if (string.IsNullOrEmpty(projectName))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(projectFilePath);
        while (!string.IsNullOrEmpty(dir))
        {
            var assets = Path.Combine(dir, "artifacts", "obj", projectName, "project.assets.json");
            if (File.Exists(assets))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            dir = parent;
        }

        return false;
    }
}

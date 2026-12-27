using System.ComponentModel;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Services;
using RoslynMcpServer.Services.Workspace;

namespace RoslynMcpServer.Tools;

public sealed class WorkspaceTools
{
    private readonly SolutionManager _solutionManager;
    private readonly ILogger<WorkspaceTools> _logger;
    private readonly McpToolActivationService _activation;

    public WorkspaceTools(SolutionManager solutionManager, ILogger<WorkspaceTools> logger, McpToolActivationService activation)
    {
        _solutionManager = solutionManager;
        _logger = logger;
        _activation = activation;
    }

    [McpServerTool(Name = "load_workspace", Title = "Load C# workspace")]
    [Description(
        "Open a .sln or .slnx when C# semantic search reports no workspace, then retry the query. "
        + "A .csproj requires require-solution=false (default). With workspace-path in RoslynMcp.jsonc, the first semantic query loads it and waits. "
        + "The same path reuses the workspace unless explicit settings differ. Omitted settings persist. "
        + "Pass targetFramework for multi-targeting.")]
    public async Task<string> LoadWorkspace(
        [Description("Path to a .sln, .slnx, or .csproj file, not a directory.")]
        string workspacePath,
        [Description("MSBuild Configuration. Omit for SDK default.")]
        string? configuration = null,
        [Description("MSBuild Platform. Any CPU is normalized to AnyCPU.")]
        string? platform = null,
        [Description("MSBuild TargetFramework. Required for multi-targeting. Not inherited by run_dotnet_build.")]
        string? targetFramework = null,
        [Description("Extra arguments appended to later `dotnet build` (probe and pre-test build). Omit for none. Do not include -c, -p:Platform, -v, or --no-incremental.")]
        string? buildArgs = null,
        [Description("When true, collapse workspace warnings to category and code counts. Successful loads default to full messages. Failed loads always limit diagnostic output.")]
        bool briefOutput = false,
        [Description("When true, log per-project OutputFilePath/GeneratedFilesOutputDirectory and AnalyzerReference existence/timestamp at Information level (see tail_tool_log / read_log_tail). Default false. Diagnostic-only; not included in this tool's return value.")]
        bool logProjectOutputDiagnostics = false,
        [Description("When true, rewrite AnalyzerReferences pointing at another in-solution project's build output to a shadow copy of that project's own resolved output (fixes source generation broken by a Directory.Build.props OutputPath override, and avoids locking the real build output). Default false. Activation is session-sticky: after enablement, a cached false/omitted call preserves the active overlay and does not refresh it; reset_workspace or another load key clears it. Requires the referenced project to already have a build output on disk. Generations are content-hashed and reused on document edit without recopying. Same-identity refresh requires restarting the MCP process; reset_workspace does not unload CLR assemblies; private helper DLLs are refused. A short summary is included in this response; details go to the MCP server log.")]
        bool shadowCopyInSolutionAnalyzers = false,
        CancellationToken cancellationToken = default)
    {
        var previousSession = _solutionManager.LoadSessionId;
        string? fullPath = null;
        WorkspaceLoadPreparationResult? load = null;
        Solution solution;
        IReadOnlyList<AnalyzerReferenceShadowCopier.RewriteResult> shadowCopyResults;
        try
        {
            if (!string.IsNullOrWhiteSpace(workspacePath))
            {
                fullPath = Path.GetFullPath(workspacePath);
            }

            load = await _solutionManager.LoadAndPrepareAsync(
                    fullPath ?? workspacePath,
                    shadowCopyInSolutionAnalyzers,
                    cancellationToken,
                    configuration,
                    platform,
                    targetFramework,
                    buildArgs,
                    loadSource: WorkspaceLoadSource.ExplicitLoad)
                .ConfigureAwait(false);
            solution = load.Solution;
            shadowCopyResults = load.ShadowCopyResults;
        }
        catch (ArgumentException ex)
        {
            return Complete($"Error: {ex.Message}");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "load_workspace cancelled by client for {Path}", workspacePath);
            return Complete(WorkspaceLoadGuidance.FormatClientCancelledWorkspaceLoadMessage(workspacePath)
                + Environment.NewLine
                + MsBuildEnvironmentInfo.FormatMarkdownSection());
        }
        catch (RoslynMsBuildBuildHostException ex)
        {
            _logger.LogError(ex, "Failed to load workspace from {Path} (VS 2026 / MSBuild 18 BuildHost)", workspacePath);
            return Complete(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load workspace from {Path}", workspacePath);
            if (WorkspaceLoadGuidance.IsRoslynMsBuildBuildHostFailure(ex))
            {
                return Complete(WorkspaceLoadGuidance.FormatRoslynMsBuildBuildHostFailureMessage(workspacePath));
            }

            return Complete(WorkspaceLoadDiagnosticsReporter.FormatException(workspacePath, ex.Message));
        }

        var projects = solution.Projects.ToList();
        var projectCount = projects.Count;
        var diagnostics = load.Diagnostics
            .Select(d => WorkspaceDiagnosticFormatter.Format(d.Kind.ToString(), d.Message))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (projectCount == 0 || diagnostics.Any(WorkspaceDiagnosticFormatter.IsBlockingLoadFailure))
        {
            return Complete(WorkspaceLoadDiagnosticsReporter.FormatFailure(
                workspacePath,
                projectCount,
                load.PublishedProjectList.Solution is not null,
                diagnostics,
                GetLoadFailureGuidance(workspacePath, diagnostics, load)));
        }

        if (logProjectOutputDiagnostics)
        {
            try
            {
                ProjectOutputDiagnosticsLogger.Log(solution, _logger);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "logProjectOutputDiagnostics logging failed for {Path}", workspacePath);
            }
        }

        string? shadowCopySummary = null;
        var semanticUnavailable = load.SemanticUnavailableMessage is not null;
        if (semanticUnavailable)
        {
            shadowCopySummary = load.SemanticUnavailableMessage;
        }
        else if (shadowCopyInSolutionAnalyzers)
        {
            shadowCopySummary = load.PublicationPlan is { } plan
                ? AnalyzerShadowPublicationPlanner.FormatLoadSummary(plan, load.ExecutionObservation)
                : FormatShadowCopySummary(shadowCopyResults, load.ExecutionObservation);
            LogShadowCopyResults(shadowCopyResults);
        }
        else if (load.ShadowCopyAnalyzersEnabled)
        {
            shadowCopySummary =
                "- **Analyzer reference shadow copy:** active session overlay preserved; "
                + "false/omitted does not disable or refresh it. Use reset_workspace to disable.";
        }

        var sb = new StringBuilder();
        sb.AppendLine(
            WorkspaceHealthReporter.BuildHealthSection(
                workspacePath,
                solution,
                _activation,
                load.Configuration,
                load.Platform,
                load.TargetFramework,
                load.BuildArgs,
                cancellationToken));
        sb.AppendLine();
        if (semanticUnavailable)
        {
            sb.AppendLine($"Opened MSBuild graph. Found {projectCount} projects:");
        }
        else
        {
            sb.AppendLine($"Successfully loaded workspace. Found {projectCount} projects:");
        }

        foreach (var project in projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"- {project.Name} [{InferCompactProjectType(project)}]");
        }

        var diagnosticSection = WorkspaceLoadDiagnosticsReporter.FormatSection(diagnostics, briefOutput);
        if (!string.IsNullOrEmpty(diagnosticSection))
        {
            sb.AppendLine();
            sb.AppendLine(diagnosticSection);
        }

        if (shadowCopySummary is not null)
        {
            sb.AppendLine();
            sb.AppendLine(shadowCopySummary);
        }

        if (load.ProjectGraphStaleHint is { } hint)
        {
            sb.AppendLine().AppendLine().Append(hint);
        }

        return Complete(sb.ToString(), success: !semanticUnavailable);

        string Complete(string result, bool success = false)
        {
            // A rejected path can leave the old session intact. A physical reload may replace it even on failure.
            if (load is null
                && previousSession != Guid.Empty
                && _solutionManager.GetCurrentSolution() is { ProjectIds.Count: > 0 }
                && _solutionManager.GetLoadedWorkspacePath() is { } activePath
                && _solutionManager.LoadSessionId == previousSession
                && !_solutionManager.WorkspaceLoadInProgress)
            {
                result += Environment.NewLine + Environment.NewLine
                    + $"Active workspace: `{activePath}`. Semantic queries still target this workspace. "
                    + "Check the requested path and retry `load_workspace` before querying a different target.";
            }
            else if (load is null && !_solutionManager.WorkspaceLoadInProgress
                && _solutionManager.GetCurrentSolution() is not { ProjectIds.Count: > 0 }
                && !(_solutionManager.FileSettings.RequireSolution && WorkspaceEntryPolicy.IsDirectProject(fullPath)))
            {
                result += Environment.NewLine + Environment.NewLine
                    + "No semantic workspace is active. Correct the load error and retry `load_workspace`.";
            }

            if (load?.CacheHit == true)
            {
                result = "[Cache hit] Reused the workspace graph." + Environment.NewLine + result;
            }

            return ToolTelemetry.TraceAndReturn(
                nameof(LoadWorkspace),
                cancellationToken.IsCancellationRequested
                    ? result
                    : WorkspaceEntryPolicy.AppendWarning(result, fullPath, _solutionManager.FileSettings),
                success);
        }
    }

    private static string FormatShadowCopySummary(
        IReadOnlyList<AnalyzerReferenceShadowCopier.RewriteResult> results,
        AnalyzerExecutionObservation execution)
    {
        var sb = new StringBuilder();
        if (results.Count == 0)
        {
            sb.Append("- **Analyzer reference shadow copy:** no in-solution analyzer candidates; nothing rewritten.");
        }
        else
        {
            var applied = results.Count(r => r.Applied);
            var skipped = results.Count - applied;
            sb.Append("- **Analyzer reference shadow copy:** ").Append(applied).Append(" rewritten");
            if (skipped > 0)
            {
                sb.Append(", ").Append(skipped).Append(" skipped (see tail_tool_log for reasons)");
            }

            var stale = results.Count(r => r.StaleGeneration);
            if (stale > 0)
            {
                sb.Append(" (").Append(stale).Append(" stale-generation)");
            }

            sb.Append('.');
        }

        if (execution.Status is not AnalyzerExecutionStatus.None)
        {
            sb.AppendLine();
            sb.Append("- **Analyzer execution:** ").Append(execution.Status);
            if (!string.IsNullOrWhiteSpace(execution.Reason))
            {
                sb.Append(" — ").Append(execution.Reason);
            }

            if (!string.IsNullOrWhiteSpace(execution.Action))
            {
                sb.Append(" Action: ").Append(execution.Action).Append('.');
            }
        }

        return sb.ToString();
    }

    private void LogShadowCopyResults(IReadOnlyList<AnalyzerReferenceShadowCopier.RewriteResult> results)
    {
        foreach (var result in results)
        {
            if (result.Applied)
            {
                _logger.LogInformation(
                    "AnalyzerReferenceShadowCopy project={ProjectName} selectedProject={SelectedProjectName} reasonCode={ReasonCode} selectionBasis={SelectionBasis} originalFullPath={OriginalFullPath} originalPathState={OriginalPathState} selectedSourcePath={SelectedSourcePath} selectedSourcePathState={SelectedSourcePathState} shadowCopyPath={ShadowCopyPath} generation={GenerationId}",
                    result.ProjectName,
                    result.MatchedProjectName ?? "(none)",
                    result.ReasonCode,
                    result.SelectionBasis,
                    result.OriginalFullPath ?? "(null)",
                    result.OriginalPathState,
                    result.SelectedSourcePath ?? "(none)",
                    result.SelectedSourcePathState,
                    result.ShadowCopyPath,
                    result.GenerationId ?? "(none)");
            }
            else
            {
                _logger.LogWarning(
                    "AnalyzerReferenceShadowCopy project={ProjectName} selectedProject={SelectedProjectName} reasonCode={ReasonCode} selectionBasis={SelectionBasis} originalFullPath={OriginalFullPath} originalPathState={OriginalPathState} selectedSourcePath={SelectedSourcePath} selectedSourcePathState={SelectedSourcePathState} generation={GenerationId} skipReason={SkipReason}",
                    result.ProjectName,
                    result.MatchedProjectName ?? "(none)",
                    result.ReasonCode,
                    result.SelectionBasis,
                    result.OriginalFullPath ?? "(null)",
                    result.OriginalPathState,
                    result.SelectedSourcePath ?? "(none)",
                    result.SelectedSourcePathState,
                    result.GenerationId ?? "(none)",
                    result.SkipReason);
            }
        }
    }

    [McpServerTool(Name = "reset_workspace", Title = "Reset C# workspace")]
    [Description(
        "Disposes the in-process workspace cache. Use after building so the next load_workspace picks up generated files. "
        + "Does not restart the MCP process and does not delete published analyzer shadow generations. "
        + "Clears a lazy RoslynMcp.jsonc load as well; the next semantic tool may load again from the file if workspace-path is set.")]
    public async Task<string> ResetWorkspace(CancellationToken cancellationToken = default)
    {
        try
        {
            await _solutionManager.ClearWorkspaceAsync(cancellationToken);
            return ToolTelemetry.TraceAndReturn(
                nameof(ResetWorkspace),
                "Workspace cleared. Call load_workspace again with your .sln, .slnx, or .csproj path.");
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(ResetWorkspace), "Reset was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ResetWorkspace failed");
            return ToolTelemetry.TraceFailureAndReturn(nameof(ResetWorkspace), $"Failed to reset workspace: {ex.Message}");
        }
    }

    private static string? GetLoadFailureGuidance(
        string workspacePath,
        IReadOnlyList<string> diagnostics,
        WorkspaceLoadPreparationResult load)
    {
        if (diagnostics.Any(WorkspaceDiagnosticFormatter.IsMissingTargetFrameworkEvaluation))
        {
            return WorkspaceLoadGuidance.FormatMissingTargetFrameworkWorkspaceLoadMessage(
                workspacePath,
                diagnostics,
                load.Configuration,
                load.Platform);
        }

        if (diagnostics.Any(WorkspaceDiagnosticFormatter.IsMissingCompileTarget))
        {
            return WorkspaceLoadGuidance.FormatMissingCompileTargetWorkspaceLoadMessage(
                workspacePath,
                diagnostics,
                load.Configuration,
                load.Platform,
                load.TargetFramework);
        }

        if (diagnostics.Any(WorkspaceLoadGuidance.IsRoslynMsBuildBuildHostFailure))
        {
            return WorkspaceLoadGuidance.FormatRoslynMsBuildBuildHostFailureMessage(workspacePath);
        }

        return null;
    }

    private static string InferCompactProjectType(Project project)
    {
        var references = project.MetadataReferences
            .OfType<PortableExecutableReference>()
            .Select(r => r.Display ?? string.Empty)
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .ToArray();

        if (ContainsAny(references, "xunit", "nunit", "mstest", "microsoft.net.test.sdk")
            || ContainsAny(project.AssemblyName, ".tests", "tests"))
        {
            return "Test";
        }

        if (ContainsAny(references, "microsoft.aspnetcore.app"))
        {
            return "Web API";
        }

        if (ContainsAny(references, "microsoft.extensions.hosting"))
        {
            return "Worker";
        }

        return "Library";
    }

    private static bool ContainsAny(IEnumerable<string> values, params string[] markers)
    {
        foreach (var value in values)
        {
            if (ContainsAny(value, markers))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAny(string? value, params string[] markers)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var marker in markers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

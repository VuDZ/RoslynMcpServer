using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Services;
using RoslynMcpServer.Services.Testing.Baseline.Models;
using RoslynMcpServer.Services.Testing.Models;
using RoslynMcpServer.Services.Testing.Narrowing;
using RoslynMcpServer.Services.Testing.Narrowing.Models;

namespace RoslynMcpServer.Tools;

public sealed class TestTools
{
    private const string IncludeFullOutputDescription =
        "Include failed-test stdout/stderr up to 100000 chars per stream. Otherwise use maxOutputChars.";

    private const string MaxOutputCharsDescription =
        "Stdout chars per failure, max 100000. Zero uses 2500 (head/tail) or 100000 with includeFullOutput. Stderr scales too.";

    private const string DllRouteSentence =
        " With `binariesPath`, `buildPolicy` selects a solution-target build, then `dotnet test --no-build` on that DLL.";

    private const string NoBuildOmitFalseDescription =
        "Skip the pre-test build. Omit means false. On the DLL route, false means `always` and true means `never`; do not pass this together with `buildPolicy`.";

    private const string FilterNoBuildDescription =
        "Skip build. Omit skips only with explicit/inherited configuration. For DLLs, false=always and true=never. Use noBuild or buildPolicy.";

    private const string BuildPolicyDescription =
        "Requires binariesPath. auto (default), always, or never. never requires a current build. Omit noBuild.";

    private const string BinariesPathDescription =
        "Directory containing AssemblyName.dll. Requires a loaded .sln/.slnx and a .csproj workspacePath.";

    /// <summary>Historical omit of <c>noBuild</c> on the non-DLL route: rebuild.</summary>
    private const bool DotNetTestOmitSkipsRebuild = false;

    /// <summary>Historical omit of <c>noBuild</c> on the non-DLL route: rebuild.</summary>
    private const bool SpecificTestOmitSkipsRebuild = false;

    /// <summary>The filtered route skips the build on omission when a configuration is known.</summary>
    private const bool FilterTestOmitSkipsRebuild = true;

    public TestTools(SolutionManager solutionManager, ILogger<TestTools> logger)
        : this(solutionManager, logger, cliRunner: null)
    {
    }

    internal TestTools(SolutionManager solutionManager, ILogger<TestTools> logger, TestDllEnsure.Runner? cliRunner)
    {
        _solutionManager = solutionManager;
        _logger = logger;
        _cliRunner = cliRunner;
        _impactRunner = new(solutionManager.Baseline.Assemblies, new DotNetTestExecutor(CliRunner(progress: null)), logger);
    }

    [McpServerTool(Name = "estimate_affected_tests", Title = "Estimate affected tests", ReadOnly = false)]
    [Description(
        "Rapid test impact analysis (approximate). Estimates tests affected by changes since load: changed/new tests by name, "
        + "whole-project selections narrowed by compiled type changes when the assemblies are current. "
        + "If source baseline capture is still in progress, retry the request after it completes. "
        + "A hint, not a guarantee: string/configuration lookups and process launches can hide tests; extra tests may be included. "
        + "run=true builds projects in order, then tests in parallel without rebuilding. maxParallelProjects=1 keeps per-project build and test order. "
        + "Never replaces the full test suite or CI before accepting or committing. Requires load_workspace.")]
    public async Task<string> EstimateAffectedTests(
        [Description("List changed members and compiled types, test classes by depth, and selected tests for project-level plans. Default false.")]
        bool includeDetails = false,
        [Description("Build each selected test project, narrow from the fresh outputs, and run selected tests. Default false estimates only.")]
        bool run = false,
        [Description("Timeout in seconds for each build or test process. 0 disables timeout.")]
        int timeoutSeconds = DotNetCliRunner.DefaultTimeoutSeconds,
        [Description("Cumulative depth: changed (changed test classes), direct (code references), di (framework/DI discovery), or all (also assembly loads by name, default).")]
        string depth = "all",
        [Description("With run=true, maximum concurrent test projects. 0 selects half the logical processors (at least one). Use 1 when projects share a port, file, or database.")]
        int maxParallelProjects = 0,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(EstimateAffectedTests);
        var selectedDepth = TestImpactDepth.Parse(depth);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selectedDepth is not { } stage)
            {
                return Finish("Invalid depth. Expected one of: " + TestImpactDepth.Allowed + ".");
            }
            if (run && maxParallelProjects < 0)
            {
                return Finish("Invalid maxParallelProjects. Expected a non-negative integer.");
            }

            var context = await _solutionManager.GetTestImpactContextAfterDiskSyncAsync(cancellationToken).ConfigureAwait(false);
            if (context is null)
            {
                return Finish(_solutionManager.FormatNoPublishedSolutionMessage("No workspace loaded."));
            }
            if (context.InputMap is not { } inputMap)
            {
                return Finish("Not covered: no loaded input map is available; reload required.");
            }

            // An unfinished baseline would widen the plan using unrelated documents as unknown edits.
            // See docs/archive/readme-demo-defects/validation.md#d-01-незавершённый-baseline-попадает-в-счётчик-изменений.
            var pending = context.Baseline.Documents.Count(document => document.Status == BaselineDocumentStatus.Pending);
            if (pending > 0)
            {
                return Finish($"Source baseline capture is in progress ({pending} pending document(s)). "
                    + "Retry `estimate_affected_tests` after capture completes.");
            }

            var solution = context.Solution;
            var estimate = await TestImpactEstimator.EstimateAsync(
                solution, inputMap, context.Baseline, context.WorkspacePath,
                context.ProjectGraphStale, context.ProjectGraphStaleFromGraphFile,
                includeTriviaChanges: run, cancellationToken).ConfigureAwait(false);
            var execution = run
                ? await _impactRunner.RunAsync(context, estimate, stage, timeoutSeconds, maxParallelProjects, cancellationToken)
                    .ConfigureAwait(false)
                : (Projects: null, Degree: 0);
            var runs = execution.Projects;
            var narrowing = runs is null
                ? await TestClassNarrower.NarrowAsync(solution, estimate, _solutionManager.Baseline.Assemblies, cancellationToken)
                    .ConfigureAwait(false)
                : TestNarrowingResult.Empty;
            var state = _solutionManager.WithDiskSyncNotes(TestImpactDepth.State(stage));
            if (runs is not null)
            {
                var mode = execution.Degree switch
                {
                    0 => "no test projects to run.",
                    1 => "sequential (limit 1 project).",
                    _ => $"parallel (limit {execution.Degree} projects).",
                };
                state += Environment.NewLine + $"Test execution: {mode}";
            }
            var body = TestImpactFormatter.Format(solution, estimate, narrowing, stage, includeDetails, runs,
                state);
            var succeeded = !estimate.Impact.RequiresReload
                && estimate.NotCovered.Count == 0
                && (runs is null || runs.Values.All(project => project.Execution.Outcome == TestProcessOutcome.Passed));
            return ToolTelemetry.TraceAndReturn(toolName, body, success: succeeded);
        }
        catch (OperationCanceledException)
        {
            return Finish("`estimate_affected_tests` was cancelled.");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "EstimateAffectedTests failed");
            return Finish("Failed to estimate affected tests: " + exception.Message);
        }

        string Finish(string body) => ToolTelemetry.TraceFailureAndReturn(toolName, TestImpactFormatter.FormatEarlyResponse(
            _solutionManager.WithDiskSyncNotes(body),
            selectedDepth is { } stage ? TestImpactDepth.State(stage) : null,
            run));
    }

    [McpServerTool(Name = "run_dotnet_test", Title = "Run dotnet test")]
    [Description(
        "Runs dotnet test on a project, solution, or test directory. Reports TRX totals. "
        + "Prefer run_specific_test for one class or method. Omit configuration/platform to inherit load_workspace. Pre-test `dotnet build` also inherits load_workspace `buildArgs`."
        + DllRouteSentence)]
    public Task<string> RunDotNetTest(
        [Description("Path to a .csproj, .sln, .slnx, .slnf, or test project directory. Directories are allowed unlike run_dotnet_build.")]
        string workspacePath,
        [Description("Process timeout in seconds. 0 disables timeout.")]
        int timeoutSeconds = DotNetCliRunner.DefaultTimeoutSeconds,
        [Description(NoBuildOmitFalseDescription)]
        bool? noBuild = null,
        [Description(BuildPolicyDescription)]
        string? buildPolicy = null,
        [Description("Skip NuGet restore.")]
        bool noRestore = false,
        [Description("MSBuild Configuration. Omit to inherit load_workspace.")]
        string? configuration = null,
        [Description("MSBuild Platform. Omit to inherit load_workspace.")]
        string? platform = null,
        [Description(BinariesPathDescription)]
        string? binariesPath = null,
        [Description(IncludeFullOutputDescription)]
        bool includeFullOutput = false,
        [Description(MaxOutputCharsDescription)]
        int maxOutputChars = 0,
        [Description(DiagnosticReportAttachment.ReportCursorParameterDescription)]
        string? reportCursor = null,
        [Description(BuildOutputReport.WarningsParameterDescription)]
        bool includeBuildWarnings = false,
        [Description(TestRunEnvironment.Description)]
        IReadOnlyDictionary<string, string>? environment = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteDotnetTestAsync(
            nameof(RunDotNetTest),
            workspacePath,
            filter: null,
            filterDescription: null,
            requireFilterMatch: false,
            timeoutSeconds,
            noBuild,
            buildPolicy,
            DotNetTestOmitSkipsRebuild,
            noRestore,
            configuration,
            platform,
            binariesPath,
            includeFullOutput,
            maxOutputChars,
            reportCursor,
            includeBuildWarnings,
            environment,
            progress,
            cancellationToken);
    }

    [McpServerTool(Name = "run_specific_test", Title = "Run a filtered dotnet test")]
    [Description(
        "Runs dotnet test filtered to one class and/or method. Reports TRX totals. "
        + "Builds a VSTest-safe filter internally; do not use execute_dotnet_command."
        + DllRouteSentence)]
    public async Task<string> RunSpecificTest(
        [Description("Path to a .csproj, .sln, .slnx, .slnf, or test project directory.")]
        string workspacePath,
        [Description("Test class name, simple or fully qualified.")]
        string? className = null,
        [Description("Test method name.")]
        string? methodName = null,
        [Description("Process timeout in seconds. 0 disables timeout.")]
        int timeoutSeconds = DotNetCliRunner.DefaultTimeoutSeconds,
        [Description(NoBuildOmitFalseDescription)]
        bool? noBuild = null,
        [Description(BuildPolicyDescription)]
        string? buildPolicy = null,
        [Description("Skip NuGet restore.")]
        bool noRestore = false,
        [Description("MSBuild Configuration. Omit to inherit load_workspace.")]
        string? configuration = null,
        [Description("MSBuild Platform. Omit to inherit load_workspace.")]
        string? platform = null,
        [Description(BinariesPathDescription)]
        string? binariesPath = null,
        [Description(IncludeFullOutputDescription)]
        bool includeFullOutput = false,
        [Description(MaxOutputCharsDescription)]
        int maxOutputChars = 0,
        [Description(DiagnosticReportAttachment.ReportCursorParameterDescription)]
        string? reportCursor = null,
        [Description(BuildOutputReport.WarningsParameterDescription)]
        bool includeBuildWarnings = false,
        [Description(TestRunEnvironment.Description)]
        IReadOnlyDictionary<string, string>? environment = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(RunSpecificTest);

        try
        {
            if (!string.IsNullOrWhiteSpace(reportCursor))
            {
                var chunk = DiagnosticReportStore.TryTakeChunk(reportCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    DiagnosticReportAttachment.FormatChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (string.IsNullOrWhiteSpace(className) && string.IsNullOrWhiteSpace(methodName))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    "Error: provide at least one of `className` or `methodName`.");
            }

            var solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false);
            (string filter, string description) filterAndDescription;
            if (solution is null)
            {
                filterAndDescription = await TestFilterHelper.BuildFilterAsync(
                    solution: null, className, methodName, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                filterAndDescription = (await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                    sol => TestFilterHelper.BuildFilterAsync(sol, className, methodName, cancellationToken),
                    () => _solutionManager.GetSanitizedPublishedSolution(),
                    solution,
                    cancellationToken).ConfigureAwait(false)).Value;
            }

            var (filter, description) = filterAndDescription;

            var result = await ExecuteDotnetTestAsync(
                    toolName,
                    workspacePath,
                    filter,
                    description,
                    requireFilterMatch: true,
                    timeoutSeconds,
                    noBuild,
                    buildPolicy,
                    SpecificTestOmitSkipsRebuild,
                    noRestore,
                    configuration,
                    platform,
                    binariesPath,
                    includeFullOutput,
                    maxOutputChars,
                    reportCursor: null,
                    includeBuildWarnings,
                    environment,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            return _solutionManager.WithDiskSyncNotes(result);
        }
        catch (OperationCanceledException)
        {
            return _solutionManager.WithDiskSyncNotes(ToolTelemetry.TraceFailureAndReturn(
                toolName,
                "`run_specific_test` was cancelled." + Environment.NewLine + Environment.NewLine
                + DotNetCliRunner.FormatHangHints(timedOut: false, cancelled: true)));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RunSpecificTest failed for {WorkspacePath}", workspacePath);
            return _solutionManager.WithDiskSyncNotes(
                ToolTelemetry.TraceFailureAndReturn(toolName, $"Failed to run specific test: {ex.Message}"));
        }
    }

    [McpServerTool(Name = "run_test_by_filter", Title = "Run tests by VSTest filter")]
    [Description(
        "Runs dotnet test with a raw VSTest --filter. Reports TRX totals. "
        + "Prefer run_specific_test for one class or method. Omit configuration/platform to inherit load_workspace."
        + DllRouteSentence)]
    public Task<string> RunTestByFilter(
        [Description("Path to a .csproj, .sln, .slnx, .slnf, or test project directory.")]
        string workspacePath,
        [Description("VSTest --filter string, passed through (e.g. FullyQualifiedName~MyClass).")]
        string filter,
        [Description("Process timeout in seconds. 0 disables timeout.")]
        int timeoutSeconds = DotNetCliRunner.DefaultTimeoutSeconds,
        [Description(FilterNoBuildDescription)]
        bool? noBuild = null,
        [Description(BuildPolicyDescription)]
        string? buildPolicy = null,
        [Description("Skip NuGet restore.")]
        bool noRestore = false,
        [Description("MSBuild Configuration. Omit to inherit load_workspace.")]
        string? configuration = null,
        [Description("MSBuild Platform. Omit to inherit load_workspace.")]
        string? platform = null,
        [Description(BinariesPathDescription)]
        string? binariesPath = null,
        [Description(IncludeFullOutputDescription)]
        bool includeFullOutput = false,
        [Description(MaxOutputCharsDescription)]
        int maxOutputChars = 0,
        [Description(DiagnosticReportAttachment.ReportCursorParameterDescription)]
        string? reportCursor = null,
        [Description(BuildOutputReport.WarningsParameterDescription)]
        bool includeBuildWarnings = false,
        [Description(TestRunEnvironment.Description)]
        IReadOnlyDictionary<string, string>? environment = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(reportCursor))
        {
            var chunk = DiagnosticReportStore.TryTakeChunk(reportCursor);
            return Task.FromResult(
                ToolTelemetry.TraceAndReturn(
                    nameof(RunTestByFilter),
                    DiagnosticReportAttachment.FormatChunkResponse(chunk),
                    success: chunk.Ok));
        }

        if (string.IsNullOrWhiteSpace(filter))
        {
            return Task.FromResult(
                ToolTelemetry.TraceFailureAndReturn(
                    nameof(RunTestByFilter),
                    "Error: `filter` is empty."));
        }

        return ExecuteDotnetTestAsync(
            nameof(RunTestByFilter),
            workspacePath,
            filter.Trim(),
            "Caller-supplied VSTest filter",
            requireFilterMatch: false,
            timeoutSeconds,
            noBuild,
            buildPolicy,
            FilterTestOmitSkipsRebuild,
            noRestore,
            configuration,
            platform,
            binariesPath,
            includeFullOutput,
            maxOutputChars,
            reportCursor: null,
            includeBuildWarnings,
            environment,
            progress,
            cancellationToken);
    }

    [McpServerTool(Name = "get_test_list", Title = "List tests in workspace")]
    [Description(
        "Returns JSON list of test methods from the loaded workspace. Requires load_workspace. "
        + "Optional projectName and nameContains filter before maxResults.")]
    public async Task<string> GetTestList(
        [Description("Maximum tests to return.")] int maxResults = 200,
        [Description("Limit discovery to this Roslyn project (name, file name, or assembly).")]
        string? projectName = null,
        [Description("Case-insensitive substring of the test FQN (namespace, class, method).")]
        string? nameContains = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(GetTestList);
        try
        {
            var solution = await _solutionManager.GetPublishedSolutionAfterDiskSyncAsync(cancellationToken).ConfigureAwait(false);
            if (solution is null)
            {
                return Finish(_solutionManager.FormatNoPublishedSolutionMessage("No workspace loaded."), success: false);
            }

            var listed = await TestDiscoveryHelper.ListTestsJsonAsync(
                    solution, maxResults, projectName, nameContains, cancellationToken)
                .ConfigureAwait(false);
            if (!listed.Success)
            {
                return Finish(listed.Payload, success: false);
            }

            var json = listed.Payload;
            var loadedPath = _solutionManager.GetLoadedWorkspacePath();
            if (IsEmptyTestListPayload(json))
            {
                // Filters only explain an empty result when the workspace did find test methods.
                // With zero methods found, the filter advice is misleading — the workspace scope is
                // the real signal.
                var guidance = listed.FiltersApplied && listed.TotalTestMethodsFound > 0
                    ? WorkspaceLoadGuidance.FormatFilteredTestListEmptyMessage(
                        loadedPath, projectName, nameContains, listed.TotalTestMethodsFound)
                    : WorkspaceLoadGuidance.FormatEmptyTestListMessage(
                        loadedPath,
                        solution.ProjectIds.Count,
                        projectName,
                        nameContains);
                return Finish(guidance + Environment.NewLine + Environment.NewLine + "```json\n" + json + "\n```");
            }

            var header = string.IsNullOrWhiteSpace(loadedPath)
                ? null
                : $"Loaded workspace: `{loadedPath}` ({solution.ProjectIds.Count} projects).";
            var body = header is null
                ? "```json\n" + json + "\n```"
                : header + Environment.NewLine + Environment.NewLine + "```json\n" + json + "\n```";
            return Finish(body);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`get_test_list` was cancelled by the MCP host.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetTestList failed");
            return ToolTelemetry.TraceFailureAndReturn(toolName, $"Failed: {ex.Message}");
        }

        string Finish(string payload, bool success = true) =>
            ToolTelemetry.TraceAndReturn(toolName, _solutionManager.WithDiskSyncNotes(payload), success);
    }

    private static bool IsEmptyTestListPayload(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("count", out var count)
                   && count.ValueKind == System.Text.Json.JsonValueKind.Number
                   && count.GetInt32() == 0;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    [McpServerTool(Name = "generate_test_method_stub", Title = "Generate test method stub")]
    [Description("Inserts a test method stub into a test class. Writes the file. Requires load_workspace.")]
    public async Task<string> GenerateTestMethodStub(
        [Description("Path to the test .cs file.")] string filePath,
        [Description("Test class that will receive the stub.")] string className,
        [Description("New test method name.")] string methodName,
        [Description("xunit (default), nunit, or mstest.")] string? testFramework = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(GenerateTestMethodStub);
        try
        {
            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Document not in workspace: `{fullPath}`.");
            }

            var baseSolution = document.Project.Solution;
            var newDocument = await TestDiscoveryHelper.GenerateTestMethodStubAsync(
                document, className, methodName, testFramework, cancellationToken).ConfigureAwait(false);
            var write = await _solutionManager.ApplySolutionChangesToDiskAsync(
                baseSolution, newDocument.Project.Solution, cancellationToken).ConfigureAwait(false);
            if (!write.IsFullSuccess)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, write.FormatAdapterMessage($"Added test stub `{methodName}` to `{className}`."));
            }

            return ToolTelemetry.TraceAndReturn(
                toolName,
                $"Added test stub `{methodName}` to `{className}`. Files touched: {write.SavedPaths.Count}.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GenerateTestMethodStub failed");
            return ToolTelemetry.TraceFailureAndReturn(toolName, $"Failed: {ex.Message}");
        }
    }

    private async Task<string> ExecuteDotnetTestAsync(
        string toolName,
        string workspacePath,
        string? filter,
        string? filterDescription,
        bool requireFilterMatch,
        int timeoutSeconds,
        bool? noBuild,
        string? buildPolicy,
        bool omittedNoBuildSkipsRebuild,
        bool noRestore,
        string? configuration,
        string? platform,
        string? binariesPath,
        bool includeFullOutput,
        int maxOutputChars,
        string? reportCursor,
        bool includeBuildWarnings,
        IReadOnlyDictionary<string, string>? environment,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(reportCursor))
            {
                var chunk = DiagnosticReportStore.TryTakeChunk(reportCursor);
                return ToolTelemetry.TraceAndReturn(
                    toolName,
                    DiagnosticReportAttachment.FormatChunkResponse(chunk),
                    success: chunk.Ok);
            }

            var environmentError = TestRunEnvironment.Validate(
                environment, Environment.GetEnvironmentVariable(TestRunEnvironment.AllowlistVariable), out var testEnvironment);
            if (environmentError is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, environmentError);
            }

            var route = TestBuildRoute.Resolve(
                dllRoute: !string.IsNullOrWhiteSpace(binariesPath),
                buildPolicy,
                noBuild,
                omittedNoBuildSkipsRebuild
                    && (!string.IsNullOrWhiteSpace(configuration) || !string.IsNullOrWhiteSpace(_solutionManager.LoadedConfiguration)));
            if (route.Error is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, route.Error);
            }

            if (maxOutputChars < 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: `maxOutputChars` must be >= 0.");
            }

            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, "Error: `workspacePath` is empty.");
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(workspacePath);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Path not found: `{fullPath}`");
            }

            if (File.Exists(fullPath) && WorkspaceInputPath.Classify(fullPath) == WorkspaceInputKind.Unknown)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"When passing a file, it must be a `.csproj`, `.sln`, `.slnx`, or `.slnf`: `{fullPath}`");
            }

            var workDir = File.Exists(fullPath)
                ? WorkspaceRootResolver.ResolveDotNetWorkingDirectory(fullPath)
                : WorkspaceRootResolver.FindDirectoryContainingGlobalJson(fullPath) ?? fullPath;

            var targetPath = File.Exists(fullPath)
                ? fullPath
                : WorkspaceRootResolver.FindSolutionOrProjectInDirectory(fullPath) ?? fullPath;

            var projectSettings = route.DllRoute ? null : TestProjectSettings.TryResolve(
                _solutionManager.GetLoadedWorkspacePath(),
                targetPath,
                _solutionManager.LoadedConfiguration,
                _solutionManager.LoadedPlatformRaw);
            string? effectiveConfiguration;
            try
            {
                effectiveConfiguration = DotNetConfigurationArguments.Coalesce(
                    configuration,
                    projectSettings?.Configuration ?? _solutionManager.LoadedConfiguration,
                    nameof(configuration));
            }
            catch (ArgumentException ex)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: {ex.Message}");
            }

            if (route.DllRoute)
            {
                return await ExecuteDllTestsAsync(
                        toolName,
                        targetPath,
                        workDir,
                        filter,
                        filterDescription,
                        requireFilterMatch,
                        timeoutSeconds,
                        noRestore,
                        effectiveConfiguration,
                        platform,
                        binariesPath!,
                        route.Policy,
                        includeFullOutput,
                        maxOutputChars,
                        includeBuildWarnings,
                        testEnvironment,
                        progress,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            string? effectivePlatform;
            try
            {
                effectivePlatform = DotNetConfigurationArguments.CoalescePlatformForTarget(
                    platform,
                    _solutionManager.LoadedPlatformRaw,
                    projectSettings?.Platform ?? _solutionManager.LoadedPlatform,
                    targetPath);
            }
            catch (ArgumentException ex)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: {ex.Message}");
            }

            if (SolutionFilterPath.FindMissingBackingSolutionError(targetPath) is { } filterError)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, filterError);
            }

            DotNetTestArguments.CliPlan plan;
            try
            {
                plan = DotNetTestArguments.BuildPlan(
                    targetPath,
                    filter,
                    route.NoBuild,
                    noRestore,
                    effectiveConfiguration,
                    effectivePlatform,
                    _solutionManager.LoadedBuildArgs);
                if (projectSettings is not null)
                {
                    plan = projectSettings.ApplySolutionDirectory(plan);
                }
            }
            catch (ArgumentException ex)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: {ex.Message}");
            }

            var preTestBuildMeta = plan.IncludesPreTestBuild
                ? "yes (`dotnet build` then `dotnet test --no-build`)"
                : "skipped (`noBuild=true`)";
            var extraMeta =
                $"- **Configuration:** {(string.IsNullOrWhiteSpace(effectiveConfiguration) ? "(SDK/solution default)" : effectiveConfiguration)}"
                + Environment.NewLine
                + $"- **Platform:** {(string.IsNullOrWhiteSpace(effectivePlatform) ? "(SDK/solution default)" : effectivePlatform)}"
                + Environment.NewLine
                + $"- **BuildArgs:** {DotNetBuildArguments.FormatMetadata(_solutionManager.LoadedBuildArgs)}"
                + Environment.NewLine
                + $"- **PreTestBuild:** {preTestBuildMeta}";

            var outputOptions = new TestOutputReportOptions(includeFullOutput, maxOutputChars);
            extraMeta += Environment.NewLine + outputOptions.FormatMetadata();

            TimeSpan? timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null;
            var cliProgress = McpToolProgressReporter.TryCreate(progress);
            var runner = CliRunner(cliProgress, testEnvironment);
            if (route.NoBuild && _cliRunner is null && WorkspaceInputPath.Classify(targetPath) != WorkspaceInputKind.Unknown)
            {
                var started = Stopwatch.GetTimestamp();
                var dotnet = DotNetHostResolver.ResolveDotNetExecutable();
                var probeLimit = timeout is { } finite && finite < DotNetSdkResolver.DefaultTimeout
                    ? finite
                    : DotNetSdkResolver.DefaultTimeout;
                var sdk = await DotNetSdkResolver.ResolveAsync(dotnet, workDir, probeLimit, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var missingOutput = DotNetTestArguments.RemainingTimeout(timeout, Stopwatch.GetElapsedTime(started)) == TimeSpan.Zero
                    ? null
                    : TestOutputPreflight.FindMissing(
                        targetPath,
                        workDir,
                        effectiveConfiguration,
                        effectivePlatform,
                        projectSettings?.SolutionDirectory,
                        sdk,
                        cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                timeout = DotNetTestArguments.RemainingTimeout(timeout, Stopwatch.GetElapsedTime(started));
                if (timeout == TimeSpan.Zero)
                {
                    var details = $"- **WorkingDirectory:** `{workDir}`" + Environment.NewLine
                        + "- Test preparation exhausted `timeoutSeconds` before `dotnet test` could start.";
                    return ToolTelemetry.TraceFailureAndReturn(toolName, FormatTestTimeout(details, extraMeta, string.Empty));
                }

                if (missingOutput is { } missing)
                {
                    var message = TestAssemblyPathResolver.FormatAssemblyNotFound(missing.AssemblyPath, afterSolutionTargetBuild: false)
                        + $" Tests were not started. Configuration: `{missing.Configuration}`, platform: `{missing.Platform}`.";
                    if (missing.SolutionConfiguration is { } solutionConfiguration)
                    {
                        message += $" Solution configuration: `{solutionConfiguration}`.";
                    }
                    if (missing.Framework.Length != 0)
                    {
                        message += $" Target framework: `{missing.Framework}`.";
                    }

                    return ToolTelemetry.TraceFailureAndReturn(toolName, message
                        + " Pass `noBuild=false` or use a configuration with a built test assembly.");
                }

                runner = (arguments, _, remaining, previousExit, token) =>
                {
                    CliProgressStep.ReportStarted(cliProgress, CliProgressStep.TestStage, previousExit);
                    return DotNetCliRunner.RunWithSdkAsync(dotnet, arguments, workDir, sdk, remaining,
                        CliProgressStep.Watch(cliProgress, CliProgressStep.TestStage, previousExit), testEnvironment, token);
                };
            }

            var execution = await new DotNetTestExecutor(runner).ExecuteAsync(
                plan, workDir, timeout, timeoutPerProcess: false, cancellationToken).ConfigureAwait(false);
            if (execution.Outcome == TestProcessOutcome.Cancelled
                || execution.Outcome == TestProcessOutcome.NotRun && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            var buildOutput = string.Empty;
            if (execution.BuildRun is { } buildRun)
            {
                buildOutput = buildRun.CombinedOutput;
                if (buildRun.TimedOut || buildRun.ExitCode != 0)
                {
                    var buildReport = BuildOutputReport.Format(
                        buildOutput,
                        buildRun.ExitCode,
                        buildRun.RunMetadata + Environment.NewLine + extraMeta,
                        includeBuildWarnings,
                        subject: "Pre-test build",
                        timedOut: buildRun.TimedOut);
                    return ToolTelemetry.TraceFailureAndReturn(
                        toolName,
                        "Tests were not started because the pre-test build did not succeed."
                        + Environment.NewLine + Environment.NewLine + buildReport);
                }

                if (execution.TestRun is null)
                {
                    var exhausted = new StringBuilder();
                    exhausted.AppendLine("## Test run timed out");
                    exhausted.AppendLine();
                    exhausted.AppendLine(
                        "Pre-test `dotnet build` succeeded, but no time remained in `timeoutSeconds` to start `dotnet test`.");
                    exhausted.AppendLine();
                    exhausted.AppendLine("### Execution context");
                    exhausted.AppendLine(buildRun.RunMetadata);
                    exhausted.AppendLine(extraMeta);
                    exhausted.AppendLine();
                    exhausted.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: true, cancelled: false));
                    var exhaustedText = exhausted.ToString().TrimEnd();
                    return ToolTelemetry.TraceFailureAndReturn(
                        toolName,
                        includeBuildWarnings ? AppendBuildWarnings(exhaustedText, buildOutput) : exhaustedText);
                }

            }

            var run = execution.TestRun!;

            if (run.TimedOut)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName, FormatTestTimeout(run.RunMetadata, extraMeta, run.CombinedOutput));
            }

            var results = execution.Trx!;
            var succeeded = results.Outcome == TestProcessOutcome.Passed;
            var markdown = VstestOutputParser.BuildTrxMarkdownReport(
                results,
                run.ExitCode,
                run.CombinedOutput,
                filter,
                filterDescription,
                outputOptions);

            if (requireFilterMatch && results.NoFilterMatches)
            {
                var agentHint = WorkspaceLoadGuidance.FormatNoMatchingTestsAgentHint(
                    _solutionManager.GetLoadedWorkspacePath(),
                    filterDescription,
                    targetPath);
                markdown = markdown + Environment.NewLine + Environment.NewLine + agentHint;
            }

            string finalMarkdown;
            if (run.ExitCode != 0 && results.Summary is null && results.BuildError is null
                && VstestOutputParser.IsSilentUnparsedFailure(run.CombinedOutput))
            {
                var sb = new StringBuilder();
                sb.AppendLine(markdown);
                sb.AppendLine();
                sb.AppendLine("### Silent / unparsed failure hints");
                sb.AppendLine(
                    "Exit code ≠ 0 but no clear VSTest summary or MSBuild/NU diagnostics were parsed "
                    + "(common after hung restore or locked `obj`).");
                sb.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: false, cancelled: false));
                sb.AppendLine();
                sb.AppendLine("### Execution context");
                sb.AppendLine(run.RunMetadata);
                sb.AppendLine(extraMeta);
                finalMarkdown = sb.ToString().TrimEnd();
            }
            else
            {
                finalMarkdown = markdown;
                if (!succeeded)
                {
                    finalMarkdown += Environment.NewLine + Environment.NewLine + "### Execution context"
                        + Environment.NewLine + run.RunMetadata + Environment.NewLine + extraMeta;
                }
            }

            if (includeBuildWarnings)
            {
                finalMarkdown = AppendBuildWarnings(finalMarkdown, buildOutput);
            }

            var shouldStore = DiagnosticReportAttachment.ClientResponseHasTruncatedExcerpt(finalMarkdown)
                              || DiagnosticReportAttachment.IsPartialOrUnparsedTestStatus(finalMarkdown);
            finalMarkdown = DiagnosticReportAttachment.AttachToResponse(
                finalMarkdown,
                CombineBuildAndTestOutput(buildOutput, run.CombinedOutput),
                shouldStore);
            return ToolTelemetry.TraceAndReturn(toolName, finalMarkdown, success: succeeded);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                "`dotnet test` was cancelled." + Environment.NewLine + Environment.NewLine
                + DotNetCliRunner.FormatHangHints(timedOut: false, cancelled: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{ToolName} failed for {WorkspacePath}", toolName, workspacePath);
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                $"Failed to run `dotnet test`: {ex.Message}");
        }
    }

    private async Task<string> ExecuteDllTestsAsync(
        string toolName,
        string targetCsprojPath,
        string testWorkingDirectory,
        string? filter,
        string? filterDescription,
        bool requireFilterMatch,
        int timeoutSeconds,
        bool noRestore,
        string? configuration,
        string? platform,
        string binariesPath,
        TestBuildPolicy policy,
        bool includeFullOutput,
        int maxOutputChars,
        bool includeBuildWarnings,
        TestRunEnvironment? testEnvironment,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        if (WorkspaceInputPath.Classify(targetCsprojPath) == WorkspaceInputKind.SolutionFilter)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, TestAssemblyPathResolver.FilterTargetError);
        }

        var resolvedBinariesPath = _solutionManager.ResolvePathAgainstWorkspace(binariesPath);
        var loadedWorkspacePath = _solutionManager.GetLoadedWorkspacePath();
        var solution = await _solutionManager.GetPublishedSolutionAfterDiskSyncAsync(cancellationToken)
            .ConfigureAwait(false);
        var projects = solution?.Projects ?? Enumerable.Empty<Project>();
        var matchCount = 0;
        ProjectId? projectId = null;
        var hints = new List<TestAssemblyPathResolver.ProjectHint>();
        foreach (var project in projects)
        {
            hints.Add(new TestAssemblyPathResolver.ProjectHint(project.FilePath, project.AssemblyName));
            if (!SameProjectPath(project.FilePath, targetCsprojPath))
            {
                continue;
            }

            matchCount++;
            projectId = project.Id;
        }

        if (matchCount > 1)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                "Error: `workspacePath` matches more than one project in the loaded workspace.");
        }

        var resolved = TestAssemblyPathResolver.TryResolve(
            loadedWorkspacePath,
            targetCsprojPath,
            resolvedBinariesPath,
            hints,
            requireExists: false);
        if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.AssemblyPath) || projectId is null)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                toolName,
                resolved.ErrorMessage ?? "Error: could not resolve `binariesPath`.");
        }

        string? effectivePlatform;
        try
        {
            effectivePlatform = DotNetConfigurationArguments.CoalescePlatformForTarget(
                platform,
                _solutionManager.LoadedPlatformRaw,
                _solutionManager.LoadedPlatform,
                loadedWorkspacePath);
        }
        catch (ArgumentException ex)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: {ex.Message}");
        }

        var context = new BuildContext(
            configuration,
            effectivePlatform,
            _solutionManager.LoadedTargetFramework,
            _solutionManager.LoadedBuildArgs,
            resolved.AssemblyPath);
        var cliProgress = McpToolProgressReporter.TryCreate(progress);
        var ensure = new TestDllEnsure(_solutionManager.SessionBuildState, CliRunner(cliProgress, testEnvironment), cliProgress);
        var outcome = await ensure.ExecuteAsync(
                new TestDllEnsureRequest
                {
                    ProjectId = projectId,
                    Context = context,
                    Policy = policy,
                    PullSnapshot = _solutionManager.PullInputSnapshot,
                    SolutionPath = loadedWorkspacePath ?? string.Empty,
                    ProjectNeedle = Path.GetFileNameWithoutExtension(targetCsprojPath),
                    AssemblyPath = resolved.AssemblyPath,
                    AssemblyExists = File.Exists,
                    NoRestore = noRestore,
                    Filter = filter,
                    TestWorkingDirectory = testWorkingDirectory,
                    BuildWorkingDirectory = string.IsNullOrWhiteSpace(loadedWorkspacePath)
                        ? testWorkingDirectory
                        : WorkspaceRootResolver.ResolveDotNetWorkingDirectory(loadedWorkspacePath),
                    Timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null,
                },
                cancellationToken)
            .ConfigureAwait(false);
        var report = FormatDllOutcome(
            outcome,
            filter,
            filterDescription,
            requireFilterMatch,
            targetCsprojPath,
            configuration,
            effectivePlatform,
            resolvedBinariesPath,
            includeFullOutput,
            maxOutputChars,
            includeBuildWarnings,
            out var succeeded);
        return ToolTelemetry.TraceAndReturn(toolName, report, success: succeeded);
    }

    private static string FormatTestTimeout(string runMetadata, string extraMeta, string output)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Test run timed out");
        sb.AppendLine();
        sb.AppendLine("### Execution context");
        sb.AppendLine(runMetadata);
        sb.AppendLine(extraMeta);
        sb.AppendLine();
        sb.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: true, cancelled: false));
        sb.AppendLine();
        TruncatedProcessLog.AppendLastCharacters(sb, "Console output before kill:", output);
        var text = sb.ToString().TrimEnd();
        return DiagnosticReportAttachment.AttachToResponse(
            text, output, DiagnosticReportAttachment.ClientResponseHasTruncatedExcerpt(text));
    }

    private TestDllEnsure.Runner CliRunner(ICliProgressReporter? progress, TestRunEnvironment? testEnvironment = null)
    {
        return (arguments, workingDirectory, timeout, previousExit, cancellationToken) =>
            RunCliAsync(
                arguments,
                workingDirectory,
                timeout,
                previousExit,
                arguments.StartsWith("test ", StringComparison.Ordinal)
                    ? CliProgressStep.TestStage
                    : CliProgressStep.BuildStage,
                progress,
                testEnvironment,
                cancellationToken);
    }

    private Task<DotNetCliRunner.RunResult> RunCliAsync(
        string arguments,
        string? workingDirectory,
        TimeSpan? timeout,
        int? previousExit,
        string stage,
        ICliProgressReporter? progress,
        TestRunEnvironment? testEnvironment,
        CancellationToken cancellationToken)
    {
        if (_cliRunner is not null)
        {
            return _cliRunner(arguments, workingDirectory, timeout, previousExit, cancellationToken);
        }

        return CliProgressStep.RunWithMetadataAsync(
            arguments,
            workingDirectory,
            cancellationToken,
            timeout,
            progress,
            stage,
            previousExit,
            testEnvironment);
    }

    private string FormatDllOutcome(
        TestDllEnsureResult outcome,
        string? filter,
        string? filterDescription,
        bool requireFilterMatch,
        string targetPath,
        string? configuration,
        string? platform,
        string binariesPath,
        bool includeFullOutput,
        int maxOutputChars,
        bool includeBuildWarnings,
        out bool succeeded)
    {
        succeeded = false;
        var extraMeta = FormatDllMetadata(
            outcome,
            configuration,
            platform,
            _solutionManager.LoadedBuildArgs,
            binariesPath,
            includeFullOutput,
            maxOutputChars);
        if (!outcome.TestsStarted)
        {
            return FormatDllStopped(outcome, extraMeta, includeBuildWarnings);
        }

        var run = outcome.TestRun;
        if (run is null || outcome.Cancelled)
        {
            return FormatDllStopped(outcome, extraMeta, includeBuildWarnings);
        }

        if (run.TimedOut)
        {
            var timedOut = new StringBuilder();
            timedOut.AppendLine("## Test run timed out");
            timedOut.AppendLine();
            timedOut.AppendLine("### Execution context");
            timedOut.AppendLine(run.RunMetadata);
            timedOut.AppendLine(extraMeta);
            timedOut.AppendLine();
            timedOut.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: true, cancelled: false));
            timedOut.AppendLine();
            TruncatedProcessLog.AppendLastCharacters(timedOut, "Console output before kill:", run.CombinedOutput);
            var timedOutText = timedOut.ToString().TrimEnd();
            return DiagnosticReportAttachment.AttachToResponse(
                timedOutText,
                run.CombinedOutput,
                DiagnosticReportAttachment.ClientResponseHasTruncatedExcerpt(timedOutText));
        }

        var outputOptions = new TestOutputReportOptions(includeFullOutput, maxOutputChars);
        var results = outcome.Trx!;
        succeeded = results.Outcome == TestProcessOutcome.Passed;
        var markdown = VstestOutputParser.BuildTrxMarkdownReport(
            results,
            run.ExitCode,
            run.CombinedOutput,
            filter,
            filterDescription,
            outputOptions);
        if (requireFilterMatch && results.NoFilterMatches)
        {
            markdown = markdown
                + Environment.NewLine
                + Environment.NewLine
                + WorkspaceLoadGuidance.FormatNoMatchingTestsAgentHint(
                    _solutionManager.GetLoadedWorkspacePath(),
                    filterDescription,
                    targetPath);
        }

        string finalMarkdown;
        if (run.ExitCode != 0 && results.Summary is null && results.BuildError is null
            && VstestOutputParser.IsSilentUnparsedFailure(run.CombinedOutput))
        {
            var silent = new StringBuilder();
            silent.AppendLine(markdown);
            silent.AppendLine();
            silent.AppendLine("### Silent / unparsed failure hints");
            silent.AppendLine(
                "Exit code ≠ 0 but no clear VSTest summary or MSBuild/NU diagnostics were parsed "
                + "(common after hung restore or locked `obj`).");
            silent.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: false, cancelled: false));
            silent.AppendLine();
            silent.AppendLine("### Execution context");
            silent.AppendLine(run.RunMetadata);
            silent.AppendLine(extraMeta);
            finalMarkdown = silent.ToString().TrimEnd();
        }
        else
        {
            finalMarkdown = markdown;
            if (!succeeded)
            {
                finalMarkdown += Environment.NewLine + Environment.NewLine + "### Execution context"
                    + Environment.NewLine + run.RunMetadata + Environment.NewLine + extraMeta;
            }
        }

        if (includeBuildWarnings && outcome.BuildRun is not null)
        {
            finalMarkdown = AppendBuildWarnings(finalMarkdown, outcome.BuildRun.CombinedOutput);
        }

        var shouldStore = DiagnosticReportAttachment.ClientResponseHasTruncatedExcerpt(finalMarkdown)
                          || DiagnosticReportAttachment.IsPartialOrUnparsedTestStatus(finalMarkdown);
        return DiagnosticReportAttachment.AttachToResponse(
            finalMarkdown,
            CombineBuildAndTestOutput(outcome.BuildRun?.CombinedOutput ?? string.Empty, run.CombinedOutput),
            shouldStore);
    }

    private static string FormatDllStopped(TestDllEnsureResult outcome, string extraMeta, bool includeBuildWarnings)
    {
        var body = new StringBuilder();
        if (outcome.Cancelled)
        {
            body.AppendLine(outcome.Error ?? "`dotnet test` was cancelled.");
            body.AppendLine();
            body.AppendLine(extraMeta);
            return body.ToString().TrimEnd();
        }

        if (outcome.BuildRun is { } buildRun && (buildRun.TimedOut || buildRun.ExitCode != 0))
        {
            return (outcome.Error ?? "Tests were not started.") + Environment.NewLine + Environment.NewLine
                + BuildOutputReport.Format(
                    buildRun.CombinedOutput,
                    buildRun.ExitCode,
                    buildRun.RunMetadata + Environment.NewLine + extraMeta,
                    includeBuildWarnings,
                    subject: "Pre-test build",
                    timedOut: buildRun.TimedOut);
        }

        body.AppendLine(outcome.Error ?? "Error: tests were not started.");
        body.AppendLine();
        body.AppendLine("### Execution context");
        if (outcome.BuildRun is not null)
        {
            body.AppendLine(outcome.BuildRun.RunMetadata);
        }

        body.AppendLine(extraMeta);
        var stoppedText = body.ToString().TrimEnd();
        return includeBuildWarnings && outcome.BuildRun is not null
            ? AppendBuildWarnings(stoppedText, outcome.BuildRun.CombinedOutput)
            : stoppedText;
    }

    private static string FormatDllMetadata(
        TestDllEnsureResult outcome,
        string? configuration,
        string? platform,
        string? buildArgs,
        string binariesPath,
        bool includeFullOutput,
        int maxOutputChars)
    {
        var preTest = outcome.BuildArguments is null
            ? "skipped (`" + outcome.Reason + "`)"
            : "yes (solution `-t` then `dotnet test --no-build`)";
        var text =
            $"- **Configuration:** {(string.IsNullOrWhiteSpace(configuration) ? "(SDK/solution default)" : configuration)}"
            + Environment.NewLine
            + $"- **Platform:** {(string.IsNullOrWhiteSpace(platform) ? "(SDK/solution default)" : platform)}"
            + Environment.NewLine
            + $"- **BuildArgs:** {DotNetBuildArguments.FormatMetadata(buildArgs)}"
            + Environment.NewLine
            + $"- **PreTestBuild:** {preTest}"
            + Environment.NewLine
            + $"- **Freshness:** {outcome.Reason}";
        if (!string.IsNullOrWhiteSpace(outcome.SolutionTarget))
        {
            text += Environment.NewLine + $"- **SolutionTarget:** `{outcome.SolutionTarget}` (`-t`)";
        }

        text += Environment.NewLine
            + $"- **BinariesPath:** {binariesPath}"
            + Environment.NewLine
            + $"- **TestAssembly:** {outcome.AssemblyPath}";
        text += Environment.NewLine + new TestOutputReportOptions(includeFullOutput, maxOutputChars).FormatMetadata();
        return text;
    }

    private static string AppendBuildWarnings(string report, string buildOutput)
    {
        var warnings = BuildOutputReport.FormatWarnings(buildOutput);
        return warnings.Length == 0 ? report : report + Environment.NewLine + Environment.NewLine + warnings;
    }

    private static string CombineBuildAndTestOutput(string buildOutput, string testOutput) =>
        buildOutput.Length == 0 ? testOutput : buildOutput + Environment.NewLine + testOutput;

    private static bool SameProjectPath(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private readonly SolutionManager _solutionManager;
    private readonly ILogger<TestTools> _logger;
    private readonly TestDllEnsure.Runner? _cliRunner;
    private readonly TestImpactRunner _impactRunner;
}

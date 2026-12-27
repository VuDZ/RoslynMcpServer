using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Config;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Services;

namespace RoslynMcpServer.Tools;

public sealed class UtilityTools
{
    private const string AgentMemoryDirectoryName = ".agent_memory";
    private const string ScratchpadFileName = "scratchpad.md";

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs"
    };

    internal TimeProvider SearchClock { get; init; } = TimeProvider.System;

    public UtilityTools(ILogger<UtilityTools> logger, SolutionManager solutionManager)
    {
        _logger = logger;
        _solutionManager = solutionManager;
    }

    [McpServerTool(Name = "execute_dotnet_command", Title = "ExecuteDotNetCommand")]
    [Description(
        "Runs raw dotnet {command}. Executes a process. Prefer specialized build/test/run tools.")]
    public async Task<string> ExecuteDotNetCommand(
        [Description("Arguments after dotnet, for example test or add package Moq.")] string command,
        [Description("Working directory. Omit to use process CWD then nearest global.json root.")] string? workingDirectory = null,
        [Description("Process timeout in seconds. 0 disables timeout.")]
        int timeoutSeconds = DotNetCliRunner.DefaultTimeoutSeconds,
        [Description(BuildOutputReport.WarningsParameterDescription)]
        bool includeBuildWarnings = false,
        [Description(DiagnosticReportAttachment.ReportCursorParameterDescription)]
        string? reportCursor = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(reportCursor))
            {
                var chunk = DiagnosticReportStore.TryTakeChunk(reportCursor);
                return ToolTelemetry.TraceAndReturn(
                    nameof(ExecuteDotNetCommand),
                    DiagnosticReportAttachment.FormatChunkResponse(chunk),
                    success: chunk.Ok);
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ExecuteDotNetCommand), "Command is empty.");
            }

            var fullWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(workingDirectory);
            if (!Directory.Exists(fullWorkingDirectory))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(ExecuteDotNetCommand),
                    $"Working directory not found: `{fullWorkingDirectory}`");
            }

            var workDir = WorkspaceRootResolver.ResolveDotNetWorkingDirectory(fullWorkingDirectory);
            TimeSpan? timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null;
            var run = await DotNetCliRunner.RunSeparatedAsync(command.Trim(), workDir, timeout, cancellationToken)
                .ConfigureAwait(false);

            if (BuildOutputReport.IsBuildCommand(command))
            {
                var report = BuildOutputReport.Format(
                    run.StdOut + Environment.NewLine + run.StdErr,
                    run.ExitCode,
                    run.RunMetadata + Environment.NewLine + $"- **Command:** `dotnet {command.Trim()}`",
                    includeBuildWarnings,
                    out var succeeded,
                    timedOut: run.TimedOut);
                return ToolTelemetry.TraceAndReturn(
                    nameof(ExecuteDotNetCommand), report, success: succeeded && run.ExceptionType is null);
            }

            var stdoutExcerpt = ProcessOutputExcerpt.BuildStdoutExcerpt(run.StdOut, 6000);
            var stderrExcerpt = ProcessOutputExcerpt.BuildStderrExcerpt(run.StdErr, 2000);

            var sb = new StringBuilder();
            sb.AppendLine("## dotnet command");
            sb.AppendLine();
            if (run.ExitCode != 0 || run.TimedOut || run.ExceptionType is not null)
            {
                sb.AppendLine("### Execution context");
                sb.AppendLine(run.RunMetadata);
                sb.AppendLine($"- **Command:** `dotnet {command.Trim()}`");
                sb.AppendLine($"- **Exit code:** `{run.ExitCode}`");
            }

            if (run.TimedOut)
            {
                sb.AppendLine("- **Timed out:** yes");
                sb.AppendLine();
                sb.AppendLine(DotNetCliRunner.FormatHangHints(timedOut: true, cancelled: false));
            }

            sb.AppendLine();
            sb.AppendLine("### StdOut");
            sb.AppendLine(string.IsNullOrEmpty(stdoutExcerpt) ? "(empty)" : "```text\n" + stdoutExcerpt + "\n```");
            sb.AppendLine();
            sb.AppendLine("### StdErr");
            sb.AppendLine(string.IsNullOrEmpty(stderrExcerpt) ? "(empty)" : "```text\n" + stderrExcerpt + "\n```");

            return ToolTelemetry.TraceAndReturn(
                nameof(ExecuteDotNetCommand),
                sb.ToString().TrimEnd(),
                success: run.ExitCode == 0 && !run.TimedOut && run.ExceptionType is null);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(ExecuteDotNetCommand),
                "Command was cancelled." + Environment.NewLine + Environment.NewLine
                + DotNetCliRunner.FormatHangHints(timedOut: false, cancelled: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ExecuteDotNetCommand failed for command {Command} in {WorkingDirectory}", command, workingDirectory);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ExecuteDotNetCommand), $"Failed to run `dotnet {command}`: {ex.Message}");
        }
    }

    [McpServerTool(Name = "get_changed_files", Title = "Get changed files (git)")]
    [Description("Lists git changed and untracked files. Executes git (180s, plus up to 3s to stop the process). Does not return diffs.")]
    public async Task<string> GetChangedFiles(
        [Description("Path to a .sln/.slnx/.csproj or repo directory. Omit to use loaded workspace or current directory.")]
        string? workspacePath = null,
        CancellationToken cancellationToken = default)
    {
        const string toolName = nameof(GetChangedFiles);

        try
        {
            var anchor = ResolveGitAnchorPath(workspacePath);
            var status = await GitChangedFilesHelper.GetRepositoryStatusAsync(anchor, cancellationToken)
                .ConfigureAwait(false);
            if (status.RepositoryRoot is not { } repoRoot)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    toolName,
                    $"Error: No git repository found from `{anchor}`.{Environment.NewLine}{status.Error}");
            }

            if (status.Error is not null)
            {
                return ToolTelemetry.TraceFailureAndReturn(toolName, $"git status failed: {status.Error}");
            }

            var changed = status.Files;
            var solution = _solutionManager.GetCurrentSolution();
            var relativePaths = changed.Where(file => file.PathEncoding is null).Select(file => file.Path).ToList();
            var testSuggestions = GitChangedFilesHelper.SuggestTestProjects(solution, relativePaths);

            var sb = new StringBuilder();
            sb.AppendLine("## Git changed files");
            sb.AppendLine();
            sb.AppendLine($"- **Repository:** `{repoRoot}`");
            sb.AppendLine($"- **Changed/untracked:** {changed.Count}");
            sb.AppendLine();

            if (changed.Count == 0)
            {
                sb.AppendLine("Working tree clean (no porcelain entries).");
            }
            else
            {
                AppendGitPaths(sb, changed.Take(80).ToArray());

                if (changed.Count > 80)
                {
                    sb.AppendLine();
                    sb.AppendLine($"[!] Showing first 80 of {changed.Count} paths.");
                }
            }

            if (testSuggestions.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("### Suggested test projects (heuristic)");
                foreach (var testProj in testSuggestions)
                {
                    sb.AppendLine($"- `{testProj}`");
                }
            }

            sb.AppendLine();
            sb.AppendLine("> On Windows PowerShell 5.x chain commands with `;`, not `&&`.");
            return ToolTelemetry.TraceAndReturn(toolName, sb.ToString().TrimEnd());
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(toolName, "`get_changed_files` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetChangedFiles failed");
            return ToolTelemetry.TraceFailureAndReturn(toolName, $"Error: {ex.Message}");
        }
    }

    private static void AppendGitPaths(StringBuilder sb, IReadOnlyList<GitChangedFilesHelper.ChangedFile> files)
    {
        // A literal path can contain the entire Markdown row separator. JSON preserves record boundaries.
        // See docs/project-review-2026-11-25/task-34-p2-git-porcelain-literal-paths-med.md.
        if (files.Any(file => file.PathEncoding is not null || file.Path.StartsWith(' ') || file.Path.EndsWith(' ')
            || file.Path.Any(ch => char.IsControl(ch) || ch is '`' or '|' or '\u2028' or '\u2029')))
        {
            sb.AppendLine("```json");
            sb.AppendLine(JsonSerializer.Serialize(files, _gitPathJsonOptions));
            sb.AppendLine("```");
            return;
        }

        sb.AppendLine("| Status | Path |");
        sb.AppendLine("| --- | --- |");
        foreach (var file in files)
        {
            sb.AppendLine($"| {file.Status} | `{file.Path}` |");
        }
    }

    private string ResolveGitAnchorPath(string? workspacePath)
    {
        if (workspacePath is not null)
        {
            var trimmed = workspacePath.Trim();

            // Leading or trailing whitespace can be part of an existing path.
            if (trimmed.Length != workspacePath.Length
                && (Directory.Exists(workspacePath) || File.Exists(workspacePath)))
            {
                return Path.GetFullPath(workspacePath);
            }

            if (trimmed.Length > 0)
            {
                return Path.GetFullPath(trimmed);
            }
        }

        var solution = _solutionManager.GetCurrentSolution();
        var firstProject = solution?.Projects.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.FilePath));
        if (firstProject?.FilePath is not null)
        {
            return firstProject.FilePath;
        }

        return Environment.CurrentDirectory;
    }

    [McpServerTool(Name = "list_directory_tree", Title = "ListDirectoryTree")]
    [Description("Directory tree or recursive filePattern search with project membership. Choose one scope.")]
    public async Task<string> ListDirectoryTree(
        [Description("Disk root. Required for tree mode.")] string? directoryPath = null,
        [Description("Tree depth. 0 lists only the root.")] int maxDepth = 2,
        [Description("Name or mask, e.g. **/*Controller.cs. Ignores maxDepth.")] string? filePattern = null,
        [Description("Loaded source documents only.")] bool solutionOnly = false,
        [Description("Source documents by project name or path.")] string? project = null,
        [Description("Disk roots.")] string[]? directoryPaths = null,
        [Description("One disk file.")] string? filePath = null,
        [Description("CSV. Name at any depth, ./Name at roots.")] string? excludeDirectories = null,
        [Description("Page size, 1-500.")] int? maxResults = null,
        [Description("Continue after this full path with the same filters.")] string? after = null,
        [Description("Search timeout in seconds. 0 disables.")] int maxScanSeconds = 20,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (maxScanSeconds < 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), InvalidScanTimeout);
            }

            if (filePattern is not null)
            {
                var solution = _solutionManager.GetCurrentSolution();
                var scope = SearchScope.Select(
                    solution,
                    _solutionManager.GetLoadedWorkspacePath(),
                    directoryPath,
                    solutionOnly,
                    project,
                    directoryPaths,
                    filePath);
                return await ListMatchingFilesAsync(
                    solution,
                    scope,
                    filePattern,
                    excludeDirectories,
                    maxResults,
                    after,
                    maxScanSeconds,
                    cancellationToken).ConfigureAwait(false);
            }

            if (solutionOnly || project is not null || directoryPaths is not null || filePath is not null
                || excludeDirectories is not null || maxResults is not null || after is not null || maxScanSeconds != 20)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(ListDirectoryTree),
                    "Error: File search options require `filePattern` (for example `*.cs`). "
                    + "Tree mode accepts only `directoryPath` and `maxDepth`.");
            }

            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), "Error: `directoryPath` is empty.");
            }

            var rootPath = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(rootPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), $"Directory not found: `{rootPath}`");
            }

            var depth = Math.Max(0, maxDepth);
            var rootInfo = new DirectoryInfo(rootPath);
            var sb = new StringBuilder();
            sb.AppendLine(rootInfo.Name);
            AppendDirectoryTree(sb, rootInfo, string.Empty, 0, depth);
            return ToolTelemetry.TraceAndReturn(nameof(ListDirectoryTree), sb.ToString().TrimEnd());
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), "ListDirectoryTree was cancelled.");
        }
        catch (ArgumentException ex)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), $"Error: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError("ListDirectoryTree failed: {ExceptionType}", ex.GetType().Name);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ListDirectoryTree), $"Failed to list directory tree for `{directoryPath}`: {ex.Message}");
        }
    }

    [McpServerTool(Name = "get_method_body", Title = "GetMethodBody")]
    [Description("Returns a method from a disk .cs file. For overloads, select the method identifier line with declarationLine.")]
    public async Task<string> GetMethodBody(
        [Description("Path to the C# source file.")] string filePath,
        [Description("Class containing the method.")] string className,
        [Description("Method name to extract.")] string methodName,
        [Description("1-based method identifier line for overload selection.")] int? declarationLine = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), "Error: `filePath` is empty.");
            }

            if (string.IsNullOrWhiteSpace(className))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), "Class name is empty.");
            }

            if (string.IsNullOrWhiteSpace(methodName))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), "Method name is empty.");
            }

            if (declarationLine is <= 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), "Error: `declarationLine` must be positive.");
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!File.Exists(fullPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), $"File not found: `{fullPath}`");
            }

            var source = await File.ReadAllTextAsync(fullPath, cancellationToken);
            var syntaxTree = CSharpSyntaxTree.ParseText(source, cancellationToken: cancellationToken);
            var root = await syntaxTree.GetRootAsync(cancellationToken);

            var classes = root.DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Where(c => string.Equals(c.Identifier.Text, className, StringComparison.Ordinal))
                .ToList();

            if (classes.Count == 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetMethodBody), $"Class `{className}` not found in `{fullPath}`.");
            }

            var candidates = classes.SelectMany(c => c.Members)
                .OfType<MethodDeclarationSyntax>()
                .Where(m => string.Equals(m.Identifier.Text, methodName, StringComparison.Ordinal))
                .Select(m => (Method: m, Line: m.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1))
                .ToList();

            if (candidates.Count == 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetMethodBody),
                    $"Method `{methodName}` was not found in class `{className}` (`{fullPath}`).");
            }

            var matches = candidates.Where(c => declarationLine is null || c.Line == declarationLine).ToList();
            if (matches.Count != 1)
            {
                var reason = matches.Count == 0
                    ? $"No declaration on line {declarationLine}."
                    : $"Ambiguous method `{className}.{methodName}`.";
                var hint = declarationLine is not null && matches.Count > 1
                    ? "Multiple declarations on that line. Use `read_file_range`."
                    : "Select an identifier line with `declarationLine`.";
                var choices = string.Join(Environment.NewLine, candidates.Select(c =>
                    $"  {c.Line}: {c.Method.Identifier}{c.Method.TypeParameterList}{c.Method.ParameterList}"));
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetMethodBody),
                    $"{reason} {hint}{Environment.NewLine}{choices}");
            }

            return ToolTelemetry.TraceAndReturn(nameof(GetMethodBody), matches[0].Method.ToFullString().Trim());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetMethodBody failed for {FilePath} {ClassName}.{MethodName}", filePath, className, methodName);
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(GetMethodBody),
                $"Failed to extract `{className}.{methodName}` from `{filePath}`: {ex.Message}");
        }
    }

    [McpServerTool(Name = "read_log_tail", Title = "ReadLogTail")]
    [Description("Reads the tail of a log file. Omit filePath to read the latest MCP server log.")]
    public Task<string> ReadLogTail(
        [Description("Path to the log file. Omit for the latest mcp-*.log in the resolved log directory.")] string? filePath = null,
        [Description("Lines to return from the end.")] int lastNLines = 200,
        [Description("Case-insensitive keyword filter applied before the tail.")] string? filterKeyword = null,
        [Description("Older log page. Repeat the file and filter.")] string? logCursor = null,
        CancellationToken cancellationToken = default) =>
        ReadLogTailCore(nameof(ReadLogTail), filePath, lastNLines, filterKeyword, logCursor, cancellationToken);

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<string> ReadFileRange(string filePath, int startLine, int lineCount, CancellationToken cancellationToken) =>
        ReadFileRange(filePath, startLine, lineCount, startColumn: 1, cancellationToken);

    [McpServerTool(Name = "read_file_range", Title = "ReadFileRange")]
    [Description("Numbered disk text. Follow continuation on truncation.")]
    public Task<string> ReadFileRange(
        [Description("Text file.")] string filePath,
        [Description("1-based.")] int startLine,
        [Description("Positive line count.")] int lineCount,
        [Description("1-based UTF-16 column on first line.")] long startColumn = 1,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "Error: `filePath` is empty."));
            }

            if (startLine <= 0)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "Error: `startLine` must be >= 1."));
            }

            if (startColumn <= 0)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "Error: `startColumn` must be >= 1."));
            }

            if (lineCount <= 0)
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "Error: `lineCount` must be > 0."));
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!File.Exists(fullPath))
            {
                return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), $"Error: File not found: `{fullPath}`"));
            }

            using var reader = new StreamReader(fullPath, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var result = FileContentPreview.ReadRange(reader, startLine, lineCount, startColumn, cancellationToken);
            return Task.FromResult(ToolTelemetry.TraceAndReturn(nameof(ReadFileRange), result));
        }
        catch (DecoderFallbackException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(
                nameof(ReadFileRange),
                "Error: Binary data or invalid text encoding. Use UTF-8 or Unicode text with a BOM."));
        }
        catch (InvalidDataException ex)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), $"Error: {ex.Message}"));
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "ReadFileRange was cancelled."));
        }
        catch (OverflowException)
        {
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), "Error: `startLine + lineCount` is too large."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReadFileRange failed for {FilePath} from {StartLine} count {LineCount}", filePath, startLine, lineCount);
            return Task.FromResult(ToolTelemetry.TraceFailureAndReturn(nameof(ReadFileRange), $"Error: {ex.Message}"));
        }
    }

    private const string InvalidScanTimeout = "Error: `maxScanSeconds` must be >= 0. Use 0 to disable the timeout.";
    private const string DiskScopeHint =
        "Only Roslyn source documents were searched. For markup, configuration or project files, replace `solutionOnly` or `project` with `directoryPath` pointing to the disk directory.";

    [McpServerTool(Name = "search_code", Title = "SearchCode")]
    [Description(
        "Search disk text, default case-insensitive .cs. Choose at most one scope. "
        + "Only directoryPath and default scope support ripgrep.")]
    public async Task<string> SearchCode(
        [Description("Literal text or regex.")] string pattern,
        [Description("Root. Omit for workspace and project directories plus linked sources, or CWD without a workspace.")] string? directoryPath = null,
        [Description("Comma-separated extensions (cs, .cs, *.cs) or * alone for all files.")] string? includeExtensions = ".cs",
        [Description("Use .NET regex or Rust regex with ripgrep.")] bool useRegex = false,
        [Description("Match case.")] bool caseSensitive = false,
        [Description("Matched lines, 1-500.")] int? maxResults = null,
        [Description("Scan timeout in seconds. 0 disables.")] int maxScanSeconds = 20,
        [Description("Run rg only.")] bool useRipgrep = false,
        [Description("Full rg path for useRipgrep. Defaults to jsonc ripgrep-path or PATH.")] string? ripgrepPath = null,
        [Description("Managed, case-insensitive CSV. Name at any depth, ./Name at roots only.")] string? excludeDirectories = null,
        [Description("Managed only. Run Git to skip ignored untracked files. Requires a worktree.")] bool respectGitIgnore = false,
        [Description("Count all matching lines without rows.")] bool countOnly = false,
        [Description("Loaded source documents only.")] bool solutionOnly = false,
        [Description("Source documents by project name or path.")] string? project = null,
        [Description("Disk roots.")] string[]? directoryPaths = null,
        [Description("One disk file.")] string? filePath = null,
        CancellationToken cancellationToken = default)
    {
        CodeSearchSession? session = null;
        try
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), "Error: `pattern` is empty.");
            }

            if (maxScanSeconds < 0)
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), InvalidScanTimeout);
            }

            var resolvedMaxResults = NavigationListingHelper.ResolveMaxResults(
                maxResults,
                _solutionManager.FileSettings.MaxResults);

            var unusedRipgrepPathNote = !useRipgrep && !string.IsNullOrWhiteSpace(ripgrepPath)
                ? "Note: ripgrepPath was ignored because useRipgrep is false."
                : null;

            if (!TryParseExtensionFilter(includeExtensions, out var extensionFilter))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    "Error: Invalid `includeExtensions`. Use cs, .cs, *.cs, an extension list such as .cs,.csproj, "
                    + "or * alone for all files. File names and other masks are unsupported.");
            }

            if (useRipgrep && (excludeDirectories is not null || respectGitIgnore))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    "Error: `excludeDirectories` and `respectGitIgnore` require the managed walk. Omit `useRipgrep`.");
            }

            if (!TryParseExcludedDirectories(excludeDirectories, out var exclusions))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    "Error: Invalid `excludeDirectories`. Use comma-separated names at any depth or ./Name for direct children of each root.");
            }

            var explicitScope = solutionOnly || project is not null || directoryPaths is not null || filePath is not null;
            if (explicitScope && useRipgrep)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    "Error: solutionOnly, project, directoryPaths and filePath require the managed walk. Omit `useRipgrep`.");
            }

            var solution = string.IsNullOrWhiteSpace(directoryPath) ? _solutionManager.GetCurrentSolution() : null;
            var scope = explicitScope
                ? SearchScope.Select(
                    solution,
                    _solutionManager.GetLoadedWorkspacePath(),
                    directoryPath,
                    solutionOnly,
                    project,
                    directoryPaths,
                    filePath)
                : null;
            var candidateRoots = scope?.Roots ?? ResolveSearchRoots(
                directoryPath,
                _solutionManager.GetLoadedWorkspacePath(),
                solution?.Projects.Select(static project => project.FilePath),
                Environment.CurrentDirectory);

            if (!string.IsNullOrWhiteSpace(directoryPath) && File.Exists(candidateRoots[0]))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    $"Error: `directoryPath` points to a file: `{candidateRoots[0]}`. "
                    + $"Pass its containing directory `{Path.GetDirectoryName(candidateRoots[0])}` or use get_file_content.");
            }

            session = new CodeSearchSession(
                candidateRoots,
                ExcludedDirectories,
                extensionFilter,
                maxScanSeconds,
                SearchClock,
                countOnly)
            {
                ExtraExclusions = exclusions
            };
            var existingRoots = new List<string>(candidateRoots.Count);
            foreach (var root in candidateRoots)
            {
                if (Directory.Exists(root))
                {
                    existingRoots.Add(root);
                    continue;
                }

                _logger.LogWarning("SearchCode missing root: scanId={ScanId}", session.Id);
            }

            // A loaded snapshot can still point to readable linked sources after its project directory moves.
            if (scope is not null)
            {
                session.IncludeExactFiles(scope, cancellationToken);
            }
            else if (solution is not null)
            {
                session.IncludeLinkedSources(solution, cancellationToken);
                if (session.Expired)
                {
                    var elapsed = session.Elapsed;
                    _logger.LogWarning(
                        "SearchCode timed out during linked source discovery: scanId={ScanId} elapsedMs={ElapsedMs}",
                        session.Id,
                        (long)elapsed.TotalMilliseconds);
                    var timing = useRipgrep ? string.Empty : Environment.NewLine + FormatManagedTiming(session.Id, elapsed);
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(SearchCode),
                        $"[!] Search timed out after {maxScanSeconds}s. Results are partial. "
                        + "Linked source discovery did not finish in time. Absence is inconclusive." + timing);
                }
            }

            if (candidateRoots.Count > 0 && existingRoots.Count == 0 && session.LinkedFiles.Count == 0)
            {
                var missingDisplay = FormatRootsForDisplay(candidateRoots);
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(SearchCode),
                    $"Error: Directory not found: {missingDisplay}");
            }

            if (respectGitIgnore)
            {
                var error = await session.ApplyGitIgnoreAsync(existingRoots, cancellationToken).ConfigureAwait(false);
                if (session.Expired)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(SearchCode),
                        $"[!] Search timed out after {maxScanSeconds}s. Results are partial. "
                        + "Git filtering did not finish in time. Absence is inconclusive."
                        + Environment.NewLine + FormatManagedTiming(session.Id, session.Elapsed));
                }

                if (error is not null)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(SearchCode),
                        $"Error: Cannot apply `respectGitIgnore`. {error}");
                }
            }

            var rootsDisplay = scope?.Description ?? FormatRootsForDisplay(candidateRoots);
            if (scope is null && session.LinkedFiles.Count > 0)
            {
                rootsDisplay += $" and {session.LinkedFiles.Count} linked source file(s) outside those directories";
            }

            var matchMode = MatchMode(useRegex, caseSensitive, maxResults, countOnly ? null : resolvedMaxResults);
            if (useRipgrep)
            {
                return await SearchCodeWithRipgrepAsync(
                        pattern,
                        session,
                        existingRoots,
                        rootsDisplay,
                        matchMode,
                        useRegex,
                        caseSensitive,
                        resolvedMaxResults,
                        maxScanSeconds,
                        ripgrepPath,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var result = await SearchCodeManagedWalk(
                    pattern,
                    session,
                    rootsDisplay,
                    matchMode,
                    useRegex,
                    caseSensitive,
                    resolvedMaxResults,
                    maxScanSeconds,
                    unusedRipgrepPathNote,
                    sourceScope: scope?.Solution is not null,
                    cancellationToken)
                .ConfigureAwait(false);
            return scope?.Solution is { } source ? _solutionManager.WithSearchCoverage(source, result) : result;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("SearchCode cancelled: scanId={ScanId}", session?.Id);
            return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), "SearchCode was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError("SearchCode failed: scanId={ScanId} error={ExceptionType}", session?.Id, ex.GetType().Name);
            return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), $"Error: {ex.Message}");
        }
    }

    internal static string FormatManagedSearch(
        ManagedCodeSearch scan,
        string pattern,
        string rootsDisplay,
        string matchMode,
        int maxScanSeconds)
    {
        var result = new StringBuilder();
        if (scan.HasFailures || scan.LimitReached)
        {
            result.AppendLine("[!] Results are partial.");
        }

        if (scan.LimitReached)
        {
            result.AppendLine($"[!] Reached maxResults limit ({scan.MatchingLines}). Use countOnly=true to count beyond the limit.");
        }

        if (scan.TimedOut)
        {
            result.AppendLine($"[!] Search timed out after {maxScanSeconds}s.");
        }

        if (scan.HasFailures)
        {
            result.AppendLine(FormatManagedTiming(scan.ScanId, scan.Elapsed, scan.TraversalTime, scan.ReadingTime));
        }

        if (scan.FileReadErrors > 0 || scan.DirectoryEnumerationErrors > 0)
        {
            AppendManagedFailures(result, scan);
        }

        result.AppendLine(FormatSearchSummary(
            scan.MatchingLines,
            scan.CountOnly,
            scan.HasFailures || scan.LimitReached,
            pattern,
            rootsDisplay,
            noEligibleFiles: scan.FilesScanned == 0));

        result.AppendLine(matchMode);
        if (scan.SkippedDirectories is int skipped)
        {
            result.AppendLine($"Directories skipped by excludeDirectories: {skipped}. "
                + "Plain names match at any depth. Use ./Name for direct children of each root.");
            if (scan.ExcludedLinkedFiles > 0)
            {
                result.AppendLine($"External linked files excluded: {scan.ExcludedLinkedFiles}.");
            }
        }

        result.AppendLine($"Scanned files: {scan.FilesScanned}.");
        result.AppendLine();
        foreach (var match in scan.Matches)
        {
            result.AppendLine(match);
        }

        return result.ToString().TrimEnd('\r', '\n');
    }

    private static string FormatManagedTiming(
        Guid scanId,
        TimeSpan elapsed,
        TimeSpan traversal = default,
        TimeSpan reading = default) =>
        $"Scan timing: scanId={scanId} elapsedMs={(long)elapsed.TotalMilliseconds} (wall time). "
        + $"Parallel worker totals: traversalMs={(long)traversal.TotalMilliseconds} readMs={(long)reading.TotalMilliseconds}. "
        + "Totals can exceed wall time.";

    private static void AppendManagedFailures(StringBuilder result, ManagedCodeSearch scan)
    {
        result.AppendLine($"File read errors: {scan.FileReadErrors}. Directory enumeration errors: {scan.DirectoryEnumerationErrors}.");
        foreach (var example in scan.FailureExamples)
        {
            result.AppendLine($"  - {example}");
        }

        long remaining = (long)scan.FileReadErrors + scan.DirectoryEnumerationErrors;
        if (remaining <= scan.FailureExamples.Count || scan.FailureCounts is not { } counts)
        {
            return;
        }

        const int MaxTypeLength = 64;
        result.AppendLine("I/O failures by type and HRESULT:");
        foreach (var (key, count) in counts)
        {
            var name = key.ExceptionType.Name;
            var display = name.Length <= MaxTypeLength ? name : name[..MaxTypeLength] + "...";
            result.AppendLine($"  {display} (0x{key.HResult:X8}): {count}.");
            remaining -= count;
        }

        if (remaining > 0)
        {
            result.AppendLine($"  Other failures: {remaining}.");
        }
    }

    private async Task<string> SearchCodeWithRipgrepAsync(
        string pattern,
        CodeSearchSession session,
        IReadOnlyList<string> existingRoots,
        string rootsDisplay,
        string matchMode,
        bool useRegex,
        bool caseSensitive,
        int resolvedMaxResults,
        int maxScanSeconds,
        string? ripgrepPath,
        CancellationToken cancellationToken)
    {
        var binary = RipgrepRunner.ResolveBinary(ripgrepPath, _solutionManager.FileSettings.RipgrepPath);
        if (string.IsNullOrWhiteSpace(binary))
        {
            _logger.LogWarning("SearchCode ripgrep unavailable: scanId={ScanId}", session.Id);
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(SearchCode),
                "Error: useRipgrep is enabled but rg was not found. Omit useRipgrep (or set it to false) to use the ordinary managed file walk.");
        }

        _logger.LogInformation("SearchCode ripgrep started: scanId={ScanId} roots={RootCount}", session.Id, session.Roots.Count);

        var run = await RipgrepRunner.RunAsync(
                binary,
                session,
                existingRoots,
                pattern,
                useRegex,
                caseSensitive,
                resolvedMaxResults,
                cancellationToken)
            .ConfigureAwait(false);

        var skippedRoots = session.Roots.Count - existingRoots.Count;
        var incomplete = skippedRoots > 0 || run.SkippedLinkedDirectories > 0;
        // A limit or timeout can kill rg. Exit 2 still identifies a real error, including in an earlier batch.
        var failed = run.ExitCode == 2 || (run.ExitCode is not (0 or 1) && !run.MaxResultsReached && !run.TimedOut);
        _logger.LogInformation(
            "SearchCode ripgrep completed: scanId={ScanId} matches={Matches} timedOut={TimedOut} cancelled={Cancelled} skippedRoots={SkippedRoots} skippedLinkedDirectories={SkippedLinkedDirectories} exit={ExitCode} elapsedMs={ElapsedMs}",
            session.Id,
            run.MatchingLines,
            run.TimedOut,
            run.Cancelled,
            skippedRoots,
            run.SkippedLinkedDirectories,
            run.ExitCode,
            (long)session.Elapsed.TotalMilliseconds);

        if (run.Cancelled)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), "SearchCode was cancelled.");
        }

        var header = "Search engine: ripgrep (hidden and gitignored files may have been skipped)."
            + Environment.NewLine + matchMode + Environment.NewLine;
        if (incomplete)
        {
            header += $"[!] Results are partial. Unavailable search roots: {skippedRoots}. "
                + $"Linked paths skipped because they are directories: {run.SkippedLinkedDirectories}."
                + Environment.NewLine;
        }

        if (failed && run.MatchingLines == 0 && !run.TimedOut)
        {
            var detail = string.IsNullOrWhiteSpace(run.StdErr) ? $"exit code {run.ExitCode}" : run.StdErr.Trim();
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(SearchCode),
                header + $"Error: ripgrep failed ({detail}). Omit useRipgrep to use the ordinary managed file walk.");
        }

        var result = new StringBuilder(header);
        if (run.MaxResultsReached)
        {
            result.AppendLine($"[!] Reached maxResults limit ({resolvedMaxResults}). Results are partial. Use countOnly=true to count beyond the limit.");
        }

        if (run.TimedOut)
        {
            result.AppendLine($"[!] Search timed out after {maxScanSeconds}s. Results are partial.");
        }

        if (failed)
        {
            result.AppendLine($"[!] ripgrep exited with code {run.ExitCode}. Results are partial.");
            if (!string.IsNullOrWhiteSpace(run.StdErr))
            {
                const int MaxErrorLength = 512;
                result.AppendLine(run.StdErr.Length <= MaxErrorLength ? run.StdErr : run.StdErr[..MaxErrorLength] + "...");
            }
        }

        result.AppendLine(FormatSearchSummary(
            run.MatchingLines,
            session.CountOnly,
            incomplete || failed || run.TimedOut || run.MaxResultsReached,
            pattern,
            rootsDisplay));

        result.AppendLine();
        foreach (var match in run.Matches)
        {
            result.AppendLine(RipgrepRunner.FormatManagedMatch(match));
        }

        return ToolTelemetry.TraceAndReturn(
            nameof(SearchCode),
            result.ToString().TrimEnd(),
            success: !incomplete && !run.TimedOut && !failed);
    }

    private static string FormatSearchSummary(
        long matchingLines,
        bool countOnly,
        bool partial,
        string pattern,
        string rootsDisplay,
        bool noEligibleFiles = false)
    {
        var qualifier = partial ? "at least " : string.Empty;
        var count = countOnly ? $"Matching lines: {qualifier}{matchingLines}. " : string.Empty;
        if (matchingLines > 0)
        {
            return countOnly
                ? $"{count}Searched for `{pattern}` in {rootsDisplay}."
                : $"Found {qualifier}{matchingLines} match(es) for `{pattern}` in {rootsDisplay}.";
        }

        if (partial)
        {
            return $"{count}No matches observed for `{pattern}` in {rootsDisplay}. Absence is inconclusive.";
        }

        return noEligibleFiles
            ? $"{count}No eligible files in {rootsDisplay}. Check `includeExtensions` and the search root."
            : $"{count}No matches found for `{pattern}` in {rootsDisplay}.";
    }

    private static string MatchMode(bool useRegex, bool caseSensitive, int? requested, int? effective)
    {
        var mode = useRegex ? "regex" : "literal";
        var casing = caseSensitive ? "case-sensitive" : "case-insensitive";
        if (effective is null)
        {
            return $"Match mode: {mode}. Matching is {casing}. countOnly: true. maxResults does not apply.";
        }

        var limit = requested.HasValue && requested.Value != effective
            ? FormatClampedLimit(requested.Value, effective.Value)
            : $"maxResults: {effective}.";
        return $"Match mode: {mode}. Matching is {casing}. {limit}";
    }

    private static string FormatClampedLimit(int requested, int effective) =>
        $"maxResults: {effective} (clamped from {requested}). Valid range: 1-500.";

    private async Task<string> SearchCodeManagedWalk(
        string pattern,
        CodeSearchSession session,
        string rootsDisplay,
        string matchMode,
        bool useRegex,
        bool caseSensitive,
        int resolvedMaxResults,
        int maxScanSeconds,
        string? unusedRipgrepPathNote,
        bool sourceScope,
        CancellationToken cancellationToken)
    {
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        Regex? regex = null;
        if (useRegex)
        {
            try
            {
                var regexOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant;
                if (!caseSensitive)
                {
                    regexOptions |= RegexOptions.IgnoreCase;
                }

                regex = new Regex(pattern, regexOptions);
            }
            catch (ArgumentException ex)
            {
                _logger.LogWarning("SearchCode invalid regex: scanId={ScanId}", session.Id);
                return ToolTelemetry.TraceFailureAndReturn(nameof(SearchCode), $"Error: Invalid regex pattern: {ex.Message}");
            }
        }

        _logger.LogInformation("SearchCode started: scanId={ScanId} roots={RootCount}", session.Id, session.Roots.Count);

        var scan = new ManagedCodeSearch(
            _logger,
            session,
            resolvedMaxResults,
            line => regex is null ? line.Contains(pattern, comparison) : regex.IsMatch(line));
        await scan.ScanAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "SearchCode completed: scanId={ScanId} matches={Matches} scanned={FilesScanned} timedOut={TimedOut} fileErrors={FileErrors} directoryErrors={DirectoryErrors} directories={Directories} enumerated={FilesEnumerated} traversalMs={TraversalMs} readMs={ReadMs} elapsedMs={ElapsedMs}",
            session.Id,
            scan.MatchingLines,
            scan.FilesScanned,
            scan.TimedOut,
            scan.FileReadErrors,
            scan.DirectoryEnumerationErrors,
            scan.DirectoriesVisited,
            scan.FilesEnumerated,
            (long)scan.TraversalTime.TotalMilliseconds,
            (long)scan.ReadingTime.TotalMilliseconds,
            (long)scan.Elapsed.TotalMilliseconds);

        var report = FormatManagedSearch(scan, pattern, rootsDisplay, matchMode, maxScanSeconds);
        if (sourceScope && scan.MatchingLines == 0 && !session.Filter.Extensions.SetEquals([".cs"]))
        {
            report += Environment.NewLine + DiskScopeHint;
        }

        if (unusedRipgrepPathNote is not null)
        {
            report = unusedRipgrepPathNote + Environment.NewLine + report;
        }

        return ToolTelemetry.TraceAndReturn(nameof(SearchCode), report, success: !scan.HasFailures);
    }

    /// <summary>
    /// Resolves search roots. Explicit <paramref name="directoryPath"/> is a single full path.
    /// Otherwise <see cref="WorkspaceWatchRoots.Compute"/> combines the workspace and project directories.
    /// An empty list falls back to <paramref name="processCurrentDirectory"/>.
    /// </summary>
    internal static IReadOnlyList<string> ResolveSearchRoots(
        string? directoryPath,
        string? loadedFilePath,
        IEnumerable<string?>? projectFilePaths,
        string? processCurrentDirectory)
    {
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            return [Path.GetFullPath(directoryPath)];
        }

        var roots = WorkspaceWatchRoots.Compute(loadedFilePath, projectFilePaths);
        if (roots.Count > 0)
        {
            return roots;
        }

        var fallback = string.IsNullOrWhiteSpace(processCurrentDirectory)
            ? Environment.CurrentDirectory
            : processCurrentDirectory;
        return [Path.GetFullPath(fallback)];
    }

    private static string FormatRootsForDisplay(IReadOnlyList<string> roots)
    {
        if (roots.Count == 1)
        {
            return $"`{roots[0]}`";
        }

        const int MaxDisplayedRoots = 4;
        if (roots.Count > MaxDisplayedRoots)
        {
            return $"{roots.Count} search roots (including `{roots[0]}`)";
        }

        return string.Join("; ", roots.Select(static root => $"`{root}`"));
    }

    private static bool TryParseExcludedDirectories(string? names, out IReadOnlySet<string>? exclusions)
    {
        exclusions = null;
        if (names is null)
        {
            return true;
        }

        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in names.Split(',', StringSplitOptions.TrimEntries))
        {
            var name = entry.StartsWith("./", StringComparison.Ordinal) ? entry[2..] : entry;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".."
                || name.AsSpan().ContainsAny("*?[]{}\\/\"<>|:") || name.Any(char.IsControl))
            {
                return false;
            }

            entries.Add(entry);
        }

        exclusions = entries;
        return true;
    }

    private static bool TryParseExtensionFilter(
        string? includeExtensions,
        out (bool IncludeAll, HashSet<string> Extensions) filter)
    {
        var raw = string.IsNullOrWhiteSpace(includeExtensions) ? ".cs" : includeExtensions.Trim();
        filter = (raw == "*", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (filter.IncludeAll)
        {
            return true;
        }

        // Path.GetExtension returns only the final suffix. Passing an unvalidated name or glob to
        // the managed walk can silently exclude every file. See docs/field-feedback-2026-12/search.md.
        var values = raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var value in values)
        {
            var suffix = value.StartsWith("*.", StringComparison.Ordinal) ? value[2..]
                : value.StartsWith('.') ? value[1..] : value;
            if (suffix.Length == 0 || suffix.AsSpan().ContainsAny(".*?[]{}\\/\"<>|:") || suffix.Any(char.IsControl))
            {
                return false;
            }

            filter.Extensions.Add("." + suffix);
        }

        return filter.Extensions.Count > 0;
    }

    [McpServerTool(Name = "apply_patch", Title = "ApplyPatch")]
    [Description("Replaces oldString with newString. Default replaceAll=false. Honors C# source encoding settings.")]
    public async Task<string> ApplyPatch(
        [Description("Path to the file to patch.")] string filePath,
        [Description("Source fragment to find.")] string oldString,
        [Description("Replacement text.")] string newString,
        [Description("When true, replace all matches; when false, only the first.")] bool replaceAll = false,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        var fullPath = filePath;
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), "Error: `filePath` is empty.");
            }

            if (string.IsNullOrEmpty(oldString))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), "Error: `oldString` is empty.");
            }

            fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!File.Exists(fullPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), $"Error: File not found: `{fullPath}`");
            }

            var oldNorm = PatchMatchHelper.NormalizeLineEndings(oldString);
            var newNorm = PatchMatchHelper.NormalizeLineEndings(newString ?? string.Empty);
            const int MaxAttempts = 2;
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var result = await TryApplyPatchAsync(
                    fullPath,
                    oldNorm,
                    newNorm,
                    replaceAll,
                    retrying: attempt > 0,
                    started,
                    cancellationToken);
                if (result is { } patch)
                {
                    return ToolTelemetry.TraceAndReturn(nameof(ApplyPatch), patch.Message, patch.Success);
                }
            }

            return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), PatchConflictMessage);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("ApplyPatch cancelled after {ElapsedMs}ms", started.ElapsedMilliseconds);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), "ApplyPatch was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError("ApplyPatch failed after {ElapsedMs}ms with {ExceptionType}", started.ElapsedMilliseconds, ex.GetType().Name);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ApplyPatch), $"Error: {ex.Message}");
        }
    }

    [McpServerTool(Name = "run_format", Title = "RunFormat")]
    [Description("Runs dotnet format. Executes a process. Directories are allowed. verifyOnly checks without writing.")]
    public async Task<string> RunFormat(
        [Description("Path to a .sln, .slnx, .csproj, or directory.")] string workspacePath,
        [Description("When true, check formatting without changing files.")] bool verifyOnly = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(RunFormat), "Error: `workspacePath` is empty.");
            }

            var fullPath = Path.GetFullPath(workspacePath);
            var workingDirectory = Directory.Exists(fullPath)
                ? WorkspaceRootResolver.ResolveDotNetWorkingDirectory(
                    WorkspaceRootResolver.FindSolutionOrProjectInDirectory(fullPath) ?? fullPath)
                : WorkspaceRootResolver.ResolveDotNetWorkingDirectory(fullPath);

            if (!Directory.Exists(workingDirectory))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(RunFormat), $"Error: Working directory not found: `{workingDirectory}`");
            }

            var args = new StringBuilder("format ");
            args.Append('"').Append(fullPath).Append('"');
            if (verifyOnly)
            {
                args.Append(" --verify-no-changes");
            }

            var run = await DotNetCliRunner.RunWithMetadataAsync(
                args.ToString(),
                workingDirectory,
                cancellationToken,
                TimeSpan.FromSeconds(DotNetCliRunner.DefaultTimeoutSeconds)).ConfigureAwait(false);

            var stdout = run.CombinedOutput;
            var processExitCode = run.ExitCode;
            var result = new StringBuilder();
            result.AppendLine(run.RunMetadata);
            result.AppendLine($"ExitCode: {processExitCode}");
            result.AppendLine($"Mode: {(verifyOnly ? "verify-only" : "apply")}");
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                result.AppendLine().AppendLine("Output:").AppendLine(stdout);
            }

            return ToolTelemetry.TraceAndReturn(
                nameof(RunFormat),
                result.ToString().TrimEnd(),
                success: processExitCode == 0 && !run.TimedOut && !run.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(RunFormat), "RunFormat was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RunFormat failed for {WorkspacePath}", workspacePath);
            return ToolTelemetry.TraceFailureAndReturn(nameof(RunFormat), $"Error: {ex.Message}");
        }
    }

    [McpServerTool(Name = "rename_symbol", Title = "RenameSymbol")]
    [Description(
        "Rename C# symbol. previewOnly=true default. Overloads: line+column together.")]
    public async Task<string> RenameSymbol(
        [Description("C# file with the symbol.")] string filePath,
        [Description("Current name.")] string symbolName,
        [Description("New name.")] string newName,
        [Description("project or solution.")] string scope = "project",
        [Description("Default true; false writes.")] bool previewOnly = true,
        [Description("1-based; with column.")] int? line = null,
        [Description("1-based; with line.")] int? column = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(symbolName) || string.IsNullOrWhiteSpace(newName))
            {
                _logger.LogWarning(
                    "RenameSymbol rejected: missing arguments (filePath empty={NoPath}, symbolName empty={NoSym}, newName empty={NoNew}).",
                    string.IsNullOrWhiteSpace(filePath),
                    string.IsNullOrWhiteSpace(symbolName),
                    string.IsNullOrWhiteSpace(newName));
                return RenameResult("Error: `filePath`, `symbolName`, and `newName` are required.", success: false);
            }

            var normalizedScope = scope.Trim().ToLowerInvariant();
            if (normalizedScope is not ("project" or "solution"))
            {
                _logger.LogWarning(
                    "RenameSymbol rejected: invalid scope `{Scope}` for `{SymbolName}` -> `{NewName}` in `{FilePath}`.",
                    scope,
                    symbolName,
                    newName,
                    filePath);
                return RenameResult("Error: `scope` must be either `project` or `solution`.", success: false);
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            var document = await _solutionManager.FindDocumentAsync(fullPath, cancellationToken);
            if (document is null)
            {
                _logger.LogWarning(
                    "RenameSymbol: document not in workspace for `{SymbolName}` -> `{NewName}` (file `{FilePath}`).",
                    symbolName,
                    newName,
                    filePath);
                return RenameResult($"Error: Document not found in workspace: `{fullPath}`", success: false);
            }

            var publishedDocument = document;
            var publishedSolution = publishedDocument.Project.Solution;
            var searchSolution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false)
                ?? publishedSolution;
            document = searchSolution.GetDocument(publishedDocument.Id) ?? publishedDocument;

            var (selection, selectError) = await SymbolSelectionHelper
                .TrySelectForRenameAsync(document, symbolName, line, column, cancellationToken)
                .ConfigureAwait(false);
            if (selectError is not null)
            {
                _logger.LogWarning(
                    "RenameSymbol: selection failed for `{SymbolName}` -> `{NewName}` in `{FilePath}`: {Error}",
                    symbolName,
                    newName,
                    filePath,
                    selectError);
                return RenameResult(selectError, success: false);
            }

            if (selection is null)
            {
                return RenameResult($"Error: Symbol `{symbolName}` not found.", success: false);
            }

            var renameOptions = new SymbolRenameOptions();
            var (renamePair, _) = await WorkspaceAnalyzerSanitizer.WithSanitizedRetryAsync(
                async sol =>
                {
                    var mappedSymbol = ReferenceEquals(sol, document.Project.Solution)
                        ? selection.Symbol
                        : await RemapRenameTargetAsync(
                            sol,
                            publishedDocument.Id,
                            fullPath,
                            symbolName,
                            line,
                            column,
                            selection.AbsolutePosition,
                            cancellationToken).ConfigureAwait(false);
                    var renamed = await Renamer.RenameSymbolAsync(
                        sol,
                        mappedSymbol,
                        renameOptions,
                        newName,
                        cancellationToken).ConfigureAwait(false);
                    return (Base: sol, Renamed: renamed);
                },
                () => _solutionManager.GetSanitizedPublishedSolution(),
                searchSolution,
                cancellationToken).ConfigureAwait(false);

            var persistSolution = await CopyDocumentTextChangesAsync(
                renamePair.Base,
                renamePair.Renamed,
                publishedSolution,
                normalizedScope == "project" ? publishedDocument.Project.Id : null,
                cancellationToken).ConfigureAwait(false);
            if (previewOnly)
            {
                var preview = new StringBuilder();
                preview.AppendLine($"Symbol: `{symbolName}` -> `{newName}`");
                preview.AppendLine($"Target: `{SymbolDeclarationResolver.GetSymbolFqn(selection.Symbol)}`");
                preview.AppendLine($"Scope: {normalizedScope}");
                await AppendRenamePreviewAsync(preview, publishedDocument, persistSolution, cancellationToken)
                    .ConfigureAwait(false);
                return RenameResult(preview.ToString().TrimEnd(), success: true);
            }

            var write = await _solutionManager.ApplySolutionChangesToDiskAsync(
                publishedSolution,
                persistSolution,
                cancellationToken);
            if (!write.IsFullSuccess)
            {
                return RenameResult(
                    write.FormatAdapterMessage($"Rename `{symbolName}` -> `{newName}` was not fully applied."),
                    success: false);
            }

            return RenameResult(
                $"Rename applied: `{symbolName}` -> `{newName}`. Updated files: {write.SavedPaths.Count}.",
                success: true);
        }
        catch (OperationCanceledException)
        {
            return RenameResult("RenameSymbol was cancelled.", success: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RenameSymbol failed for {SymbolName} in {FilePath}", symbolName, filePath);
            return RenameResult($"Error: {ex.Message}", success: false);
        }
    }

    [McpServerTool(Name = "list_projects", Title = "ListProjects")]
    [Description("Lists projects from the loaded workspace, including TFMs and project references.")]
    public async Task<string> ListProjects(
        [Description("Optional .sln/.slnx/.csproj. When set, the workspace is loaded first.")] string? workspacePath = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var snapshot = string.IsNullOrWhiteSpace(workspacePath)
                ? await _solutionManager.GetProjectListSnapshotAsync(cancellationToken).ConfigureAwait(false)
                : (await _solutionManager.LoadAndPrepareAsync(
                    workspacePath,
                    shadowCopyInSolutionAnalyzers: false,
                    cancellationToken).ConfigureAwait(false)).PublishedProjectList;
            if (snapshot.Solution is not { } solution)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(ListProjects),
                    snapshot.UnavailableMessage!);
            }

            var sb = new StringBuilder();
            foreach (var project in solution.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (tfm, outputType) = snapshot.Metadata.GetValueOrDefault(project.Id);
                var projectPath = project.FilePath ?? "(unknown path)";

                var refs = project.ProjectReferences
                    .Select(r => solution.GetProject(r.ProjectId)?.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();

                sb.AppendLine($"- {project.Name}");
                sb.AppendLine($"  Path: {projectPath}");
                sb.AppendLine($"  TFM: {tfm ?? "(unknown)"}");
                sb.AppendLine($"  OutputType: {outputType ?? "(unknown)"}");
                sb.AppendLine($"  References: {(refs.Count == 0 ? "(none)" : string.Join(", ", refs))}");
            }

            return ToolTelemetry.TraceAndReturn(nameof(ListProjects), sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ListProjects failed for {WorkspacePath}", workspacePath);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ListProjects), $"Error: {ex.Message}");
        }
    }

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public Task<string> GetProjectGraph(string? workspacePath, CancellationToken cancellationToken) =>
        GetProjectGraph(workspacePath, project: null, cancellationToken: cancellationToken);

    [McpServerTool(Name = "get_project_graph", Title = "GetProjectGraph")]
    [Description("Project graph or one project's direct dependencies, dependents and optional inputs.")]
    public async Task<string> GetProjectGraph(
        [Description("Workspace to load first.")] string? workspacePath = null,
        [Description("Exact name or project path.")] string? project = null,
        [Description("List source paths for project.")] bool includeDocuments = false,
        [Description("List metadata references for project.")] bool includeMetadataReferences = false,
        [Description("Rows to skip across project sections.")] int offset = 0,
        [Description("Project rows per page, 1–500.")] int pageSize = ProjectGraphReport.DefaultPageSize,
        [Description("Summarize compiler diagnostics for project.")] bool includeCompilationHealth = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (offset < 0 || pageSize is < 1 or > 500)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetProjectGraph),
                    "Error: `offset` must be non-negative and `pageSize` must be between 1 and 500.");
            }

            if (string.IsNullOrWhiteSpace(project)
                && (includeDocuments || includeMetadataReferences || includeCompilationHealth
                    || offset != 0 || pageSize != ProjectGraphReport.DefaultPageSize))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetProjectGraph),
                    "Error: Supply `project` to list inputs, check compilation health or page project details.");
            }

            workspacePath = string.IsNullOrWhiteSpace(workspacePath) ? null : workspacePath;
            var loaded = workspacePath is null
                ? null
                : await _solutionManager.LoadAsync(workspacePath, cancellationToken).ConfigureAwait(false);
            Solution? solution;
            if (includeCompilationHealth)
            {
                solution = await _solutionManager.GetSanitizedPublishedSolutionAsync(cancellationToken).ConfigureAwait(false);
                // A concurrent load may replace the workspace between loading it and synchronizing saved edits.
                if (loaded is not null && solution is not null && solution.Id != loaded.Id)
                {
                    return ToolTelemetry.TraceFailureAndReturn(
                        nameof(GetProjectGraph),
                        "Error: The workspace changed while checking compilation health. Retry with the requested workspace.");
                }
            }
            else
            {
                solution = loaded ?? _solutionManager.GetCurrentSolution();
            }

            if (solution is null)
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(GetProjectGraph),
                    _solutionManager.FormatNoPublishedSolutionMessage("Error: No workspace loaded."));
            }

            if (string.IsNullOrWhiteSpace(project))
            {
                return ToolTelemetry.TraceAndReturn(nameof(GetProjectGraph), ProjectGraphReport.Overview(solution, cancellationToken));
            }

            var (selected, report) = ProjectGraphReport.ForProject(
                solution,
                workspacePath ?? solution.FilePath ?? _solutionManager.GetLoadedWorkspacePath(),
                project.Trim(),
                includeDocuments,
                includeMetadataReferences,
                offset,
                pageSize,
                cancellationToken);
            if (includeCompilationHealth && selected is not null)
            {
                var health = await CompilationHealthReport.ForProjectAsync(selected, cancellationToken).ConfigureAwait(false);
                report += Environment.NewLine + health;
            }

            return ToolTelemetry.TraceAndReturn(nameof(GetProjectGraph), report, success: selected is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "GetProjectGraph failed for {WorkspacePath}", workspacePath);
            return ToolTelemetry.TraceFailureAndReturn(nameof(GetProjectGraph), $"Error: {ex.Message}");
        }
    }

    [McpServerTool(Name = "tail_tool_log", Title = "TailToolLog")]
    [Description("Reads the latest MCP server log from the resolved user log directory.")]
    public Task<string> TailToolLog(
        [Description("Lines to return from the end.")] int lastNLines = 200,
        [Description("Case-insensitive keyword filter applied before the tail.")] string? filterKeyword = null,
        [Description("Older log page. Repeat the file and filter.")] string? logCursor = null,
        CancellationToken cancellationToken = default) =>
        ReadLogTailCore(nameof(TailToolLog), filePath: null, lastNLines, filterKeyword, logCursor, cancellationToken);

    [McpServerTool(Name = "manage_agent_scratchpad", Title = "ManageAgentScratchpad")]
    [Description("Reads, writes, appends, or clears .agent_memory/scratchpad.md under process CWD. Writes files.")]
    public async Task<string> ManageAgentScratchpad(
        [Description("Action: read, write, append, or clear.")] string action,
        [Description("Text payload for write and append.")] string? content = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(action))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(ManageAgentScratchpad), "Error: `action` is empty.");
            }

            var normalizedAction = action.Trim().ToLowerInvariant();
            if (normalizedAction is not ("read" or "write" or "append" or "clear"))
            {
                return ToolTelemetry.TraceFailureAndReturn(
                    nameof(ManageAgentScratchpad),
                    "Error: Invalid `action`. Allowed values are `read`, `write`, `append`, `clear`.");
            }

            var memoryDirectory = Path.Combine(Environment.CurrentDirectory, AgentMemoryDirectoryName);
            Directory.CreateDirectory(memoryDirectory);
            var scratchpadPath = Path.Combine(memoryDirectory, ScratchpadFileName);

            switch (normalizedAction)
            {
                case "read":
                {
                    if (!File.Exists(scratchpadPath))
                    {
                        return ToolTelemetry.TraceAndReturn(
                            nameof(ManageAgentScratchpad),
                            "Agent scratchpad is empty (file does not exist yet).");
                    }

                    var text = await File.ReadAllTextAsync(scratchpadPath, cancellationToken);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return ToolTelemetry.TraceAndReturn(
                            nameof(ManageAgentScratchpad),
                            "Agent scratchpad is empty.");
                    }

                    return ToolTelemetry.TraceAndReturn(nameof(ManageAgentScratchpad), text);
                }

                case "write":
                {
                    var text = content ?? string.Empty;
                    await File.WriteAllTextAsync(scratchpadPath, text, cancellationToken);
                    return ToolTelemetry.TraceAndReturn(
                        nameof(ManageAgentScratchpad),
                        $"Scratchpad saved ({text.Length} chars) to `{scratchpadPath}`.");
                }

                case "append":
                {
                    var text = content ?? string.Empty;
                    if (!File.Exists(scratchpadPath))
                    {
                        await File.WriteAllTextAsync(scratchpadPath, text, cancellationToken);
                        return ToolTelemetry.TraceAndReturn(
                            nameof(ManageAgentScratchpad),
                            $"Scratchpad created and appended ({text.Length} chars) to `{scratchpadPath}`.");
                    }

                    await File.AppendAllTextAsync(scratchpadPath, Environment.NewLine + text, cancellationToken);
                    return ToolTelemetry.TraceAndReturn(
                        nameof(ManageAgentScratchpad),
                        $"Scratchpad appended ({text.Length} chars) to `{scratchpadPath}`.");
                }

                case "clear":
                {
                    if (File.Exists(scratchpadPath))
                    {
                        File.Delete(scratchpadPath);
                    }

                    return ToolTelemetry.TraceAndReturn(
                        nameof(ManageAgentScratchpad),
                        "Agent scratchpad cleared.");
                }
            }

            return ToolTelemetry.TraceFailureAndReturn(nameof(ManageAgentScratchpad), "Error: Unsupported action.");
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(ManageAgentScratchpad), "Scratchpad operation was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ManageAgentScratchpad failed for action {Action}", action);
            return ToolTelemetry.TraceFailureAndReturn(nameof(ManageAgentScratchpad), $"Error: {ex.Message}");
        }
    }

    private Task<string> ReadLogTailCore(
        string toolName,
        string? filePath,
        int lastNLines,
        string? filterKeyword,
        string? logCursor,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();

        Task<string> Complete(string result, bool success = true)
        {
            ToolTelemetry.LogTailOutcome(toolName, result.Length, success, Stopwatch.GetElapsedTime(started));
            return Task.FromResult(result);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                var logsDirectory = ServerUserDirectories.FromEnvironment().LogDirectory;
                if (!Directory.Exists(logsDirectory))
                {
                    return Complete($"Error: Logs directory not found: `{logsDirectory}`", success: false);
                }

                filePath = Directory.EnumerateFiles(logsDirectory, "mcp-*.log", SearchOption.TopDirectoryOnly)
                    .Select(path => new FileInfo(path))
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .FirstOrDefault()?.FullName;
                if (filePath is null)
                {
                    return Complete("No `mcp-*.log` files found.");
                }
            }

            if (lastNLines <= 0)
            {
                return Complete("`lastNLines` must be greater than 0.", success: false);
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!File.Exists(fullPath))
            {
                return Complete($"File not found: `{fullPath}`", success: false);
            }

            var result = LogTailReader.ReadTail(fullPath, lastNLines, filterKeyword, logCursor, cancellationToken);
            if (string.IsNullOrEmpty(result))
            {
                var hasFilter = !string.IsNullOrWhiteSpace(filterKeyword);
                var filterInfo = hasFilter ? $" for filter `{filterKeyword}`" : string.Empty;
                return Complete($"No lines found{filterInfo} in `{fullPath}`.");
            }

            return Complete(result);
        }
        catch (OperationCanceledException)
        {
            return Complete("Log tail read was cancelled.", success: false);
        }
        catch (Exception ex)
        {
            _logger.LogError("{ToolName} failed with {ExceptionType}", toolName, ex.GetType().Name);
            return Complete($"Error ({ex.GetType().Name}): {ex.Message}", success: false);
        }
    }

    private const string PatchConflictMessage = "Error: Patch conflict: the file changed while it was being edited. Read it again before retrying.";

    private async Task<(string Message, bool Success)?> TryApplyPatchAsync(
        string fullPath,
        string oldNorm,
        string newNorm,
        bool replaceAll,
        bool retrying,
        Stopwatch started,
        CancellationToken cancellationToken)
    {
        var fragments = (oldNorm, newNorm);
        var source = await _solutionManager.ReadPatchSourceAsync(fullPath, fragments, cancellationToken);
        var sourceRaw = source.Text;
        _logger.LogInformation(
            "ApplyPatch start oldLen={OldLen} newLen={NewLen} sourceLen={SourceLen}",
            oldNorm.Length,
            newNorm.Length,
            sourceRaw.Length);

        string? updatedRaw;
        var usedFlexible = false;
        var replacementCount = 0;
        bool hasUntouchedNonAscii;
        try
        {
            updatedRaw = PatchMatchHelper.ApplyPatchWithFlexibleFallback(
                sourceRaw,
                oldNorm,
                newNorm,
                replaceAll,
                out usedFlexible,
                out var matched,
                out replacementCount,
                out hasUntouchedNonAscii,
                cancellationToken);
            if (!matched)
            {
                _logger.LogWarning("ApplyPatch could not match oldString after {ElapsedMs}ms", started.ElapsedMilliseconds);
                var message = retrying
                    ? PatchConflictMessage
                    : "Error: `oldString` was not found in the file (exact or whitespace-tolerant). Copy from read_file/read_file_range when possible.";
                return (message, false);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            _logger.LogWarning("ApplyPatch regex match timed out after {ElapsedMs}ms", started.ElapsedMilliseconds);
            return ("Error: Patch match timed out; try a shorter or more specific `oldString`.", false);
        }

        _logger.LogInformation(
            "ApplyPatch matched replacements={ReplacementCount} usedFlexible={UsedFlexible} matchMs={ElapsedMs}",
            replacementCount,
            usedFlexible,
            started.ElapsedMilliseconds);

        if (string.Equals(sourceRaw, updatedRaw, StringComparison.Ordinal))
        {
            return ("No changes were applied.", true);
        }

        var write = await _solutionManager.TryApplyPatchTextAsync(
            fullPath,
            source,
            updatedRaw!,
            hasUntouchedNonAscii,
            fragments,
            cancellationToken);
        if (write is null)
        {
            return null;
        }

        if (!write.IsFullSuccess)
        {
            var message = write.FormatAdapterMessage("Patch matched but workspace write was not fully applied.");
            return (write.Status == WorkspaceWriteStatus.Skipped ? _solutionManager.WithDiskSyncNotes(message) : message, false);
        }

        var writeMs = started.ElapsedMilliseconds;
        _logger.LogInformation(
            "ApplyPatch wrote replacements={ReplacementCount} writeMs={WriteMs} workspaceMs={TotalMs}",
            replacementCount,
            writeMs,
            started.ElapsedMilliseconds);
        var note = usedFlexible ? " (whitespace-tolerant match)" : string.Empty;
        return ($"Patch applied successfully to `{fullPath}` ({replacementCount} replacement(s)).{note}{write.EncodingNotice}", true);
    }

    private const int RenameOutputLimit = 16_000;

    private static string RenameResult(string message, bool success)
    {
        const string Notice = "\n[!] Rename output truncated.";
        if (message.Length > RenameOutputLimit)
        {
            var end = RenameOutputLimit - Notice.Length;
            if (char.IsHighSurrogate(message[end - 1]))
            {
                end--;
            }

            message = message[..end] + Notice;
        }

        return ToolTelemetry.TraceAndReturn(nameof(RenameSymbol), message, success);
    }

    private static async Task AppendRenamePreviewAsync(
        StringBuilder preview,
        Document target,
        Solution after,
        CancellationToken cancellationToken)
    {
        const int LocationLimit = 100;
        var before = target.Project.Solution;
        var paths = new HashSet<string>(InputPathCanon.Comparer);
        var details = new StringBuilder();
        var count = 0;
        var changedIds = after.GetChanges(before).GetProjectChanges()
            .SelectMany(change => change.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            .OrderByDescending(id => id == target.Id);
        foreach (var id in changedIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = after.GetDocument(id)!;
            if (document.FilePath is not { } path || paths.Contains(path))
            {
                continue;
            }

            var original = before.GetDocument(id)!;
            var text = await original.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var changes = await document.GetTextChangesAsync(original, cancellationToken).ConfigureAwait(false);
            foreach (var change in changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                paths.Add(path);
                count++;
                if (count > LocationLimit || details.Length >= RenameOutputLimit)
                {
                    continue;
                }

                var position = text.Lines.GetLinePosition(change.Span.Start);
                details.Append($"- {path}:{position.Line + 1}:{position.Character + 1} ");
                details.AppendLine($"`{text.ToString(change.Span)}` -> `{change.NewText}`");
            }
        }

        preview.AppendLine($"Affected locations: {count} in {paths.Count} file(s)");
        preview.Append(details);
        if (count > LocationLimit)
        {
            preview.AppendLine($"[!] Preview truncated to the first {LocationLimit} changes.");
        }
    }

    private static async Task<Solution> CopyDocumentTextChangesAsync(
        Solution fromBase,
        Solution fromNew,
        Solution onto,
        ProjectId? targetProjectId,
        CancellationToken cancellationToken)
    {
        var result = onto;
        foreach (var projectChange in fromNew.GetChanges(fromBase).GetProjectChanges())
        {
            if (targetProjectId is not null && projectChange.ProjectId != targetProjectId)
            {
                continue;
            }

            foreach (var docId in projectChange.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            {
                var newDoc = fromNew.GetDocument(docId);
                if (newDoc is null || result.GetDocument(docId) is null)
                {
                    continue;
                }

                var newText = await newDoc.GetTextAsync(cancellationToken).ConfigureAwait(false);
                result = result.WithDocumentText(docId, newText);
            }
        }

        return result;
    }

    private static async Task<ISymbol> RemapRenameTargetAsync(
        Solution solution,
        DocumentId documentId,
        string fullPath,
        string symbolName,
        int? line,
        int? column,
        int? absolutePosition,
        CancellationToken cancellationToken)
    {
        var mapped = solution.GetDocument(documentId)
            ?? throw new InvalidOperationException(
                $"Document `{fullPath}` is not in the sanitized solution snapshot.");

        if (absolutePosition is int position)
        {
            var mappedRoot = await mapped.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "Failed to obtain syntax root for the sanitized solution snapshot.");
            var mappedModel = await mapped.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "Failed to obtain semantic model for the sanitized solution snapshot.");
            return SourcePositionHelper.GetSymbolAtPosition(mappedModel, mappedRoot, position, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Symbol `{symbolName}` was not found at the requested position in the sanitized solution snapshot.");
        }

        var (selection, error) = await SymbolSelectionHelper
            .TrySelectForRenameAsync(mapped, symbolName, line, column, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null || selection is null)
        {
            throw new InvalidOperationException(
                error ?? $"Symbol `{symbolName}` was not found in the sanitized solution snapshot.");
        }

        return selection.Symbol;
    }

    private async Task<string> ListMatchingFilesAsync(
        Solution? solution,
        SearchScope scope,
        string filePattern,
        string? excludeDirectories,
        int? maxResults,
        string? after,
        int maxScanSeconds,
        CancellationToken cancellationToken)
    {
        if (!TryParseExcludedDirectories(excludeDirectories, out var exclusions))
        {
            return ToolTelemetry.TraceFailureAndReturn(
                nameof(ListDirectoryTree),
                "Error: Invalid `excludeDirectories`. Use comma-separated names or ./Name for a direct child.");
        }

        var limit = NavigationListingHelper.ResolveMaxResults(maxResults, _solutionManager.FileSettings.MaxResults);
        var listing = new FileNameListing(filePattern, after, limit);
        var session = new CodeSearchSession(scope.Roots, ExcludedDirectories, (true, []), maxScanSeconds, SearchClock)
        {
            ExtraExclusions = exclusions,
        };
        session.IncludeExactFiles(scope, cancellationToken);
        var scan = new ManagedCodeSearch(_logger, session, listing);
        await scan.ScanAsync(cancellationToken).ConfigureAwait(false);

        var result = new StringBuilder();
        if (scan.HasFailures)
        {
            result.AppendLine("[!] Results are partial. Absence is inconclusive.");
            if (scan.TimedOut)
            {
                result.AppendLine($"[!] Search timed out after {maxScanSeconds}s.");
            }

            AppendManagedFailures(result, scan);
        }

        var description = scope.Description ?? FormatRootsForDisplay(scope.Roots);
        result.AppendLine($"Found {listing.Count} file(s) in {description}. Showing {listing.Paths.Count}.");
        if (maxResults is int requested && requested != limit)
        {
            result.AppendLine(FormatClampedLimit(requested, limit));
        }

        if (scope.Solution is not null && listing.Count == 0 && !Path.GetExtension(filePattern).Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            result.AppendLine(DiskScopeHint);
        }

        foreach (var path in listing.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var projects = solution is null ? string.Empty : FileNameListing.Owners(solution, path);
            result.AppendLine(projects.Length == 0 ? path : $"{path} (Projects: {projects})");
        }

        if (listing.Next is { } next)
        {
            result.AppendLine($"[!] More files. Repeat with `after`=`{next}`.");
        }

        var body = result.ToString().TrimEnd();
        if (scope.Solution is { } source)
        {
            body = _solutionManager.WithSearchCoverage(source, body);
        }

        return ToolTelemetry.TraceAndReturn(nameof(ListDirectoryTree), body, success: !scan.HasFailures);
    }

    private static void AppendDirectoryTree(
        StringBuilder sb,
        DirectoryInfo directory,
        string indent,
        int currentDepth,
        int maxDepth)
    {
        if (currentDepth >= maxDepth)
        {
            return;
        }

        var childDirectories = directory.GetDirectories()
            .Where(d => !ExcludedDirectories.Contains(d.Name))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var files = directory.GetFiles()
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var entriesCount = childDirectories.Count + files.Count;
        var index = 0;

        foreach (var dir in childDirectories)
        {
            var isLast = ++index == entriesCount;
            var branch = isLast ? "└── " : "├── ";
            sb.AppendLine($"{indent}{branch}{dir.Name}/");
            AppendDirectoryTree(sb, dir, indent + (isLast ? "    " : "│   "), currentDepth + 1, maxDepth);
        }

        foreach (var file in files)
        {
            var isLast = ++index == entriesCount;
            var branch = isLast ? "└── " : "├── ";
            sb.AppendLine($"{indent}{branch}{file.Name}");
        }
    }

    private static readonly JsonSerializerOptions _gitPathJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<UtilityTools> _logger;
    private readonly SolutionManager _solutionManager;
}

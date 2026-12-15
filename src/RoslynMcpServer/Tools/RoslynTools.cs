using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Services;

namespace RoslynMcpServer.Tools;

public sealed class RoslynTools
{
    private readonly ILogger<RoslynTools> _logger;
    private readonly SolutionManager _solutionManager;

    public RoslynTools(ILogger<RoslynTools> logger, SolutionManager solutionManager)
    {
        _logger = logger;
        _solutionManager = solutionManager;
    }

    [McpServerTool(Name = "get_file_content", Title = "Read source file")]
    [Description("Reads a file from disk. Truncated previews start with the actual line range and continuation. No workspace required.")]
    public async Task<string> GetFileContent(
        [Description("Path to the file to read.")]
        string filePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetFileContent), "Error: `filePath` is empty.");
            }

            var fullPath = _solutionManager.ResolvePathAgainstWorkspace(filePath);
            if (!File.Exists(fullPath))
            {
                return ToolTelemetry.TraceFailureAndReturn(nameof(GetFileContent), $"File not found: `{filePath}`");
            }

            using var reader = new StreamReader(new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4_096,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan));
            var preview = await FileContentPreview.ReadAsync(reader, cancellationToken).ConfigureAwait(false);
            var content = preview.Content;
            if (preview.IsTruncated)
            {
                // Clients can clip the end of the response, so put the range and restart line first.
                var continuation = preview switch
                {
                    { OnlyFinalLineBreakOmitted: true } => ". Only the final line break was omitted.",
                    { IsPartialLine: true } => $" (last line partial). Use `read_file_range` with `startLine={preview.LastLine}` or a local editor for a long line.",
                    _ => $". Continue with `read_file_range` at `startLine={preview.LastLine + 1}`.",
                };
                content = $"[!] File content truncated. Showing lines 1-{preview.LastLine}{continuation}"
                    + Environment.NewLine + Environment.NewLine + content;
            }

            return ToolTelemetry.TraceAndReturn(nameof(GetFileContent), content);
        }
        catch (OperationCanceledException)
        {
            return ToolTelemetry.TraceFailureAndReturn(nameof(GetFileContent), "`get_file_content` was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read file content for {FilePath}", filePath);
            return ToolTelemetry.TraceFailureAndReturn(nameof(GetFileContent), $"Failed to read file `{filePath}`: {ex.Message}");
        }
    }
}

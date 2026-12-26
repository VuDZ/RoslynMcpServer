using Serilog;
using Serilog.Events;
using RoslynMcpServer.Diagnostics.UsageStatistics.Models;

namespace RoslynMcpServer.Diagnostics;

/// <summary>
/// Logs compact MCP tool outcomes to the file sink (not a dump of the full tool response).
/// Set <c>ROSLYN_MCP_LOG_TOOL_OUTPUT=full</c> to log entire responses at Information except for log reads.
/// </summary>
public static class ToolTelemetry
{
    /// <summary>
    /// Logs output metrics, then returns <paramref name="result"/> unchanged.
    /// </summary>
    public static string TraceAndReturn(string toolName, string result) =>
        TraceAndReturn(toolName, result, success: true);

    public static void LogOutput(string toolName, string? result) =>
        LogOutput(toolName, result, success: true);

    internal static UsageToolCall? SetUsageCall(UsageToolCall? call)
    {
        var previous = _usageCall.Value;
        _usageCall.Value = call;
        return previous;
    }

    internal static void MarkUnsuccessful()
    {
        if (_usageCall.Value is { } call)
        {
            call.Unsuccessful = true;
        }
    }

    // Even the first line or a single highlight can feed subsequent reads of the same log.
    // Accept only metrics, including when full output logging is enabled (docs/field-feedback-2026-12/verification-175/logs.md).
    internal static void LogTailOutcome(string toolName, int length, bool success, TimeSpan elapsed)
    {
        if (!success)
        {
            MarkUnsuccessful();
        }

        Log.Write(
            success ? LogEventLevel.Information : LogEventLevel.Warning,
            "MCP tool {ToolName} | status={Status} | chars={OutputLengthChars} tokens~={EstimatedTokens} elapsedMs={ElapsedMs:F2}",
            toolName,
            success ? "ok" : "failed",
            length,
            (length + 3) / 4,
            elapsed.TotalMilliseconds);
    }

    internal static string TraceFailureAndReturn(string toolName, string result) =>
        TraceAndReturn(toolName, result, success: false);

    internal static string TraceAndReturn(string toolName, string result, bool success)
    {
        if (!success)
        {
            MarkUnsuccessful();
        }

        LogOutput(toolName, result, success);
        return result;
    }

    private static void LogOutput(string toolName, string? result, bool success)
    {
        var text = result ?? string.Empty;
        // Arbitrary file contents can look like an error report. Only workspace loads need parsed project counts.
        var summary = success ? "status=ok" : "status=failed";
        if (success && toolName == nameof(Tools.WorkspaceTools.LoadWorkspace))
        {
            summary = ToolLogAnalyzer.BuildSummaryLine(text);
        }

        Log.Write(
            success ? LogEventLevel.Information : LogEventLevel.Warning,
            "MCP tool {ToolName} | {Summary} | chars={OutputLengthChars} tokens~={EstimatedTokens}",
            toolName,
            summary,
            text.Length,
            (text.Length + 3) / 4);

        if (text.Length > 0 && ToolLogAnalyzer.ShouldLogFullOutput())
        {
            Log.Information("MCP tool {ToolName} full output:\n{Body}", toolName, text);
        }
    }

    private static readonly AsyncLocal<UsageToolCall?> _usageCall = new();
}

using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics.Models;
using RoslynMcpServer.Services;
using RoslynMcpServer.Tests.Support;
using RoslynMcpServer.Tools;
using Serilog;
using Xunit;

namespace RoslynMcpServer.Tests.Logging;

// The logger and log directory are process-wide. Other tests must not write into this fixture's log.
[Collection(ProcessCurrentDirectoryCollection.Name)]
public sealed class LogTailTelemetryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("full")]
    public async Task Repeated_reads_of_the_active_log_do_not_append_matches(string? outputMode)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "mcp-synthetic.log");
        var previousDirectory = Environment.GetEnvironmentVariable("ROSLYN_MCP_LOG_DIR");
        var previousMode = Environment.GetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT");
        var previousLogger = Log.Logger;
        try
        {
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT", outputMode);
            const string firstLine = "synthetic-first-line";
            const string warning = "warning: synthetic-diagnostic";
            var original = firstLine + Environment.NewLine + warning;
            await File.WriteAllTextAsync(path, original + Environment.NewLine);
            using var logger = new LoggerConfiguration()
                .WriteTo.File(path, shared: true, outputTemplate: "{Message:lj}{NewLine}")
                .CreateLogger();
            Log.Logger = logger;

            var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
            Assert.Equal(original, await tools.ReadLogTail(path));
            Assert.Equal(warning, await tools.TailToolLog(filterKeyword: "synthetic-diagnostic"));
            Assert.Equal(warning, await tools.ReadLogTail(filterKeyword: "synthetic-diagnostic"));
            Assert.Equal(warning, await tools.TailToolLog(filterKeyword: "synthetic-diagnostic"));
            Assert.Equal(
                $"No lines found for filter `missing-filter` in `{path}`.",
                await tools.ReadLogTail(filterKeyword: "missing-filter"));
            await CheckFailureAsync(tools);

            ToolTelemetry.TraceAndReturn("OtherTool", "ordinary output\nwarning: unrelated-diagnostic");
            var log = LogTailReader.ReadTail(path, 200, filterKeyword: null, CancellationToken.None);
            var appended = log[original.Length..];
            Assert.DoesNotContain("synthetic-", appended, StringComparison.Ordinal);
            Assert.DoesNotContain("missing-filter", appended, StringComparison.Ordinal);
            Assert.Contains("MCP tool ReadLogTail | status=ok", appended, StringComparison.Ordinal);
            Assert.Contains("MCP tool TailToolLog | status=ok", appended, StringComparison.Ordinal);
            Assert.Contains("MCP tool TailToolLog | status=failed", appended, StringComparison.Ordinal);
            Assert.Contains("elapsedMs=", appended, StringComparison.Ordinal);
            Assert.Contains("unrelated-diagnostic", appended, StringComparison.Ordinal);
        }
        finally
        {
            Log.Logger = previousLogger;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT", previousMode);
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_DIR", previousDirectory);
            directory.Delete(recursive: true);
        }
    }

    private static async Task CheckFailureAsync(UtilityTools tools)
    {
        var call = new UsageToolCall
        {
            Id = 1,
            Name = "tail_tool_log",
            Started = TimeProvider.System.GetUtcNow(),
            Timestamp = TimeProvider.System.GetTimestamp(),
        };
        var previous = ToolTelemetry.SetUsageCall(call);
        try
        {
            var failure = await tools.TailToolLog(lastNLines: 0);
            Assert.Equal("`lastNLines` must be greater than 0.", failure);
            Assert.True(call.Unsuccessful);
        }
        finally
        {
            ToolTelemetry.SetUsageCall(previous);
        }
    }
}

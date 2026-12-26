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
            Assert.Equal(outputMode == "full", appended.Contains("unrelated-diagnostic", StringComparison.Ordinal));
        }
        finally
        {
            Log.Logger = previousLogger;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT", previousMode);
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_DIR", previousDirectory);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Large_filtered_tail_returns_the_newest_matches_with_a_continuation()
    {
        var path = Path.GetTempFileName();
        try
        {
            var payload = new string('x', 430);
            var lines = Enumerable.Range(1, 40000).Select(i => $"Platform {i:D5} {payload}");
            File.WriteAllLines(path, lines);
            var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
            var result = await tools.ReadLogTail(path, 40000, "platform");

            Assert.True(result.Length < 70000);
            Assert.Contains("Platform 40000", result, StringComparison.Ordinal);
            Assert.DoesNotContain("Platform 00001", result, StringComparison.Ordinal);
            Assert.Contains("logCursor=", result, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Both_log_tools_page_the_requested_matches_even_if_the_file_grows()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "mcp-pages.log");
        var previousDirectory = Environment.GetEnvironmentVariable("ROSLYN_MCP_LOG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_DIR", directory.FullName);
            var first = "MATCH " + new string('a', 35000);
            var second = "match " + new string('b', 35000);
            await File.WriteAllTextAsync(path, $"match outside\r{first}\r\nother\n{second}\nother\n");
            var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
            var page = await tools.TailToolLog(2, "match");
            var (text, cursor) = SplitPage(page);
            Assert.Equal(second, text);
            Assert.Equal(page, await tools.ReadLogTail(path, 2, "MATCH"));
            await File.AppendAllTextAsync(path, "match later\n");
            Assert.Equal(first, await tools.TailToolLog(filterKeyword: "match", logCursor: cursor));
            Assert.Equal(first, await tools.ReadLogTail(path, filterKeyword: "match", logCursor: cursor));
            Assert.Contains("Invalid `logCursor`", await tools.ReadLogTail(path, logCursor: "1:-1:0"));
            await File.WriteAllTextAsync(path, "match replacement");
            Assert.Contains("Restart without `logCursor`", await tools.ReadLogTail(path, filterKeyword: "match", logCursor: cursor));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_DIR", previousDirectory);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Very_long_line_preserves_unicode_and_a_filter_crossing_a_buffer_boundary()
    {
        var path = Path.GetTempFileName();
        try
        {
            const int size = LogTailReader.PageChars;
            var line = new string('a', 2 * size - 2) + "ABCD" + char.ConvertFromUtf32(0x1F600) + new string('z', size - 1);
            await File.WriteAllTextAsync(path, line, System.Text.Encoding.Unicode);
            var tools = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());
            var page = await tools.ReadLogTail(path, int.MaxValue, "abcd");
            var parts = new Stack<string>();
            while (page.Contains("logCursor=", StringComparison.Ordinal))
            {
                var (text, cursor) = SplitPage(page);
                Assert.InRange(text.Length, 1, size);
                Assert.False(char.IsLowSurrogate(text[0]));
                Assert.False(char.IsHighSurrogate(text[^1]));
                parts.Push(text);
                Assert.True(parts.Count < 5);
                page = await tools.ReadLogTail(path, filterKeyword: "abcd", logCursor: cursor);
            }

            parts.Push(page);
            Assert.Equal(line, string.Concat(parts));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (string Text, string Cursor) SplitPage(string page)
    {
        var marker = page.LastIndexOf(Environment.NewLine + "[!] Log tail truncated.", StringComparison.Ordinal);
        Assert.True(marker >= 0);
        var cursor = page[(page.LastIndexOf("logCursor=", StringComparison.Ordinal) + "logCursor=".Length)..];
        return (page[..marker], cursor.Split('`')[0]);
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

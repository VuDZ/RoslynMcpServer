using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Tests.UsageStatistics;
using Serilog;
using Xunit;

namespace RoslynMcpServer.Tests.Logging;

[Collection(ProcessCurrentDirectoryCollection.Name)]
public sealed class ToolLoggingTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("full", null)]
    [InlineData("1", "full")]
    [InlineData("full", "full")]
    public async Task Protocol_and_output_details_require_separate_opt_ins(string? incoming, string? output)
    {
        using var files = new UsageTestFiles();
        var logPath = Path.Combine(files.Root, "trace.log");
        var previousLogger = Log.Logger;
        var previousIncoming = Environment.GetEnvironmentVariable("MCP_LOG_INCOMING_RPC");
        var previousLimit = Environment.GetEnvironmentVariable("MCP_LOG_INCOMING_RPC_MAX_CHARS");
        var previousOutput = Environment.GetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT");
        try
        {
            Environment.SetEnvironmentVariable("MCP_LOG_INCOMING_RPC", incoming);
            Environment.SetEnvironmentVariable("MCP_LOG_INCOMING_RPC_MAX_CHARS", "0");
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT", output);
            await RunSessionAsync(files, logPath);
        }
        finally
        {
            Log.Logger = previousLogger;
            Environment.SetEnvironmentVariable("MCP_LOG_INCOMING_RPC", previousIncoming);
            Environment.SetEnvironmentVariable("MCP_LOG_INCOMING_RPC_MAX_CHARS", previousLimit);
            Environment.SetEnvironmentVariable("ROSLYN_MCP_LOG_TOOL_OUTPUT", previousOutput);
        }

        var log = await File.ReadAllTextAsync(logPath);
        Assert.Contains("method=tools/call", log);
        Assert.Contains("search_code", log);
        Assert.Contains("SearchCode completed:", log);
        Assert.Contains("matches=1", log);
        Assert.Contains("elapsedMs=", log);
        Assert.Contains("MCP tool SearchCode | status=ok | chars=", log);
        Assert.Contains("MCP tool SearchCode | status=failed | chars=", log);
        Assert.Contains("MCP tool ReadFileRange | status=ok | chars=", log);
        Assert.Contains("MCP tool ReadFileRange | status=failed | chars=", log);
        Assert.Contains("MCP tool ApplyPatch | status=failed | chars=", log);
        Assert.Contains("MCP tool ApplyPatch | status=ok | chars=", log);
        Assert.Contains("tokens~=", log);
        Assert.Equal(incoming == "full", log.Contains("private-argument", StringComparison.Ordinal));
        Assert.Equal(incoming == "full", log.Contains("private-old-string", StringComparison.Ordinal));
        Assert.Equal(incoming == "full", log.Contains("private-new-string", StringComparison.Ordinal));
        Assert.Equal(output == "full", log.Contains("private-content", StringComparison.Ordinal));
        Assert.Equal(output == "full", log.Contains("private-warning", StringComparison.Ordinal));
        if (incoming != "full" && output != "full")
        {
            Assert.DoesNotContain("private-", log);
        }
    }

    private static async Task RunSessionAsync(UsageTestFiles files, string logPath)
    {
        using var usage = new UsageStatisticsService(files.UsageDirectory);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSerilog((_, config) => config.WriteTo.File(logPath, outputTemplate: HarnessSessionId.LogOutputTemplate));
        builder.Services.AddSingleton(usage);
        builder.Services.AddRoslynMcpServerTools(new McpToolProfileOptions { Profile = "full" });
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var input = new Pipe();
        var output = new Pipe();
        await using var transport = new StreamServerTransport(input.Reader.AsStream(), output.Writer.AsStream(), "log-test");
        var options = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        await using var server = McpServer.Create(
            transport, options, host.Services.GetRequiredService<ILoggerFactory>(), host.Services);
        await usage.StartAsync(timeout.Token);
        var running = server.RunAsync(timeout.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(input.Writer.AsStream(), output.Reader.AsStream()),
                cancellationToken: timeout.Token);
            await ExerciseToolsAsync(client, files.Root, timeout.Token);
        }
        finally
        {
            await timeout.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException)
            {
            }

            await usage.StopAsync(default);
        }

        var events = await files.ReadEventsAsync(usage);
        Assert.DoesNotContain(events, row => row.GetRawText().Contains("private-", StringComparison.Ordinal));
        var outcomes = events.Where(row => row.GetProperty("ev").GetString() == "tool")
            .Select(row => row.GetProperty("success").GetBoolean());
        Assert.Equal(new[] { true, false, true, false, false, true }, outcomes);
    }

    private static async Task ExerciseToolsAsync(McpClient client, string directory, CancellationToken cancellationToken)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "private-root")).FullName;
        var path = Path.Combine(root, "Example.cs");
        const string FirstLine = "private-content ## Build failed";
        const string SecondLine = "warning: private-warning private-pattern";
        await File.WriteAllLinesAsync(path, [FirstLine, SecondLine], cancellationToken);

        var matches = await CallAsync("search_code", new()
        {
            ["pattern"] = "private-pattern",
            ["directoryPath"] = root,
            ["excludeDirectories"] = "private-argument",
        });
        Assert.Contains(SecondLine, matches);
        var rejected = await CallAsync("search_code", new()
        {
            ["pattern"] = "private-invalid(",
            ["directoryPath"] = root,
            ["useRegex"] = true,
        });
        Assert.Contains("Invalid regex pattern", rejected);

        var range = new Dictionary<string, object?> { ["filePath"] = path, ["startLine"] = 1, ["lineCount"] = 2 };
        Assert.Equal($"1 | {FirstLine}{Environment.NewLine}2 | {SecondLine}", await CallAsync("read_file_range", range));
        range["filePath"] = Path.Combine(root, "private-missing.cs");
        Assert.Contains("private-missing", await CallAsync("read_file_range", range));

        var patch = new Dictionary<string, object?>
        {
            ["filePath"] = path,
            ["oldString"] = "private-old-string",
            ["newString"] = "private-new-string",
        };
        Assert.StartsWith("Error: `oldString` was not found", await CallAsync("apply_patch", patch));
        patch["oldString"] = patch["newString"] = "Build failed";
        Assert.Equal("No changes were applied.", await CallAsync("apply_patch", patch));
        Assert.Equal(new[] { FirstLine, SecondLine }, await File.ReadAllLinesAsync(path, cancellationToken));

        async Task<string> CallAsync(string name, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(name, arguments, cancellationToken: cancellationToken);
            Assert.False(result.IsError ?? false);
            return Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        }
    }
}

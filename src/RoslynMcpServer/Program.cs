using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcpServer.Config;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Plugins;
using RoslynMcpServer.Tools;
using Serilog;
using System.Diagnostics;
using System.Reflection;

var startup = new StartupProfiler(
    Stopwatch.GetTimestamp(),
    DateTimeOffset.UtcNow,
    Environment.GetEnvironmentVariable("ROSLYN_MCP_STARTUP_PROFILE") == "1");

// MSBuild path must match process bitness (64-bit MCP + x86 SDK → BadImageFormatException).
startup.Mark("msbuild_start_ms");
MsBuildBootstrapper.Register();
startup.Mark("msbuild_end_ms");

// Force-load C# language / workspace assemblies before any Roslyn workspace use
try
{
    // CSharp.Workspaces + Microsoft.CodeAnalysis.CSharp (LanguageNames lives in Workspaces, not CSharp.*)
    _ = typeof(CSharpFormattingOptions).Assembly;
    _ = typeof(SyntaxFactory).Assembly;
    _ = Assembly.Load(new AssemblyName("Microsoft.CodeAnalysis.Features"));
    _ = Assembly.Load(new AssemblyName("Microsoft.CodeAnalysis.CSharp.Features"));
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[ERR] Failed to force load C# services: {ex.Message}");
}

startup.Mark("roslyn_preload_end_ms");

// Do not set CurrentDirectory to AppContext.BaseDirectory: that points at bin/Release/.../win-x64 and breaks
// tools that default to Environment.CurrentDirectory (SearchCode, execute_dotnet_command, scratchpad, etc.).
// `dotnet run` normally keeps cwd at the project folder; published/self-contained runs may differ — use env below.
ApplyOptionalWorkspaceRootFromEnvironment();

startup.Mark("host_builder_start_ms");
var builder = Host.CreateApplicationBuilder(args);
startup.Mark("host_builder_end_ms");

builder.Logging.ClearProviders();

var userDirectories = ServerUserDirectories.FromEnvironment();
var logPath = Path.Combine(userDirectories.LogDirectory, "mcp-.log");
var sessionId = HarnessSessionId.CreateForCurrentProcess();
builder.Services.AddSerilog((_, configuration) =>
{
    configuration
        .MinimumLevel.Information()
        .Enrich.FromLogContext()
        .Enrich.WithProperty(HarnessSessionId.PropertyName, sessionId)
        .WriteTo.File(
            path: logPath,
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            shared: true,
            outputTemplate: HarnessSessionId.LogOutputTemplate);
});

// Optional RoslynMcp.jsonc (exe, user directory, then cwd). Read after ROSLYN_MCP_WORKSPACE
// may have switched cwd to the repo root.
var fileSettings = RoslynMcpServer.Config.RoslynMcpFileSettings.LoadFromDefaultLocations();
builder.Services.AddSingleton(fileSettings);
if (fileSettings.ParseFailures.Count > 0)
{
    foreach (var failure in fileSettings.ParseFailures)
    {
        Console.Error.WriteLine($"[RoslynMcp] WARN: RoslynMcp.jsonc parse failed ({failure.Path}): {failure.Message}");
    }
}
else if (fileSettings.HasAnyFile)
{
    Console.Error.WriteLine(
        $"[RoslynMcp] RoslynMcp.jsonc: workspace-path={(fileSettings.WorkspacePath ?? "(none)")}");
}

foreach (var key in fileSettings.UnknownKeys)
{
    Console.Error.WriteLine($"[RoslynMcp] WARN: RoslynMcp.jsonc unknown key ignored: {key}");
}

startup.Mark("config_logging_end_ms");

// MCP stdio transport + tools (see RoslynMcpServiceCollectionExtensions).
try
{
    builder.Services
        .AddRoslynMcpServerTools();
    if (UsageStatisticsService.EnabledByEnvironment)
    {
        builder.Services.Configure<McpServerOptions>(startup.Register);
    }
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"[RoslynMcp] {ex.Message}");
    Environment.ExitCode = 1;
    return;
}

startup.Mark("tool_registration_end_ms");

// Plugins are discovered, copied and loaded before the provider exists, so the first tools/list already
// contains their tools. A broken plugin is skipped inside the pass and never stops the host.
PluginStartup.Report pluginStartup;
try
{
    pluginStartup = PluginStartup.Run(
        builder.Services,
        fileSettings,
        AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable(PluginDiscovery.EnvironmentVariableName),
        Console.Error,
        userPluginDirectory: userDirectories.PluginDirectory,
        stateDirectory: userDirectories.StateDirectory);
}
catch (Exception ex)
{
    // Same scheme as a broken tool catalog: the reason on stderr, a non-zero exit code, and no host start.
    Console.Error.WriteLine($"[RoslynMcp] {ex.Message}");
    Environment.ExitCode = 1;
    return;
}

startup.Mark("plugin_startup_end_ms");
var host = builder.Build();
startup.Mark("di_build_end_ms");

// No second discovery: the start pass already holds the skip lines, and the log file exists only now.
PluginStartup.WriteSkipsToLog(pluginStartup, host.Services.GetRequiredService<ILoggerFactory>());

var activation = host.Services.GetRequiredService<McpToolActivationService>();
Console.Error.WriteLine(
    $"[RoslynMcp] session={sessionId}; tool profile={activation.Profile}; startup groups={activation.FormatStartupGroupsDisplay()}; dynamic groups={activation.FormatDynamicGroupsDisplay()}; registered tools={activation.CurrentToolCount}");

using (host)
{
    var usageStatistics = host.Services.GetRequiredService<UsageStatisticsService>();
    startup.IsTransportConnected = () => host.Services.GetService<ITransport>() is not StreamServerTransport { IsConnected: false };
    usageStatistics.TrackStartup(startup);
    try
    {
        startup.Mark("host_start_ms");
        await host.StartAsync();
        startup.HostStarted();
        await host.WaitForShutdownAsync();
    }
    catch
    {
        usageStatistics.SetExitReason("exception");
        try
        {
            await host.StopAsync();
        }
        catch
        {
            // Shutdown can fail too; preserve the original host failure.
        }

        throw;
    }
}

static void ApplyOptionalWorkspaceRootFromEnvironment()
{
    var raw = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");
    if (string.IsNullOrWhiteSpace(raw))
    {
        return;
    }

    try
    {
        var full = Path.GetFullPath(raw.Trim());
        if (Directory.Exists(full))
        {
            Directory.SetCurrentDirectory(full);
            Console.Error.WriteLine($"[RoslynMcp] ROSLYN_MCP_WORKSPACE: cwd = {full}");
        }
        else
        {
            Console.Error.WriteLine($"[RoslynMcp] WARN: ROSLYN_MCP_WORKSPACE directory not found: {full}");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[RoslynMcp] WARN: ROSLYN_MCP_WORKSPACE invalid ({raw}): {ex.Message}");
    }
}

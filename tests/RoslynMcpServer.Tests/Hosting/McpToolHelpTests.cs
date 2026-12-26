using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Hosting;

public sealed class McpToolHelpTests
{
    private static readonly Regex AbsoluteDeveloperPath = new(
        @"(?:[A-Za-z]:\\|\\Users\\|\/Users\/|\/home\/)",
        RegexOptions.CultureInvariant);

    [Fact]
    public void Help_catalog_covers_every_registered_tool()
    {
        var missing = McpToolCatalog.All
            .Select(d => d.Name)
            .Except(McpToolHelpCatalog.Entries.Keys, StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0, "Help catalog missing tools: " + string.Join(", ", missing));
    }

    [Fact]
    public async Task Known_tool_help_reflects_parameters_and_group()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "full" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();
        var schema = host.Services.GetServices<McpServerTool>()
            .Single(t => t.ProtocolTool.Name == "load_workspace")
            .ProtocolTool.InputSchema;

        var help = await tools.GetToolHelp("load_workspace");

        Assert.Contains("# `load_workspace`", help, StringComparison.Ordinal);
        Assert.Contains("- Kind: process", help, StringComparison.Ordinal);
        Assert.Contains("- Group: `core` (active)", help, StringComparison.Ordinal);
        Assert.Contains("`workspacePath`", help, StringComparison.Ordinal);
        Assert.Contains("`configuration`", help, StringComparison.Ordinal);
        Assert.Contains("`platform`", help, StringComparison.Ordinal);
        Assert.Contains("`targetFramework`", help, StringComparison.Ordinal);
        Assert.Contains("`briefOutput`", help, StringComparison.Ordinal);
        Assert.Contains("required", help, StringComparison.Ordinal);
        Assert.Contains("default null", help, StringComparison.Ordinal);

        foreach (var name in schema.GetProperty("properties").EnumerateObject().Select(p => p.Name))
        {
            Assert.Contains($"`{name}`", help, StringComparison.Ordinal);
        }

        Assert.Equal("core", McpToolCatalog.All.First(d => d.Name == "load_workspace").Group);
    }

    [Fact]
    public async Task Solution_filter_help_distinguishes_build_from_semantic_load()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "full" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();

        var loadHelp = await tools.GetToolHelp("load_workspace");
        var buildHelp = await tools.GetToolHelp("run_dotnet_build");

        Assert.Contains("workspacePath must be a .sln, .slnx, or .csproj file.", loadHelp, StringComparison.Ordinal);
        Assert.Contains("load the backing .sln or .slnx named in solution.path.", loadHelp, StringComparison.Ordinal);
        Assert.Contains("workspacePath must be a .sln, .slnx, .slnf, or .csproj file.", buildHelp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_tool_suggests_close_names()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "lite" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();

        var help = await tools.GetToolHelp("find_usage");

        Assert.Contains("Unknown tool `find_usage`", help, StringComparison.Ordinal);
        Assert.Contains("`find_usages`", help, StringComparison.Ordinal);
        Assert.DoesNotContain("# `find_usages`", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("full", null, true, true)]
    [InlineData("lite", null, true, false)]
    [InlineData("lite", "decompile", true, true)]
    public async Task Group_markdown_reports_active_state_and_startup_fallback(
        string profile,
        string? groups,
        bool coreActive,
        bool decompileActive)
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = profile, Groups = groups });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();
        var markdown = await tools.ListToolGroups();

        Assert.Contains("# Tool groups", markdown, StringComparison.Ordinal);
        Assert.Contains($"Profile: `{profile}`", markdown, StringComparison.Ordinal);
        Assert.Contains("ROSLYN_MCP_TOOL_GROUPS=", markdown, StringComparison.Ordinal);
        Assert.Contains("ROSLYN_MCP_TOOL_PROFILE=lite", markdown, StringComparison.Ordinal);

        foreach (var group in McpToolGroups.All)
        {
            Assert.Contains($"## `{group}`", markdown, StringComparison.Ordinal);
            Assert.Contains($"- Purpose: {McpToolGroups.Describe(group)}", markdown, StringComparison.Ordinal);
        }

        Assert.Contains("`load_workspace`", markdown, StringComparison.Ordinal);
        AssertActive("core", coreActive, markdown);
        AssertActive("decompile", decompileActive, markdown);

        if (profile == "lite" && groups == "decompile")
        {
            Assert.Contains("Startup groups: `decompile`", markdown, StringComparison.Ordinal);
            Assert.Contains("`decompile_type`", markdown, StringComparison.Ordinal);
            AssertActive("files", false, markdown);
        }
    }

    [Fact]
    public async Task Help_output_contains_no_absolute_developer_paths()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "full" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();
        var groups = await tools.ListToolGroups();
        Assert.DoesNotMatch(AbsoluteDeveloperPath, groups);

        foreach (var descriptor in McpToolCatalog.All)
        {
            var help = await tools.GetToolHelp(descriptor.Name);
            Assert.False(
                AbsoluteDeveloperPath.IsMatch(help),
                $"Help for '{descriptor.Name}' contains a machine-specific path.");
        }
    }

    [Fact]
    public async Task Lite_search_help_lists_live_parameters_in_core()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "lite" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();
        var help = await tools.GetToolHelp("search_code");

        Assert.Contains("- Group: `core` (active)", help, StringComparison.Ordinal);
        Assert.Contains("`pattern`", help, StringComparison.Ordinal);
        Assert.Contains("`directoryPath`", help, StringComparison.Ordinal);
        Assert.Contains("`excludeDirectories`", help, StringComparison.Ordinal);
        Assert.Contains("any depth", help, StringComparison.Ordinal);
        Assert.Contains("./Properties", help, StringComparison.Ordinal);
        Assert.Contains("`respectGitIgnore`", help, StringComparison.Ordinal);
        Assert.Contains("Git on PATH", help, StringComparison.Ordinal);
        Assert.Contains("Kind: read", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inactive_navigation_help_explains_how_to_enable_it()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "lite" });
        var tools = host.Services.GetRequiredService<ToolHelpTools>();

        var help = await tools.GetToolHelp("get_call_graph");

        Assert.Contains("- Group: `navigation` (inactive)", help, StringComparison.Ordinal);
        Assert.Contains("enable_tool_group", help, StringComparison.Ordinal);
        Assert.Contains("ROSLYN_MCP_TOOL_GROUPS=navigation", help, StringComparison.Ordinal);
        Assert.Contains("`methodName`", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("find_symbol_definition", "each declaration line")]
    [InlineData("find_symbol_references", "reference lines")]
    [InlineData("find_usages", "reference lines")]
    [InlineData("find_implementations", "first source location")]
    public async Task Navigation_help_explains_preview_and_continuation(string name, string previewScope)
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "lite" });
        var help = await host.Services.GetRequiredService<ToolHelpTools>().GetToolHelp(name);

        Assert.Contains(previewScope, help, StringComparison.Ordinal);
        Assert.Contains("400 source characters", help, StringComparison.Ordinal);
        Assert.Contains("pass only overflowCursor", help, StringComparison.Ordinal);
        Assert.Contains("30 minutes", help, StringComparison.Ordinal);
        if (name != "find_implementations")
        {
            Assert.Contains("metadata", help, StringComparison.Ordinal);
            Assert.Contains("find_symbol_references", help, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Rename_help_distinguishes_preview_from_apply()
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = "full" });
        var help = await host.Services.GetRequiredService<ToolHelpTools>().GetToolHelp("rename_symbol");

        Assert.Contains("scope=project (default)", help, StringComparison.Ordinal);
        Assert.Contains("scope=solution", help, StringComparison.Ordinal);
        Assert.Contains("including the declaration when in scope", help, StringComparison.Ordinal);
        Assert.Contains("100 edits and 16,000 characters", help, StringComparison.Ordinal);
        Assert.Contains("recalculates changes", help, StringComparison.Ordinal);
        Assert.Contains("original file versions", help, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("full", null, true)]
    [InlineData("lite", null, false)]
    [InlineData("lite", "files", false)]
    [InlineData("lite", "navigation", true)]
    [InlineData("lite", "files,NAVIGATION", true)]
    public void Server_instructions_guide_search_with_the_registered_tools(string profile, string? groups, bool navigation)
    {
        using var host = BuildHost(new McpToolProfileOptions { Profile = profile, Groups = groups });
        var instructions = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ServerInstructions;

        Assert.NotNull(instructions);
        Assert.InRange(instructions.Length, 1, 512);
        Assert.DoesNotMatch(AbsoluteDeveloperPath, instructions);
        Assert.Contains("C# and .NET", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("grep", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("delegat", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("shell", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("If tools are deferred, search for the exact tool name", instructions, StringComparison.Ordinal);
        Assert.Contains("find_symbol_definition for declarations", instructions, StringComparison.Ordinal);
        Assert.Contains("find_usages for references", instructions, StringComparison.Ordinal);
        Assert.Contains("search_code for literal text", instructions, StringComparison.Ordinal);
        Assert.Contains("No workspace? Call load_workspace only for trusted projects and retry.", instructions, StringComparison.Ordinal);
        Assert.Contains("filePath+line+column", instructions, StringComparison.Ordinal);
        Assert.Contains("warnings and overflowCursor", instructions, StringComparison.Ordinal);
        Assert.Equal(navigation, instructions.Contains("find_symbol_references", StringComparison.Ordinal));
        Assert.Equal(navigation, instructions.Contains("find_implementations", StringComparison.Ordinal));
        Assert.Equal(navigation, instructions.Contains("get_call_graph", StringComparison.Ordinal));
        Assert.Equal(profile == "lite", instructions.Contains("list_tool_groups", StringComparison.Ordinal));
        Assert.Equal(profile == "lite", instructions.Contains("enable_tool_group", StringComparison.Ordinal));
        if (!navigation)
        {
            Assert.Contains("enable the navigation group", instructions, StringComparison.Ordinal);
        }
    }

    private static void AssertActive(string group, bool expected, string markdown)
    {
        var heading = $"## `{group}`";
        var start = markdown.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing group heading {heading}");
        var next = markdown.IndexOf("## `", start + heading.Length, StringComparison.Ordinal);
        var block = next < 0 ? markdown[start..] : markdown[start..next];
        Assert.Contains(expected ? "- Active: yes" : "- Active: no", block, StringComparison.Ordinal);
    }

    private static IHost BuildHost(McpToolProfileOptions options)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRoslynMcpServerTools(options);
        return builder.Build();
    }
}

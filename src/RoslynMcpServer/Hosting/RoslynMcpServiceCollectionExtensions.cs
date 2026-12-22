using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using RoslynMcpServer.Config;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics;
using RoslynMcpServer.Services;

namespace RoslynMcpServer.Hosting;

public static class RoslynMcpServiceCollectionExtensions
{
    /// <summary>
    /// Registers shared services required by MCP tool types (e.g. <see cref="SolutionManager"/> and tool singletons).
    /// MCP tool activation uses <see cref="ActivatorUtilities"/>; any constructor dependency must be resolvable here.
    /// </summary>
    public static IServiceCollection AddRoslynMcpCoreServices(
        this IServiceCollection services,
        McpToolProfileOptions? profileOptions = null)
    {
        var surface = McpToolCatalog.CreateSurface(profileOptions ?? McpToolProfileOptions.FromEnvironment());
        RegisterCore(services, surface, new McpRuntimeToolCollection());
        return services;
    }

    /// <summary>
    /// Registers stdio MCP transport and the tools selected by the startup profile/groups
    /// (catalog-driven; method granularity, not class-level <c>WithTools&lt;T&gt;</c>).
    /// </summary>
    public static IMcpServerBuilder AddRoslynMcpServerTools(
        this IServiceCollection services,
        McpToolProfileOptions? profileOptions = null)
    {
        var surface = McpToolCatalog.CreateSurface(profileOptions ?? McpToolProfileOptions.FromEnvironment());
        var toolCollection = new McpRuntimeToolCollection();
        RegisterCore(services, surface, toolCollection);
        services.TryAddSingleton<UsageStatisticsService>();
        services.AddHostedService(provider => provider.GetRequiredService<UsageStatisticsService>());

        // Must run before McpServerOptionsSetup so SDK TryAdd uses this instance.
        services.Configure<McpServerOptions>(o => o.ToolCollection = toolCollection);

        var builder = services
            .AddMcpServer(o =>
            {
                o.ServerInstructions = McpToolHelpCatalog.BuildServerInstructions(surface);
                o.ToolCollection = toolCollection;
                McpInboundProtocolLogger.Register(o);
                UsageStatisticsFilters.Register(o);
                WorkspaceEntryGuidanceFilter.Register(o);
            })
            .WithStdioServerTransport();

        McpToolRegistry.RegisterSelectedTools(services, surface);
        return builder;
    }

    private static void RegisterCore(
        IServiceCollection services,
        McpToolSurface surface,
        McpRuntimeToolCollection toolCollection)
    {
        var options = new McpToolProfileOptions
        {
            Profile = surface.Profile,
            Groups = surface.StartupGroups.Count == 0 ? null : string.Join(',', surface.StartupGroups),
        };

        services.AddSingleton<IOptions<McpToolProfileOptions>>(Options.Create(options));
        services.AddSingleton(surface);
        services.AddSingleton(toolCollection);
        services.AddSingleton<McpServerPrimitiveCollection<McpServerTool>>(toolCollection);
        services.AddSingleton<McpToolActivationService>();
        services.AddOptions<AnalyzerProvenanceCaptureOptions>()
            .BindConfiguration(AnalyzerProvenanceCaptureOptions.SectionName);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AnalyzerProvenanceCaptureService>();
        services.TryAddSingleton(RoslynMcpFileSettings.Empty);
        services.AddSingleton<SolutionManager>();
        foreach (var toolType in McpToolCatalog.HostTypes)
        {
            services.AddSingleton(toolType);
        }
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RoslynMcpServer.Config;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Hosting;
using RoslynMcpServer.Services;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

public sealed class SolutionManagerPassedLoadArgsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "RoslynMcpPassedLoad-" + Guid.NewGuid().ToString("N"));

    private readonly string _csprojPath;

    public SolutionManagerPassedLoadArgsTests()
    {
        MsBuildBootstrapper.Register();
        Directory.CreateDirectory(_root);
        _csprojPath = Path.Combine(_root, "App.csproj");
        File.WriteAllText(
            _csprojPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "Class1.cs"), "namespace App; public sealed class Class1 { }");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best-effort
        }
    }

    [Fact]
    public async Task Server_info_reports_working_set_and_counts_successful_physical_loads_across_reset()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRoslynMcpServerTools(new McpToolProfileOptions { Profile = "lite" });
        using var host = builder.Build();
        var manager = host.Services.GetRequiredService<SolutionManager>();
        manager.SearchPrewarmEnabled = false;
        var tools = host.Services.GetRequiredService<ServerLifecycleTools>();

        try
        {
            var initial = await tools.GetMcpServerInfo();
            AssertLoadCount(initial, 0);
            Assert.Contains("Workspace indexes:** no published solution", initial);
            Assert.Matches(@"(?m)^- \*\*Process working set:\*\* [0-9]+\.[0-9] MiB\r?$", initial);
            Assert.Null(manager.GetCurrentSolution());

            var workspace = host.Services.GetRequiredService<WorkspaceTools>();
            var physical = await workspace.LoadWorkspace(_csprojPath);
            Assert.DoesNotContain("[Cache hit]", physical);
            var loaded = await tools.GetMcpServerInfo();
            AssertLoadCount(loaded, 1);
            Assert.Contains("Search index prewarm:** disabled", loaded);

            Assert.Contains("[Cache hit]", await workspace.LoadWorkspace(_csprojPath, briefOutput: true));
            Assert.Contains("[Cache hit]", await workspace.LoadWorkspace(_csprojPath));
            Assert.True(manager.LastLoadWasCacheHit);
            AssertLoadCount(await tools.GetMcpServerInfo(), 1);

            await Assert.ThrowsAsync<FileNotFoundException>(() => manager.LoadAsync(Path.Combine(_root, "Missing.csproj")));
            AssertLoadCount(await tools.GetMcpServerInfo(), 1);

            await manager.ClearWorkspaceAsync();
            var cleared = await tools.GetMcpServerInfo();
            AssertLoadCount(cleared, 1);
            Assert.Contains("Workspace indexes:** no published solution", cleared);
            Assert.DoesNotContain("TIA baseline:", cleared);
            Assert.Null(manager.GetCurrentSolution());

            await manager.LoadAsync(_csprojPath);
            AssertLoadCount(await tools.GetMcpServerInfo(), 2);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
        }

        static void AssertLoadCount(string info, int count) => Assert.Contains(
            $"- **Physical workspace loads without blocking diagnostics (since server start):** {count}{Environment.NewLine}",
            info,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Zero_opened_projects_make_semantic_search_unavailable_but_leave_disk_search_usable()
    {
        var path = Path.Combine(_root, "Empty.slnx");
        File.WriteAllText(path, """<Solution><Project Path="Missing.csproj" /></Solution>""");
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRoslynMcpServerTools(new McpToolProfileOptions { Profile = "full" });
        using var host = builder.Build();
        var manager = host.Services.GetRequiredService<SolutionManager>();
        manager.SearchPrewarmEnabled = false;
        try
        {
            var solution = await manager.LoadAsync(path);
            Assert.Empty(solution.ProjectIds);
            var info = await host.Services.GetRequiredService<ServerLifecycleTools>().GetMcpServerInfo();
            Assert.Contains("Workspace loaded:** no (0 projects, semantic workspace unavailable)", info);
            Assert.Contains("Graph at load:** unavailable", info);

            var navigation = host.Services.GetRequiredService<NavigationTools>();
            var result = await navigation.FindSymbolDefinition("Class1");
            Assert.Contains("Semantic workspace unavailable (0 projects loaded)", result);
            Assert.Contains("retry `load_workspace`", result);
            Assert.DoesNotContain("Retry with a distinctive part", result);
            Assert.Contains("Semantic workspace unavailable", await navigation.FindImplementations("Class1"));

            var files = host.Services.GetRequiredService<UtilityTools>();
            Assert.Contains("Found 1 match(es)", await files.SearchCode("Class1", filePath: "Class1.cs"));
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Server_info_observes_workers_without_waiting_or_flushing_their_workspace(bool fail)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRoslynMcpServerTools(new McpToolProfileOptions { Profile = "lite" });
        using var host = builder.Build();
        var manager = host.Services.GetRequiredService<SolutionManager>();
        var tools = host.Services.GetRequiredService<ServerLifecycleTools>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SearchPrewarmEnabled = true;
        manager.BeforeSearchPrewarmProjectForTests = WaitAsync;
        manager.Baseline.BeforeReadForTests = (_, token) => WaitAsync(token);
        manager.Baseline.Assemblies.BeforeFirstReadForTests = (_, token) => WaitAsync(token);
        try
        {
            var solution = await manager.LoadAsync(_csprojPath);
            manager.SilenceDiskWatchersForTests();
            var running = await tools.GetMcpServerInfo();
            Assert.Matches(@"Search index prewarm:\*\* running \(\d+ ms\)", running);
            Assert.Contains("Roslyn SQLite cache:** unknown", running);
            Assert.Contains($"Source documents:** {solution.Projects.Single().DocumentIds.Count} project entries", running);
            Assert.Contains("TIA baseline:** source capture=running, assembly read=running", running);
            Assert.Contains("Graph at load:** complete", running);
            Assert.Contains("Project graph:** no stale signals", running);

            release.TrySetResult();
            await Task.WhenAll(manager.SearchPrewarmTask!, manager.Baseline.CaptureTask, manager.Baseline.Assemblies.FirstReadTask);
            var outcome = fail ? "failure" : "success";
            var finished = await tools.GetMcpServerInfo();
            Assert.Matches($@"Search index prewarm:\*\* {outcome} \(\d+ ms\)", finished);
            Assert.Contains($"TIA baseline:** source capture={outcome}, assembly read={outcome}", finished);
            Assert.DoesNotContain("private worker detail", finished);

            manager.NotifyDiskWatcherChange(manager.DiskWatcherSession!,
                new FileSystemEventArgs(WatcherChangeTypes.Changed, _root, "Class1.cs"));
            manager.RequestRefreshAllDocumentsForTests();
            manager.NoteUnrepresentableSourcePath(Path.Combine(_root, "New.cs"));
            var pending = await tools.GetMcpServerInfo();
            Assert.Contains("Pending sync:** C# paths=1, other paths=0, full refresh=yes", pending);
            Assert.Contains("Project graph:** may be stale", pending);
            Assert.Contains("### Stale workspace", pending);
            Assert.True(manager.RefreshAllDocumentsPending);
            Assert.Contains(Path.Combine(_root, "Class1.cs"), manager.GetPendingDirtySourcePaths());
        }
        finally
        {
            release.TrySetResult();
            await manager.ClearWorkspaceAsync();
        }

        async Task WaitAsync(CancellationToken token)
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            if (fail)
            {
                throw new InvalidOperationException("private worker detail");
            }
        }
    }

    [Fact]
    public async Task First_shadow_copy_publication_records_explicit_load_and_clears_lazy_failure()
    {
        var missing = Path.Combine(_root, "Missing.csproj").Replace('\\', '/');
        File.WriteAllText(
            Path.Combine(_root, RoslynMcpFileSettings.FileName),
            $$"""{"workspace-path": "{{missing}}"}""");
        var settings = RoslynMcpFileSettings.LoadFromDirectories(executableDirectory: null, workingDirectory: _root);
        var manager = SolutionManagerTestFactory.Create(settings);

        try
        {
            await manager.EnsureWorkspaceFromConfigAsync();
            Assert.NotNull(manager.LastLazyLoadFailureReport);
            Assert.Equal(WorkspaceLoadSource.None, manager.WorkspaceLoadSource);

            await manager.LoadAndPrepareAsync(_csprojPath, shadowCopyInSolutionAnalyzers: true, CancellationToken.None);

            Assert.False(manager.LastLoadWasCacheHit);
            Assert.NotNull(manager.GetCurrentSolution());
            Assert.Equal(WorkspaceLoadSource.ExplicitLoad, manager.WorkspaceLoadSource);
            Assert.Null(manager.LastLazyLoadFailureReport);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
        }
    }

    [Fact]
    public async Task LoadAndPrepare_omitted_platform_does_not_reopen_or_clear_x64()
    {
        var manager = SolutionManagerTestFactory.Create();
        await manager.LoadAndPrepareAsync(
                _csprojPath,
                shadowCopyInSolutionAnalyzers: false,
                CancellationToken.None,
                configuration: "Debug",
                platform: "x64")
            ;

        Assert.Equal("x64", manager.LoadedPlatform);
        Assert.False(manager.LastLoadWasCacheHit);

        await manager.LoadAndPrepareAsync(
                _csprojPath,
                shadowCopyInSolutionAnalyzers: false,
                CancellationToken.None)
            ;

        Assert.True(manager.LastLoadWasCacheHit);
        Assert.False(manager.LastLoadReopenedGraph);
        Assert.Equal("x64", manager.LoadedPlatform);
        Assert.Equal("Debug", manager.LoadedConfiguration);
    }

    [Fact]
    public async Task LoadAndPrepare_different_configuration_reopens_and_keeps_platform()
    {
        var manager = SolutionManagerTestFactory.Create();
        await manager.LoadAndPrepareAsync(
                _csprojPath,
                shadowCopyInSolutionAnalyzers: false,
                CancellationToken.None,
                configuration: "Debug",
                platform: "x64",
                targetFramework: "net10.0")
            ;

        await manager.LoadAndPrepareAsync(
                _csprojPath,
                shadowCopyInSolutionAnalyzers: false,
                CancellationToken.None,
                configuration: "Release")
            ;

        Assert.True(manager.LastLoadReopenedGraph);
        Assert.False(manager.LastLoadWasCacheHit);
        Assert.Equal("Release", manager.LoadedConfiguration);
        Assert.Equal("x64", manager.LoadedPlatform);
        Assert.Equal("net10.0", manager.LoadedTargetFramework);
    }

    [Fact]
    public async Task EnsureWorkspaceFromConfig_no_file_does_not_load()
    {
        var manager = SolutionManagerTestFactory.Create();
        await manager.EnsureWorkspaceFromConfigAsync();
        Assert.Null(manager.GetCurrentSolution());
        Assert.Equal(WorkspaceLoadSource.None, manager.WorkspaceLoadSource);
    }

    [Fact]
    public async Task EnsureWorkspaceFromConfig_loads_from_file_settings()
    {
        var cwd = Path.Combine(_root, "cfg-cwd");
        Directory.CreateDirectory(cwd);
        var jsonPath = _csprojPath.Replace('\\', '/');
        File.WriteAllText(
            Path.Combine(cwd, RoslynMcpFileSettings.FileName),
            $$"""
            {
              "workspace-path": "{{jsonPath}}",
              "configuration": "Debug",
              "platform": "x64"
            }
            """);
        var settings = RoslynMcpFileSettings.LoadFromDirectories(executableDirectory: null, workingDirectory: cwd);

        var manager = new SolutionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SolutionManager>.Instance,
            new AnalyzerProvenanceCaptureService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AnalyzerProvenanceCaptureService>.Instance,
                Microsoft.Extensions.Options.Options.Create(new AnalyzerProvenanceCaptureOptions()),
                TimeProvider.System),
            settings);

        var solution = await manager.GetPublishedSolutionAsync();
        Assert.NotNull(solution);
        Assert.Equal(WorkspaceLoadSource.ConfigFile, manager.WorkspaceLoadSource);
        Assert.Equal("Debug", manager.LoadedConfiguration);
        Assert.Equal("x64", manager.LoadedPlatform);
    }

    [Fact]
    public async Task EnsureWorkspaceFromConfig_skips_lazy_load_when_any_jsonc_parse_fails()
    {
        var exeDir = Path.Combine(_root, "cfg-exe-broken");
        var cwdDir = Path.Combine(_root, "cfg-cwd-valid");
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(cwdDir);
        var jsonPath = _csprojPath.Replace('\\', '/');

        File.WriteAllText(
            Path.Combine(exeDir, RoslynMcpFileSettings.FileName),
            "{ this is not json");
        File.WriteAllText(
            Path.Combine(cwdDir, RoslynMcpFileSettings.FileName),
            $$"""
            {
              "workspace-path": "{{jsonPath}}",
              "configuration": "Debug"
            }
            """);

        var settings = RoslynMcpFileSettings.LoadFromDirectories(exeDir, cwdDir);
        Assert.NotEmpty(settings.ParseFailures);
        Assert.False(string.IsNullOrWhiteSpace(settings.WorkspacePath));

        var manager = new SolutionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SolutionManager>.Instance,
            new AnalyzerProvenanceCaptureService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AnalyzerProvenanceCaptureService>.Instance,
                Microsoft.Extensions.Options.Options.Create(new AnalyzerProvenanceCaptureOptions()),
                TimeProvider.System),
            settings);

        await manager.EnsureWorkspaceFromConfigAsync();
        Assert.Null(manager.GetCurrentSolution());
        Assert.Equal(WorkspaceLoadSource.None, manager.WorkspaceLoadSource);

        // Explicit load_workspace path still works despite the broken sibling file.
        var load = await manager.LoadAndPrepareAsync(
            _csprojPath,
            shadowCopyInSolutionAnalyzers: false,
            CancellationToken.None);
        Assert.NotNull(load.Solution);
        Assert.Equal(WorkspaceLoadSource.ExplicitLoad, manager.WorkspaceLoadSource);
    }

    [Fact]
    public async Task Concurrent_load_waits_and_does_not_cancel_in_progress_load()
    {
        var manager = SolutionManagerTestFactory.Create();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTokenSawCancel = false;

        manager.AfterPhysicalLoadBeforePrepareAsync = async ct =>
        {
            firstEntered.TrySetResult();
            try
            {
                await releaseFirst.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                firstTokenSawCancel = true;
                throw;
            }
        };

        var firstCts = new CancellationTokenSource();
        var firstTask = manager.LoadAndPrepareAsync(
            _csprojPath,
            shadowCopyInSolutionAnalyzers: true,
            firstCts.Token);

        await firstEntered.Task.WaitAsync(TimeSpan.FromMinutes(2));

        var secondCts = new CancellationTokenSource();
        var secondTask = manager.LoadAndPrepareAsync(
            _csprojPath,
            shadowCopyInSolutionAnalyzers: false,
            secondCts.Token);

        // Give the second caller time to block on the workspace lock.
        await Task.Delay(200);
        secondCts.Cancel();

        releaseFirst.TrySetResult();

        var first = await firstTask;
        Assert.NotNull(first.Solution);
        Assert.False(firstTokenSawCancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await secondTask);
    }
}

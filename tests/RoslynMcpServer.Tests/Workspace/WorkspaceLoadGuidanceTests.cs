using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Services;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Workspace;

[Collection(ProcessCurrentDirectoryCollection.Name)]
public sealed class WorkspaceLoadGuidanceTests
{
    [Fact]
    public void FormatNoWorkspaceLoadedMessage_includes_candidates_under_cwd()
    {
        var root = CreateTempRoot();
        var originalCwd = Environment.CurrentDirectory;
        var originalEnv = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");

        try
        {
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", null);
            File.WriteAllText(Path.Combine(root, "App.sln"), string.Empty);
            File.WriteAllText(Path.Combine(root, "App.slnx"), "<Solution />");
            Environment.CurrentDirectory = root;

            var message = WorkspaceLoadGuidance.FormatNoWorkspaceLoadedMessage("Error: No active workspace.");

            Assert.Contains("load_workspace", message, StringComparison.Ordinal);
            Assert.Contains("App.sln", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("App.slnx", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(".slnx", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not** accepted", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Candidate solution files:", message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", originalEnv);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("My App.sln")]
    [InlineData("My App.slnx")]
    public async Task One_root_solution_gives_valid_load_arguments_and_hides_nested_copies(string name)
    {
        var root = CreateTempRoot();
        var originalCwd = Environment.CurrentDirectory;
        var originalEnv = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");
        try
        {
            var copies = Directory.CreateDirectory(Path.Combine(root, "copies")).FullName;
            for (var i = 0; i < WorkspaceLoadGuidance.DefaultMaxCandidates; i++)
            {
                File.WriteAllText(Path.Combine(copies, $"Copy{i}.sln"), string.Empty);
            }

            var cwd = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var solution = Path.Combine(cwd, name);
            File.WriteAllText(solution, string.Empty);
            Environment.CurrentDirectory = cwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", root);

            var message = WorkspaceLoadGuidance.FormatNoWorkspaceLoadedMessage();

            Assert.Contains("load_workspace", message, StringComparison.Ordinal);
            Assert.Contains("retry", message, StringComparison.Ordinal);
            Assert.DoesNotContain("Copy", message, StringComparison.Ordinal);
            var arguments = Assert.Single(message.Split('`'), part => part.StartsWith('{'));
            using var json = JsonDocument.Parse(arguments);
            Assert.Equal(solution, json.RootElement.GetProperty("workspacePath").GetString());
            Assert.Equal(solution, Assert.Single(WorkspaceLoadGuidance.DiscoverSolutionCandidates(maxCandidates: 1)));

            var manager = SolutionManagerTestFactory.Create();
            var tools = new NavigationTools(manager, NullLogger<NavigationTools>.Instance);
            var file = Path.Combine(cwd, "Sample.cs");
            var references = await tools.FindSymbolReferences(filePath: file, line: 1, column: 1);
            var calls = await tools.GetCallGraph(file, "Widget", "Run");

            Assert.Contains(arguments, references, StringComparison.Ordinal);
            Assert.Contains(arguments, calls, StringComparison.Ordinal);
            Assert.False(manager.HasPublishedSemanticSnapshot);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", originalEnv);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Nested_solution_alone_is_a_candidate_and_both_search_roots_keep_their_choices()
    {
        var root = CreateTempRoot();
        var originalCwd = Environment.CurrentDirectory;
        var originalEnv = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");
        try
        {
            var cwd = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(cwd, "samples")).FullName;
            File.WriteAllText(Path.Combine(nested, "Sample.sln"), string.Empty);
            var ignored = Directory.CreateDirectory(Path.Combine(root, "obj")).FullName;
            File.WriteAllText(Path.Combine(ignored, "Ignored.sln"), string.Empty);
            Environment.CurrentDirectory = cwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", root);

            var message = WorkspaceLoadGuidance.FormatNoWorkspaceLoadedMessage();

            Assert.Contains("Sample.sln", message, StringComparison.Ordinal);
            Assert.DoesNotContain("Ignored.sln", message, StringComparison.Ordinal);
            Assert.DoesNotContain("workspacePath", message, StringComparison.Ordinal);
            Assert.Contains("require-solution=false", message, StringComparison.Ordinal);
            Assert.Empty(WorkspaceLoadGuidance.DiscoverSolutionCandidates(maxDepth: 0));

            File.WriteAllText(Path.Combine(root, "Root.sln"), string.Empty);
            File.WriteAllText(Path.Combine(cwd, "App.slnx"), string.Empty);
            message = WorkspaceLoadGuidance.FormatNoWorkspaceLoadedMessage();

            Assert.Contains("Root.sln", message, StringComparison.Ordinal);
            Assert.Contains("App.slnx", message, StringComparison.Ordinal);
            Assert.DoesNotContain("workspacePath", message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", originalEnv);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FormatClientCancelledWorkspaceLoadMessage_is_explicit_abort_not_msbuild()
    {
        var message = WorkspaceLoadGuidance.FormatClientCancelledWorkspaceLoadMessage(
            @"C:\repo\Tests.sln");

        Assert.Contains("Workspace Load Cancelled (client abort)", message, StringComparison.Ordinal);
        Assert.Contains("not an MSBuild", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timeout", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tests.sln", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Workspace Load Failed", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatMissingTargetFrameworkWorkspaceLoadMessage_is_not_nu1701_and_hints_bazel()
    {
        var diagnostics = new[]
        {
            "Failure: Msbuild failed when processing the file 'D:\\m\\src\\product\\private_project\\Autotests\\_sln_private\\generated\\Foo.csproj' with message: The \"ResolvePackageAssets\" task was not given a value for the required parameter \"TargetFramework\".",
        };

        var message = WorkspaceLoadGuidance.FormatMissingTargetFrameworkWorkspaceLoadMessage(
            @"D:\m\src\product\private_project\Autotests\_sln_private\private_solution.sln",
            diagnostics,
            configuration: null,
            platform: null);

        Assert.Contains("empty TargetFramework", message, StringComparison.Ordinal);
        Assert.Contains("not NU1701", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configuration", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Bazel/generated", message, StringComparison.Ordinal);
        Assert.Contains("Foo.csproj", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Successfully loaded", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatMissingCompileTargetWorkspaceLoadMessage_hints_inner_tfm()
    {
        var root = CreateTempRoot();
        try
        {
            File.WriteAllText(
                Path.Combine(root, "Directory.Build.props"),
                "<Project><TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks></Project>");
            var sln = Path.Combine(root, "Ecom.sln");
            File.WriteAllText(sln, string.Empty);

            var diagnostics = new[]
            {
                "Failure: Msbuild failed when processing the file 'C:\\src\\Contracts.csproj' with message: Project does not contain 'Compile' target.",
            };

            var message = WorkspaceLoadGuidance.FormatMissingCompileTargetWorkspaceLoadMessage(
                sln,
                diagnostics,
                configuration: null,
                platform: null,
                targetFramework: null);

            Assert.Contains("missing Compile target", message, StringComparison.Ordinal);
            Assert.Contains("CrossTargeting", message, StringComparison.Ordinal);
            Assert.Contains("targetFramework", message, StringComparison.Ordinal);
            Assert.Contains("net10.0", message, StringComparison.Ordinal);
            Assert.Contains("netstandard2.0", message, StringComparison.Ordinal);
            Assert.Contains("Contracts.csproj", message, StringComparison.Ordinal);
            Assert.Contains("get_code_skeleton", message, StringComparison.Ordinal);
            Assert.Contains("files", message, StringComparison.Ordinal);
            Assert.Contains("full", message, StringComparison.Ordinal);
            Assert.DoesNotContain("Successfully loaded", message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void FormatMissingCompileTargetWorkspaceLoadMessage_with_failed_tfm_names_files_group()
    {
        var message = WorkspaceLoadGuidance.FormatMissingCompileTargetWorkspaceLoadMessage(
            @"C:\repo\App.sln",
            diagnostics: ["Failure: Project does not contain 'Compile' target."],
            configuration: null,
            platform: null,
            targetFramework: "net10.0");

        Assert.Contains("get_code_skeleton", message, StringComparison.Ordinal);
        Assert.Contains("files", message, StringComparison.Ordinal);
        Assert.Contains("full", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatMissingTargetFrameworkWorkspaceLoadMessage_names_files_group_for_skeleton()
    {
        var diagnostics = new[]
        {
            "Failure: Msbuild failed when processing the file 'D:\\m\\src\\product\\private_project\\Autotests\\_sln_private\\generated\\Foo.csproj' with message: The \"ResolvePackageAssets\" task was not given a value for the required parameter \"TargetFramework\".",
        };

        var message = WorkspaceLoadGuidance.FormatMissingTargetFrameworkWorkspaceLoadMessage(
            @"D:\m\src\product\private_project\Autotests\_sln_private\private_solution.sln",
            diagnostics,
            configuration: null,
            platform: null);

        Assert.Contains("get_code_skeleton", message, StringComparison.Ordinal);
        Assert.Contains("files", message, StringComparison.Ordinal);
        Assert.Contains("full", message, StringComparison.Ordinal);
    }

    [Fact]
    public void IsRoslynMsBuildBuildHostFailure_detects_remote_xmakeelements_message()
    {
        var ex = new InvalidOperationException(
            "An exception of type System.TypeInitializationException was thrown: "
            + "The type initializer for 'Microsoft.Build.Shared.XMakeElements' threw an exception.");

        Assert.True(WorkspaceLoadGuidance.IsRoslynMsBuildBuildHostFailure(ex));
        Assert.True(WorkspaceLoadGuidance.IsRoslynMsBuildBuildHostFailure(ex.Message));
    }

    [Fact]
    public void IsRoslynMsBuildBuildHostFailure_detects_type_initializer_exception()
    {
        var ex = new TypeInitializationException(
            "Microsoft.Build.Shared.XMakeElements",
            new InvalidOperationException("assembly mismatch"));

        Assert.True(WorkspaceLoadGuidance.IsRoslynMsBuildBuildHostFailure(ex));
    }

    [Fact]
    public void FormatRoslynMsBuildBuildHostFailureMessage_is_not_sdk_mismatch()
    {
        var message = WorkspaceLoadGuidance.FormatRoslynMsBuildBuildHostFailureMessage(
            @"C:\Src\Sample Desktop App.sln");

        Assert.Contains("VS 2026 / MSBuild 18 BuildHost", message, StringComparison.Ordinal);
        Assert.Contains("XMakeElements", message, StringComparison.Ordinal);
        Assert.Contains("This is not", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MCP_MSBUILD_SDK_MISMATCH", message, StringComparison.Ordinal);
        Assert.Contains("Sample Desktop App.sln", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1.0.35", message, StringComparison.Ordinal);
        Assert.Contains("SDK-style", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Successfully loaded", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatCaughtException_prefers_build_host_report()
    {
        var inner = new InvalidOperationException(
            "The type initializer for 'Microsoft.Build.Shared.XMakeElements' threw an exception.");
        var wrapped = new RoslynMsBuildBuildHostException(
            WorkspaceLoadGuidance.FormatRoslynMsBuildBuildHostFailureMessage(@"C:\app.sln"),
            inner);

        var formatted = WorkspaceLoadGuidance.FormatCaughtException(
            wrapped,
            fallback: "Failed to find references for `Foo`: boom");

        Assert.Contains("VS 2026 / MSBuild 18 BuildHost", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to find references", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_test_list_shows_nested_solution_instead_of_reloading_the_root_solution()
    {
        var root = CreateTempRoot();
        var originalCwd = Environment.CurrentDirectory;
        var originalEnv = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");
        try
        {
            Environment.CurrentDirectory = root;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", root);
            var app = Path.Combine(root, "App.sln");
            var directory = Directory.CreateDirectory(Path.Combine(root, "tests"));
            var tests = Path.Combine(directory.FullName, "Tests.sln");
            File.WriteAllText(app, string.Empty);
            File.WriteAllText(tests, string.Empty);

            var message = WorkspaceLoadGuidance.FormatEmptyTestListMessage(app, projectCount: 1);

            Assert.Contains($"Loaded workspace:** `{app}`", message, StringComparison.Ordinal);
            Assert.Contains($"- `{tests}`", message, StringComparison.Ordinal);
            Assert.DoesNotContain($"- `{app}`", message, StringComparison.Ordinal);
            Assert.DoesNotContain("workspacePath", message, StringComparison.Ordinal);
            Assert.DoesNotContain("retry the query", message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", originalEnv);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void FormatEmptyTestListMessage_flags_csproj_scope()
    {
        var message = WorkspaceLoadGuidance.FormatEmptyTestListMessage(
            @"C:\repo\Common\Common.csproj",
            projectCount: 1);

        Assert.Contains("No tests found", message, StringComparison.Ordinal);
        Assert.Contains("Agent signal", message, StringComparison.Ordinal);
        Assert.Contains("Common.csproj", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("single `.csproj`", message, StringComparison.Ordinal);
        Assert.Contains("Projects in workspace:** 1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatFilteredTestListEmptyMessage_does_not_blame_workspace_scope()
    {
        var message = WorkspaceLoadGuidance.FormatFilteredTestListEmptyMessage(
            @"C:\repo\App.sln",
            projectName: "App.Tests",
            nameContains: "MissingTest");

        Assert.Contains("No tests matched the get_test_list filters", message, StringComparison.Ordinal);
        Assert.Contains("App.sln", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("projectName:** `App.Tests`", message, StringComparison.Ordinal);
        Assert.Contains("nameContains:** `MissingTest`", message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong project/solution is loaded", message, StringComparison.Ordinal);
        Assert.DoesNotContain("single `.csproj`", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatFilteredTestListEmptyMessage_states_how_many_tests_were_found()
    {
        var message = WorkspaceLoadGuidance.FormatFilteredTestListEmptyMessage(
            @"C:\repo\App.sln",
            projectName: null,
            nameContains: "NoSuchTest",
            totalTestMethodsFound: 42);

        Assert.Contains("**42** test methods were found", message, StringComparison.Ordinal);
        Assert.Contains("nameContains:** `NoSuchTest`", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatEmptyTestListMessage_says_filters_cannot_be_the_cause()
    {
        var message = WorkspaceLoadGuidance.FormatEmptyTestListMessage(
            @"C:\repo\App.sln",
            projectCount: 3,
            projectName: "App.Tests",
            nameContains: "AllSoftOrderCompletedValidation");

        Assert.Contains("Filters are not the cause", message, StringComparison.Ordinal);
        Assert.Contains("cannot change this result", message, StringComparison.Ordinal);
        Assert.Contains("Projects in workspace:** 3", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatEmptyTestListMessage_without_filters_omits_the_filter_note()
    {
        var message = WorkspaceLoadGuidance.FormatEmptyTestListMessage(
            @"C:\repo\App.sln",
            projectCount: 3);

        Assert.DoesNotContain("Filters are not the cause", message, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatNoMatchingTestsAgentHint_detects_path_mismatch_and_suffix_mode()
    {
        var message = WorkspaceLoadGuidance.FormatNoMatchingTestsAgentHint(
            loadedRoslynWorkspacePath: @"C:\repo\Common\Common.csproj",
            filterDescription: "Name suffix `.FooTests.Bar`",
            testTargetPath: @"C:\repo\Tests.sln");

        Assert.Contains("Agent diagnostics", message, StringComparison.Ordinal);
        Assert.Contains("Mismatch", message, StringComparison.Ordinal);
        Assert.Contains("name-suffix fallback", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tests.sln", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FormatNoMatchingTestsAgentHint_for_filter_without_workspace_names_backing_solution()
    {
        var message = WorkspaceLoadGuidance.FormatNoMatchingTestsAgentHint(
            loadedRoslynWorkspacePath: null,
            filterDescription: "Name suffix `.FooTests.Bar`",
            testTargetPath: "Tests.slnf");

        Assert.Contains("load_workspace` on the filter's backing `.sln` or `.slnx`", message, StringComparison.Ordinal);
        Assert.Contains("filter's selected projects and their dependencies", message, StringComparison.Ordinal);
        Assert.Contains("After confirming the project is in scope, use `get_test_list`", message, StringComparison.Ordinal);
    }

    [Fact]
    public void DiscoverSolutionCandidates_respects_maxCandidates()
    {
        var root = CreateTempRoot();
        var originalEnv = Environment.GetEnvironmentVariable("ROSLYN_MCP_WORKSPACE");

        try
        {
            for (var i = 0; i < 5; i++)
            {
                File.WriteAllText(Path.Combine(root, $"S{i}.sln"), string.Empty);
            }

            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", root);
            var found = WorkspaceLoadGuidance.DiscoverSolutionCandidates(maxCandidates: 2, maxDepth: 2);
            Assert.Equal(2, found.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ROSLYN_MCP_WORKSPACE", originalEnv);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void FormatSemanticWorkspaceUnavailableMessage_distinguishes_graph_from_semantics()
    {
        var message = WorkspaceLoadGuidance.FormatSemanticWorkspaceUnavailableMessage(
            "Error: Semantic workspace is unavailable.",
            "Failed",
            AnalyzerProvenanceCaptureGate.ReasonFailed,
            overlayAllowed: false,
            captureReused: true);

        Assert.Contains("Semantic workspace unavailable", message, StringComparison.Ordinal);
        Assert.Contains("MSBuild graph is open", message, StringComparison.Ordinal);
        Assert.Contains("Failed", message, StringComparison.Ordinal);
        Assert.Contains(AnalyzerProvenanceCaptureGate.ReasonFailed, message, StringComparison.Ordinal);
        Assert.Contains("not allowed", message, StringComparison.Ordinal);
        Assert.Contains("does **not** repair", message, StringComparison.Ordinal);
        Assert.Contains("reset_workspace", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Successfully loaded", message, StringComparison.Ordinal);
        Assert.DoesNotContain("0 rewritten", message, StringComparison.Ordinal);
    }

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "RoslynMcpWsGuide", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}

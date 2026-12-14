using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.TestRunner;

public sealed class TestRunEnvironmentTests
{
    [Theory]
    [InlineData("DOTNET_STARTUP_HOOKS", "unexpected")]
    [InlineData("PATH", "unexpected")]
    [InlineData("roslyn_mcp_analyzer_lifecycle", "1")]
    [InlineData("ROSLYN_MCP_ANALYZER_LIFECYCLE", "yes")]
    [InlineData("ROSLYN_MCP_ANALYZER_LIFECYCLE", null)]
    [InlineData("MODE", "left\0right")]
    [InlineData("mode", "1")]
    [InlineData("MODE_SUFFIX", "1")]
    [InlineData("BAD-NAME", "1")]
    [InlineData("1MODE", "1")]
    [InlineData("ROSLYN_MCP_TEST_ENVIRONMENT_ALLOWLIST", "anything")]
    public void Rejects_unknown_names_and_invalid_values_as_a_unit(string key, string? value)
    {
        var request = new Dictionary<string, string> { ["OTHER"] = "valid", [key] = value! };
        var error = TestRunEnvironment.Validate(
            request, "OTHER, MODE, BAD-NAME, 1MODE, ROSLYN_MCP_TEST_ENVIRONMENT_ALLOWLIST", out var environment);
        Assert.NotNull(error);
        Assert.Null(environment);
        Assert.DoesNotContain("unexpected", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_case_aliases_even_when_both_are_configured()
    {
        var request = new Dictionary<string, string> { ["MODE"] = "a", ["Mode"] = "b" };
        Assert.NotNull(TestRunEnvironment.Validate(request, "MODE,Mode", out var environment));
        Assert.Null(environment);
    }

    [Fact]
    public void Missing_and_empty_overrides_keep_the_inherited_environment()
    {
        Assert.Null(TestRunEnvironment.Validate(null, null, out var missing));
        Assert.Null(missing);
        Assert.Null(TestRunEnvironment.Validate(new Dictionary<string, string>(), null, out var empty));
        Assert.Null(empty);
    }

    [Fact]
    public async Task Parallel_requests_apply_snapshots_only_to_their_test_process()
    {
        const string key = "RMCP_TEST_ENVIRONMENT_PROBE";
        var original = Environment.GetEnvironmentVariable(key);
        var values = new[] { "one = two", "literal \"quote\" and $PATH", "café", "" };
        await Task.WhenAll(values.Select(value => Task.Run(() =>
        {
            var request = new Dictionary<string, string> { [key] = value };
            Assert.Null(TestRunEnvironment.Validate(request, $"SAMPLE, {key}", out var environment));
            request[key] = "changed";
            var test = DotNetCliRunner.CreateProcessStartInfo(
                "dotnet", "test Demo.csproj", Path.GetTempPath(), testEnvironment: environment);
            var build = DotNetCliRunner.CreateProcessStartInfo(
                "dotnet", "build Demo.csproj", Path.GetTempPath(), testEnvironment: environment);

            Assert.Equal(value, test.Environment[key]);
            Assert.Equal("test Demo.csproj", test.Arguments);
            Assert.Equal(original, build.Environment.TryGetValue(key, out var inherited) ? inherited : null);
        })));

        Assert.Equal(original, Environment.GetEnvironmentVariable(key));
    }

    [Fact]
    public async Task All_three_tools_reject_the_request_before_launch_without_echoing_its_value()
    {
        var tools = new TestTools(SolutionManagerTestFactory.Create(), NullLogger<TestTools>.Instance,
            (_, _, _, _, _) => throw new InvalidOperationException("Unexpected launch."));
        var request = new Dictionary<string, string> { ["INVALID-NAME"] = "sensitive-marker" };
        const string path = "Missing.csproj";
        string[] reports =
        [
            await tools.RunDotNetTest(path, environment: request),
            await tools.RunSpecificTest(path, className: "Sample", environment: request),
            await tools.RunTestByFilter(path, "Category=Smoke", binariesPath: "bin", environment: request)
        ];

        foreach (var report in reports)
        {
            Assert.Contains("`environment`", report, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive-marker", report, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Reading_a_retained_report_does_not_validate_or_apply_an_environment()
    {
        var tools = new TestTools(SolutionManagerTestFactory.Create(), NullLogger<TestTools>.Instance);
        var request = new Dictionary<string, string> { ["INVALID-NAME"] = "sensitive-marker" };
        var report = await tools.RunTestByFilter("Missing.csproj", "", reportCursor: "invalid", environment: request);
        Assert.Contains("cursor", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("`environment`", report, StringComparison.Ordinal);
    }

    [Fact(Timeout = 180000)]
    public async Task Real_test_process_observes_overrides_across_project_preflight_and_dll_routes()
    {
        var root = Directory.CreateTempSubdirectory("rmcp-test-environment-");
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var project = Path.Combine(root.FullName, "Sample.csproj");
            var solution = Path.Combine(root.FullName, "Sample.slnx");
            File.WriteAllText(solution, """<Solution><Project Path="Sample.csproj" /></Solution>""");
            WriteProject(project, root.FullName);

            var tools = new TestTools(manager, NullLogger<TestTools>.Instance);
            var original = Environment.GetEnvironmentVariable(TestRunEnvironment.LifecycleVariable);
            var flag = original == "1" ? "0" : "1";
            var request = new Dictionary<string, string> { [TestRunEnvironment.LifecycleVariable] = flag };
            var buildPath = Path.Combine(root.FullName, "build.txt");
            var testPath = Path.Combine(root.FullName, "test.txt");

            var all = await tools.RunDotNetTest(project, configuration: "Release", environment: request);
            AssertRun(all, flag);
            Assert.Equal("build=" + original, File.ReadAllText(buildPath).TrimEnd());

            var specific = await tools.RunSpecificTest(
                project, className: "Cases", noBuild: true, configuration: "Release", environment: request);
            AssertRun(specific, flag);

            MsBuildBootstrapper.Register();
            await manager.LoadAsync(solution, CancellationToken.None, configuration: "Release");
            var byFilter = await tools.RunTestByFilter(
                project, "FullyQualifiedName~Cases", binariesPath: Path.Combine(root.FullName, "bin", "Release", "net10.0"),
                buildPolicy: "always", environment: request);
            AssertRun(byFilter, flag);
            Assert.Equal("build=" + original, File.ReadAllText(buildPath).TrimEnd());

            var next = await tools.RunTestByFilter(project, "FullyQualifiedName~Cases", noBuild: true);
            AssertRun(next, original);
            Assert.Equal(original, Environment.GetEnvironmentVariable(TestRunEnvironment.LifecycleVariable));

            void AssertRun(string report, string? expected)
            {
                Assert.True(report.Contains("**1** · Passed: **1** · Failed: **0**", StringComparison.Ordinal), report);
                Assert.Equal("test=" + expected, File.ReadAllText(testPath));
                File.Delete(testPath);
            }
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            await manager.Baseline.CaptureTask.WaitAsync(TimeSpan.FromSeconds(30));
            root.Delete(recursive: true);
        }
    }

    private static void WriteProject(string project, string directory)
    {
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsTestProject>true</IsTestProject>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.0" />
              </ItemGroup>
              <Target Name="CaptureBuild" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)' != 'true'">
                <WriteLinesToFile File="build.txt" Overwrite="true" Lines="build=$(ROSLYN_MCP_ANALYZER_LIFECYCLE)" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "Cases.cs"), """
            using System;
            using System.IO;
            using Xunit;

            public class Cases
            {
                [Fact]
                public void Capture()
                {
                    var path = Path.GetFullPath("../../../test.txt", AppContext.BaseDirectory);
                    File.WriteAllText(path, "test=" + Environment.GetEnvironmentVariable("ROSLYN_MCP_ANALYZER_LIFECYCLE"));
                }
            }
            """);
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class CodeSkeletonToolsTests
{
    [Theory]
    [InlineData("Test")]
    [InlineData("tests")]
    public async Task Directory_scans_can_include_tests_but_still_exclude_build_output(string segment)
    {
        var tool = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var directory = root.CreateSubdirectory(segment).CreateSubdirectory("Suite");
            var file = Path.Combine(directory.FullName, "Sample.cs");
            File.WriteAllText(file, "class Sample { void Test() { } }");
            foreach (var output in new[] { "bin", "obj" })
            {
                var buildPath = directory.CreateSubdirectory(output).FullName;
                File.WriteAllText(Path.Combine(buildPath, "Generated.cs"), "class Generated { }");
            }

            var skipped = await tool.GetCodeSkeleton(directory.FullName);
            var included = await tool.GetCodeSkeleton(directory.FullName, includeTests: true);
            var direct = await tool.GetCodeSkeleton(file);

            Assert.Contains("includeTests=true", skipped, StringComparison.Ordinal);
            Assert.Contains("class Sample", included, StringComparison.Ordinal);
            Assert.DoesNotContain("Generated.cs", included, StringComparison.Ordinal);
            Assert.Equal(direct, included);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Directory_pages_follow_path_order_after_filtering_and_resume_beyond_twenty_files()
    {
        var tool = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var root = directory.FullName;
            var files = Enumerable.Range(0, 23)
                .Select(i => Path.Combine(root, i % 2 == 0 ? $"sample{i:D2}.cs" : $"Sample{i:D2}.cs"))
                .ToArray();
            foreach (var file in files.Reverse())
            {
                File.WriteAllText(file, "class Sample { }");
            }

            foreach (var name in new[] { "bin", "obj", "Tests" })
            {
                var excluded = directory.CreateSubdirectory(name);
                File.WriteAllText(Path.Combine(excluded.FullName, "Extra.cs"), "class Extra { }");
            }

            var first = await tool.GetCodeSkeleton(root);
            var second = await tool.GetCodeSkeleton(root, offset: 20, pageSize: 2);
            var last = await tool.GetCodeSkeleton(root, offset: 22, pageSize: 2);
            Assert.Equal(files.Take(20), Headers(first));
            Assert.Contains("Next offset: 20", first, StringComparison.Ordinal);
            Assert.Equal(files[20..22], Headers(second));
            Assert.Contains("Next offset: 22", second, StringComparison.Ordinal);
            Assert.Equal(files[22..], Headers(last));
            Assert.DoesNotContain("Next offset", last, StringComparison.Ordinal);
            Assert.Equal(first, await tool.GetCodeSkeleton(root, false, CancellationToken.None));

            var extra = await tool.GetCodeSkeleton(root, includeTests: true, offset: 23, pageSize: 100);
            Assert.Equal(Path.Combine(root, "Tests", "Extra.cs"), Assert.Single(Headers(extra)));
            var pastEnd = await tool.GetCodeSkeleton(root, offset: int.MaxValue);
            Assert.Empty(Headers(pastEnd));
            Assert.Contains("Matched 23", pastEnd, StringComparison.Ordinal);
            Assert.DoesNotContain("Next offset", pastEnd, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static string[] Headers(string page) => page.Split(Environment.NewLine)
            .Where(line => line.StartsWith("## `", StringComparison.Ordinal))
            .Select(line => line[4..^1])
            .ToArray();
    }

    [Theory]
    [InlineData(-1, 20, "offset")]
    [InlineData(0, 0, "pageSize")]
    [InlineData(0, 101, "pageSize")]
    public async Task Directory_pages_reject_invalid_bounds(int offset, int pageSize, string parameter)
    {
        var tool = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var report = await tool.GetCodeSkeleton(directory.FullName, offset: offset, pageSize: pageSize);
            Assert.StartsWith($"Error: `{parameter}`", report, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Workspace_skeleton_keeps_nested_regions_and_end_directives_on_separate_lines()
    {
        MsBuildBootstrapper.Register();
        var directory = Directory.CreateTempSubdirectory();
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var project = Path.Combine(directory.FullName, "App.csproj");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            var file = Path.Combine(directory.FullName, "Routes.cs");
            File.WriteAllText(file, """
                #region Types
                class Routes
                {
                    #region Members
                    #region Properties
                    public int Value { get; set; }
                    #endregion
                    public int Read() => Value;
                    public int Read(int index) => Value + index;
                    #endregion
                }
                #endregion
                """);
            var load = await manager.LoadAndPrepareAsync(project, false, CancellationToken.None);
            Assert.NotNull(load.Solution);
            var tool = new CodeAnalysisTools(manager, NullLogger<CodeAnalysisTools>.Instance);

            var skeleton = await tool.GetClassSkeleton(file);
            Assert.Equal(
                [
                    "```csharp",
                    "#region Types",
                    "class Routes",
                    "{",
                    "    #region Members",
                    "    #region Properties",
                    "    public int Value { get; set; }",
                    "    #endregion",
                    "    public int Read();",
                    "    public int Read(int index);",
                    "    #endregion",
                    "}",
                    "#endregion",
                    "```"
                ],
                skeleton.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

            var positions = await tool.GetClassSkeleton(file, includePositions: true);
            Assert.Contains("public int Value { get; set; } // 6:16", positions);
            Assert.Contains("public int Read(); // 8:16", positions);
            Assert.Contains("public int Read(int index); // 9:16", positions);

            var disk = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);
            var direct = await disk.GetCodeSkeleton(file);
            Assert.Equal(direct, await disk.GetCodeSkeleton(file, offset: 20, pageSize: 1));
            Assert.Contains("#region Properties", direct, StringComparison.Ordinal);
            Assert.DoesNotContain("=> Value", direct, StringComparison.Ordinal);
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Workspace_skeleton_keeps_import_regions_in_order_before_attributes_and_inside_namespaces()
    {
        MsBuildBootstrapper.Register();
        var directory = Directory.CreateTempSubdirectory();
        var manager = SolutionManagerTestFactory.Create();
        try
        {
            var project = Path.Combine(directory.FullName, "Imports.csproj");
            File.WriteAllText(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            var sources = new Dictionary<string, string>
            {
                ["Block.cs"] = """
                    #region Imports
                    using System;
                    #endregion
                    [assembly: CLSCompliant(true)]
                    namespace Block
                    {
                        #region Collections
                        using System.Collections;
                        #endregion
                        class Sample
                        {
                        }
                    }
                    """,
                ["File.cs"] = """
                    namespace FileScoped;
                    #region Imports
                    using System;
                    #endregion
                    class Sample
                    {
                    }
                    """
            };
            foreach (var (name, source) in sources)
            {
                File.WriteAllText(Path.Combine(directory.FullName, name), source);
            }

            var load = await manager.LoadAndPrepareAsync(project, false, CancellationToken.None);
            Assert.NotNull(load.Solution);
            var tool = new CodeAnalysisTools(manager, NullLogger<CodeAnalysisTools>.Instance);
            foreach (var (name, source) in sources)
            {
                var skeleton = await tool.GetClassSkeleton(Path.Combine(directory.FullName, name));
                var lines = skeleton.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(source.ReplaceLineEndings().Split(Environment.NewLine), lines[1..^1]);
            }
        }
        finally
        {
            await manager.ClearWorkspaceAsync();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GetCodeSkeleton_returns_friendly_message_when_path_missing()
    {
        var tool = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);

        var result = await tool.GetCodeSkeleton(path: null);

        Assert.Contains("`path` is required", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("decompile_type", result, StringComparison.OrdinalIgnoreCase);
    }
}

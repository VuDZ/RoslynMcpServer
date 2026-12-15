using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task GetCodeSkeleton_returns_friendly_message_when_path_missing()
    {
        var tool = new CodeSkeletonTools(NullLogger<CodeSkeletonTools>.Instance);

        var result = await tool.GetCodeSkeleton(path: null);

        Assert.Contains("`path` is required", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("decompile_type", result, StringComparison.OrdinalIgnoreCase);
    }
}

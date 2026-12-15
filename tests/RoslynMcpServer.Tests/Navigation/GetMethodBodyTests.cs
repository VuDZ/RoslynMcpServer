using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Tests.Support;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class GetMethodBodyTests
{
    [Fact]
    public async Task Overload_selection_uses_the_identifier_line_across_partial_declarations()
    {
        const string source = """
            partial class Sample { void Run() { } }
            partial class Sample
            {
                private void
                    Run(int count) { Work(count); }
            }
            """;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, source);
            var tool = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());

            var ambiguous = await tool.GetMethodBody(path, "Sample", "Run");
            Assert.Contains("Ambiguous method", ambiguous, StringComparison.Ordinal);
            Assert.Contains("1: Run()", ambiguous, StringComparison.Ordinal);
            Assert.Contains("5: Run(int count)", ambiguous, StringComparison.Ordinal);
            Assert.DoesNotContain("Work(count)", ambiguous, StringComparison.Ordinal);

            var selected = await tool.GetMethodBody(path, "Sample", "Run", declarationLine: 5);
            Assert.Contains("Work(count)", selected, StringComparison.Ordinal);
            Assert.DoesNotContain("Run()", selected, StringComparison.Ordinal);

            var missing = await tool.GetMethodBody(path, "Sample", "Run", declarationLine: 4);
            Assert.Contains("No declaration on line 4", missing, StringComparison.Ordinal);
            var invalid = await tool.GetMethodBody(path, "Sample", "Run", declarationLine: 0);
            Assert.Contains("must be positive", invalid, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Same_line_overloads_remain_ambiguous_with_a_line_selector()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "class Sample { void Run() { } void Run(int x) { } }");
            var tool = new UtilityTools(NullLogger<UtilityTools>.Instance, SolutionManagerTestFactory.Create());

            var result = await tool.GetMethodBody(path, "Sample", "Run", declarationLine: 1);

            Assert.Contains("Ambiguous method", result, StringComparison.Ordinal);
            Assert.Contains("read_file_range", result, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

using System.Text.Json.Nodes;
using RoslynMcpServer.Diagnostics;
using Xunit;

namespace RoslynMcpServer.Tests.Hosting;

public sealed class McpInboundProtocolLoggerTests
{
    [Theory]
    [InlineData("environment", """{"FLAG":"private-mark"}""")]
    [InlineData("Environment", "\"private-mark\"")]
    public void Hides_environment_before_truncation_and_preserves_original_arguments(string key, string json)
    {
        var args = new JsonObject { [key] = JsonNode.Parse(json), ["filter"] = "Category=Smoke" };
        var parameters = new JsonObject { ["name"] = "run_test_by_filter", ["arguments"] = args };
        var before = parameters.ToJsonString();

        var preview = McpInboundProtocolLogger.FormatParams(parameters, int.MaxValue);
        Assert.DoesNotContain("private-mark", preview, StringComparison.Ordinal);
        Assert.Contains("[redacted]", preview, StringComparison.Ordinal);
        Assert.Contains("Category=Smoke", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("private-mark", McpInboundProtocolLogger.FormatParams(parameters, 95), StringComparison.Ordinal);
        Assert.Equal(before, parameters.ToJsonString());
    }

    [Fact]
    public void Other_calls_keep_their_preview()
    {
        var parameters = JsonNode.Parse("""{"name":"list_projects","arguments":{"workspacePath":"App.sln"}}""")!;
        Assert.Equal(parameters.ToJsonString(), McpInboundProtocolLogger.FormatParams(parameters, int.MaxValue));
    }
}

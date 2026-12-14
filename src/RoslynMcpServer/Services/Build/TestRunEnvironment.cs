using System.Diagnostics;

namespace RoslynMcpServer.Services.Build;

/// <summary>Validated, per-call overrides for the test process and its descendants.</summary>
internal sealed class TestRunEnvironment
{
    internal const string AllowlistVariable = "ROSLYN_MCP_TEST_ENVIRONMENT_ALLOWLIST";
    internal const string LifecycleVariable = "ROSLYN_MCP_ANALYZER_LIFECYCLE";
    internal const string Description =
        "Non-secret dotnet test overrides only. Use {\"" + LifecycleVariable + "\":\"1\"}. See get_tool_help for allowed names.";

    private TestRunEnvironment(Dictionary<string, string> values)
    {
        _values = values;
    }

    internal static string? Validate(
        IReadOnlyDictionary<string, string>? requested,
        string? additionalNames,
        out TestRunEnvironment? environment)
    {
        environment = null;
        if (requested is null || requested.Count == 0)
        {
            return null;
        }

        var allowed = additionalNames?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Reject case aliases on every platform so Windows cannot merge different request entries.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in requested)
        {
            if (value is null || value.Contains('\0') || !values.TryAdd(name, value))
            {
                return "Error: `environment` requires distinct names and string values without NUL.";
            }

            if (name == LifecycleVariable)
            {
                if (value is not ("0" or "1"))
                {
                    return $"Error: `environment` requires `{LifecycleVariable}` to be a string flag (0 or 1).";
                }
            }
            else if (!IsAdditionalNameAllowed(name, allowed))
            {
                return $"Error: `environment` contains a disallowed name. Use `{LifecycleVariable}` or an exact name in `{AllowlistVariable}`.";
            }
        }

        environment = new TestRunEnvironment(values);
        return null;
    }

    internal void ApplyTo(ProcessStartInfo startInfo)
    {
        // The build and test share a runner. Keep overrides out of the build, SDK selection and server.
        if (!startInfo.Arguments.StartsWith("test ", StringComparison.Ordinal))
        {
            return;
        }

        foreach (var (name, value) in _values)
        {
            startInfo.Environment[name] = value;
        }
    }

    private static bool IsAdditionalNameAllowed(string name, string[]? allowed) =>
        allowed is not null
        && name.Length > 0
        && !char.IsAsciiDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
        && !name.Equals(LifecycleVariable, StringComparison.OrdinalIgnoreCase)
        && !name.Equals(AllowlistVariable, StringComparison.OrdinalIgnoreCase)
        && allowed.Contains(name, StringComparer.Ordinal);

    private readonly Dictionary<string, string> _values;
}

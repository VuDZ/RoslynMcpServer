using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Serilog;

namespace RoslynMcpServer.Diagnostics;

/// <summary>
/// Logs every incoming JSON-RPC message (before tool / handler dispatch) so you can correlate LM Studio traffic
/// with what the MCP host actually receives — including messages that fail later in the pipeline.
/// </summary>
public static class McpInboundProtocolLogger
{
    private const int DefaultMaxParamChars = 8000;

    /// <summary>
    /// Logs message metadata by default. Set <c>MCP_LOG_INCOMING_RPC=0</c> to disable or <c>full</c> for parameters.
    /// <c>MCP_LOG_INCOMING_RPC_MAX_CHARS</c> caps logged params size (default 8000). Use <c>0</c> for no limit.
    /// </summary>
    public static void Register(McpServerOptions options)
    {
        var mode = Environment.GetEnvironmentVariable("MCP_LOG_INCOMING_RPC");
        if (mode == "0" || string.Equals(mode, "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int? maxChars = string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase) ? GetMaxChars() : null;
        options.Filters.Message.IncomingFilters.Insert(0, next => async (context, cancellationToken) =>
        {
            LogMessage(context.JsonRpcMessage, maxChars);
            await next(context, cancellationToken).ConfigureAwait(false);
        });
    }

    private static int GetMaxChars()
    {
        var v = Environment.GetEnvironmentVariable("MCP_LOG_INCOMING_RPC_MAX_CHARS");
        if (string.IsNullOrWhiteSpace(v))
        {
            return DefaultMaxParamChars;
        }

        if (int.TryParse(v, out var n))
        {
            return n <= 0 ? int.MaxValue : n;
        }

        return DefaultMaxParamChars;
    }

    private static void LogMessage(JsonRpcMessage message, int? maxChars)
    {
        try
        {
            switch (message)
            {
                case JsonRpcRequest req when maxChars is int requestLimit:
                    Log.Information(
                        "MCP ← request id={JsonRpcId} method={Method} params={ParamsPreview}",
                        req.Id.ToString(),
                        req.Method,
                        FormatParams(req.Params, requestLimit));
                    break;
                case JsonRpcRequest req:
                    Log.Information(
                        "MCP ← request id={JsonRpcId} method={Method} tool={ToolName}",
                        req.Id.ToString(),
                        req.Method,
                        req.Method == "tools/call" ? GetToolName(req.Params) : null);
                    break;
                case JsonRpcNotification n when maxChars is int notificationLimit:
                    Log.Information(
                        "MCP ← notification method={Method} params={ParamsPreview}",
                        n.Method,
                        FormatParams(n.Params, notificationLimit));
                    break;
                case JsonRpcNotification n:
                    Log.Information("MCP ← notification method={Method}", n.Method);
                    break;
                default:
                    Log.Information(
                        "MCP ← message type={Type}",
                        message.GetType().Name);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "MCP ← failed to log inbound message");
        }
    }

    internal static string FormatParams(JsonNode? paramsNode, int maxChars)
    {
        if (paramsNode is null)
        {
            return "(none)";
        }

        string text;
        try
        {
            // Logging precedes validation. Redact even rejected overrides without changing the dispatched call.
            // Reading the active log would otherwise match the filter in this very request.
            // See docs/field-feedback-2026-12/verification-175/logs.md.
            var tool = GetToolName(paramsNode);
            var preview = tool is "read_log_tail" or "tail_tool_log"
                ? new JsonObject { ["name"] = tool }
                : RedactEnvironment(paramsNode);
            text = preview.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        catch
        {
            return "(unavailable)";
        }

        if (maxChars != int.MaxValue && text.Length > maxChars)
        {
            return $"{text.AsSpan(0, maxChars)}... [truncated {text.Length - maxChars} chars]";
        }

        return text;
    }

    private static string? GetToolName(JsonNode? parameters) =>
        parameters is JsonObject fields && fields["name"] is JsonValue name && name.TryGetValue<string>(out var tool)
            ? tool
            : null;

    private static JsonNode RedactEnvironment(JsonNode parameters)
    {
        if (parameters is not JsonObject fields || fields["arguments"] is not JsonObject arguments)
        {
            return parameters;
        }

        JsonNode? preview = null;
        foreach (var entry in arguments)
        {
            if (string.Equals(entry.Key, "environment", StringComparison.OrdinalIgnoreCase))
            {
                preview ??= parameters.DeepClone();
                preview["arguments"]![entry.Key] = "[redacted]";
            }
        }

        return preview ?? parameters;
    }
}

using System.Diagnostics;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynMcpServer.Diagnostics;

/// <summary>One process, one handshake and one tools/list. All offsets are from managed entry.</summary>
internal sealed class StartupProfiler(long main, DateTimeOffset mainUtc, bool detailed, TimeProvider? timeProvider = null)
{
    internal Func<bool>? IsTransportConnected { private get; set; }
    internal event Action<Dictionary<string, object?>>? Completed;

    private double Elapsed => _time.GetElapsedTime(main).TotalMilliseconds;

    internal void Mark(string name)
    {
        if (detailed)
        {
            _fields[name] = Elapsed;
        }
    }

    internal void Register(McpServerOptions options)
    {
        options.Filters.Message.IncomingFilters.Insert(0, next => async (context, token) =>
        {
            var exchange = Completed is null ? null : Receive(context.JsonRpcMessage);
            try
            {
                await next(context, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A cancelled handler can exit without any outgoing message.
                Finish(exchange, "cancelled");
                throw;
            }
        });

        options.Filters.Message.OutgoingFilters.Add(next => async (context, token) =>
        {
            var message = context.JsonRpcMessage;
            var exchange = Completed is null ? null : Match(message);
            var disconnected = exchange is not null && IsDisconnected();
            try
            {
                await next(context, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Finish(exchange, ex is OperationCanceledException ? "cancelled" : "send_failed");
                throw;
            }

            // SDK send completion does not prove that the client has read or accepted the response.
            var status = message is JsonRpcError ? "error" : "ok";
            Finish(exchange, disconnected ? "send_failed" : status);
        });
    }

    internal void HostStarted()
    {
        lock (_gate)
        {
            _hostStarted = Elapsed;
            TryPublish();
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            TryPublish(stopping: true);
        }
    }

    internal static double? EstimatePreMain(DateTimeOffset mainUtc, DateTimeOffset processStart) =>
        processStart <= mainUtc ? (mainUtc - processStart).TotalMilliseconds : null;

    private Exchange? Receive(JsonRpcMessage message)
    {
        lock (_gate)
        {
            // Publication can finish while this callback waits for the lock. Never retain another request ID.
            if (Completed is null)
            {
                return null;
            }

            switch (message)
            {
                case JsonRpcRequest { Method: "initialize" or "server/discover" } request when _handshake is null:
                    return _handshake = new Exchange(request.Id, request.Method, Elapsed);
                case JsonRpcNotification { Method: "notifications/initialized" }:
                    _initialized ??= Elapsed;
                    break;
                case JsonRpcRequest { Method: "tools/list" } request when _tools is null:
                    return _tools = new Exchange(request.Id, request.Method, Elapsed);
            }

            return null;
        }
    }

    private Exchange? Match(JsonRpcMessage message)
    {
        if (message is not (JsonRpcResponse or JsonRpcError) || message is not JsonRpcMessageWithId response)
        {
            return null;
        }

        lock (_gate)
        {
            if (_handshake?.Claim(response.Id) == true)
            {
                return _handshake;
            }

            return _tools?.Claim(response.Id) == true ? _tools : null;
        }
    }

    private bool IsDisconnected()
    {
        try
        {
            // SDK 2.2 StreamServerTransport.SendMessageAsync returns normally without writing after EOF.
            return IsTransportConnected?.Invoke() == false;
        }
        catch
        {
            return false;
        }
    }

    private void Finish(Exchange? exchange, string status)
    {
        if (exchange is null)
        {
            return;
        }

        lock (_gate)
        {
            if (exchange.Status is null)
            {
                exchange.Status = status;
                if (status is "ok" or "error")
                {
                    exchange.Response = Elapsed;
                }

                TryPublish();
            }
        }
    }

    private void TryPublish(bool stopping = false)
    {
        // The MCP service can receive requests before StartAsync returns. Never wait on either path.
        if (Completed is null || !stopping && (_hostStarted is null || _tools?.Status is null || _handshake is { Status: null }))
        {
            return;
        }

        _fields["process_to_main_ms"] = GetPreMainEstimate();
        _fields["host_started_ms"] = _hostStarted;
        _fields["handshake_method"] = _handshake?.Method;
        _fields["handshake_status"] = Status(_handshake);
        _fields["handshake_response_ms"] = _handshake?.Response;
        _fields["tools_list_status"] = Status(_tools);
        _fields["tools_list_response_ms"] = _tools?.Response;
        if (detailed)
        {
            _fields["handshake_request_ms"] = _handshake?.Request;
            _fields["handshake_processing_ms"] = _handshake?.Response - _handshake?.Request;
            _fields["initialized_ms"] = _initialized;
            _fields["tools_list_request_ms"] = _tools?.Request;
            var wait = _tools?.Request - _handshake?.Response;
            _fields["tools_list_wait_ms"] = wait >= 0 ? wait : null;
            _fields["tools_list_processing_ms"] = _tools?.Response - _tools?.Request;
        }

        var record = Completed;
        Completed = null;
        _handshake = _tools = null;
        try
        {
            record(_fields);
        }
        catch
        {
            // Diagnostics must preserve both the protocol result and the original send exception.
        }

        static string Status(Exchange? exchange) => exchange is null ? "missing" : exchange.Status ?? "incomplete";
    }

    private double? GetPreMainEstimate()
    {
        try
        {
            // Defer OS process inspection until after the first list response or shutdown.
            using var process = Process.GetCurrentProcess();
            return EstimatePreMain(mainUtc, process.StartTime.ToUniversalTime());
        }
        catch
        {
            return null;
        }
    }

    private sealed class Exchange(RequestId id, string method, double request)
    {
        internal string Method { get; } = method;
        internal double Request { get; } = request;
        internal double? Response { get; set; }
        internal string? Status { get; set; }

        internal bool Claim(RequestId responseId)
        {
            if (Status is not null || _pendingId != responseId)
            {
                return false;
            }

            // The client can reuse the ID after reading the response, before our send continuation runs.
            _pendingId = null;
            return true;
        }

        private RequestId? _pendingId = id;
    }

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, object?> _fields = new();
    private double? _hostStarted;
    private double? _initialized;
    private Exchange? _handshake;
    private Exchange? _tools;
}

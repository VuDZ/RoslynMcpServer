using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Diagnostics.UsageStatistics;
using Xunit;

namespace RoslynMcpServer.Tests.UsageStatistics;

public sealed class StartupProfilerTests
{
    [Fact]
    public async Task First_requests_match_typed_ids_and_include_the_send_but_exclude_the_client_gap()
    {
        var clock = new TestClock();
        var startup = new StartupProfiler(0, DateTimeOffset.UnixEpoch, detailed: true, clock);
        var records = new List<Dictionary<string, object?>>();
        startup.Completed += records.Add;
        var options = new McpServerOptions();
        startup.Register(options);
        await using var server = CreateServer();
        var receive = options.Filters.Message.IncomingFilters.Single()(async (_, _) => await Task.CompletedTask);
        var send = options.Filters.Message.OutgoingFilters.Single()(async (_, _) =>
        {
            await Task.Yield();
            clock.Now += 5;
        });

        clock.Now = 10;
        startup.Mark("msbuild_end_ms");
        clock.Now = 20;
        await receive(Request(server, "initialize", new RequestId(42)), default);
        await receive(Request(server, "server/discover", new RequestId("42")), default);
        await send(Response(server, new RequestId("42")), default);
        await send(Response(server, new RequestId(42)), default);
        clock.Now = 40;
        await receive(new MessageContext(server, new JsonRpcNotification { Method = "notifications/initialized" }), default);
        clock.Now = 70;
        var id = new RequestId("private-id");
        await receive(Request(server, "tools/list", id), default);
        await receive(Request(server, "tools/list", new RequestId(17)), default);
        await send(Response(server, new RequestId(17)), default);
        await send(new MessageContext(server, new JsonRpcError
        {
            Id = id,
            Error = new JsonRpcErrorDetail { Code = -32603, Message = "private-error" },
        }), default);

        Assert.Empty(records);
        startup.HostStarted();
        startup.Stop();
        var fields = Assert.Single(records);
        Assert.Equal(10d, fields["msbuild_end_ms"]);
        Assert.Null(fields["process_to_main_ms"]);
        Assert.Equal("initialize", fields["handshake_method"]);
        Assert.Equal("ok", fields["handshake_status"]);
        Assert.Equal(20d, fields["handshake_request_ms"]);
        Assert.Equal(30d, fields["handshake_response_ms"]);
        Assert.Equal(10d, fields["handshake_processing_ms"]);
        Assert.Equal(40d, fields["initialized_ms"]);
        Assert.Equal(70d, fields["tools_list_request_ms"]);
        Assert.Equal(40d, fields["tools_list_wait_ms"]);
        Assert.Equal(80d, fields["tools_list_response_ms"]);
        Assert.Equal(10d, fields["tools_list_processing_ms"]);
        Assert.Equal("error", fields["tools_list_status"]);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(fields));
    }

    [Fact]
    public async Task Reused_id_and_overlapping_send_continuations_keep_their_own_timestamps()
    {
        var clock = new TestClock();
        var startup = new StartupProfiler(0, DateTimeOffset.UnixEpoch, detailed: true, clock);
        var records = new List<Dictionary<string, object?>>();
        startup.Completed += records.Add;
        startup.HostStarted();
        var options = new McpServerOptions();
        startup.Register(options);
        await using var server = CreateServer();
        var id = new RequestId(1);
        var receive = options.Filters.Message.IncomingFilters.Single()(async (_, _) => await Task.CompletedTask);
        var outgoing = options.Filters.Message.OutgoingFilters.Single();
        var sendList = outgoing(async (_, _) => await Task.CompletedTask);
        var sendHandshake = outgoing(async (_, token) =>
        {
            clock.Now = 20;
            await receive(Request(server, "tools/list", id), token);
            clock.Now = 30;
            await sendList(Response(server, id), token);
            clock.Now = 40;
        });
        await receive(Request(server, "initialize", id), default);
        await sendHandshake(Response(server, id), default);

        var fields = Assert.Single(records);
        Assert.Equal(40d, fields["handshake_response_ms"]);
        Assert.Equal(30d, fields["tools_list_response_ms"]);
        Assert.Null(fields["tools_list_wait_ms"]);
    }

    [Fact]
    public async Task Disconnected_sdk_transport_returns_normally_without_sending()
    {
        using var output = new MemoryStream();
        await using var transport = new StreamServerTransport(Stream.Null, output, "closed");
        await transport.MessageReader.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(transport.IsConnected);
        var startup = new StartupProfiler(0, DateTimeOffset.UnixEpoch, detailed: false)
        {
            IsTransportConnected = () => transport.IsConnected,
        };
        var records = new List<Dictionary<string, object?>>();
        startup.Completed += records.Add;
        startup.HostStarted();
        var options = new McpServerOptions();
        startup.Register(options);
        await using var server = CreateServer();
        var id = new RequestId(1);
        var receive = options.Filters.Message.IncomingFilters.Single()(async (_, _) => await Task.CompletedTask);
        var sendCalled = false;
        var send = options.Filters.Message.OutgoingFilters.Single()(async (context, token) =>
        {
            sendCalled = true;
            await transport.SendMessageAsync(context.JsonRpcMessage, token);
        });
        await receive(Request(server, "tools/list", id), default);
        await send(Response(server, id), default);

        Assert.True(sendCalled);
        Assert.Equal(0, output.Length);
        var fields = Assert.Single(records);
        Assert.Equal("send_failed", fields["tools_list_status"]);
        Assert.Null(fields["tools_list_response_ms"]);
    }

    [Theory]
    [InlineData(true, "cancelled")]
    [InlineData(false, "send_failed")]
    public async Task Cancellation_and_transport_errors_propagate_without_recording_a_response(bool cancel, string status)
    {
        var startup = new StartupProfiler(0, DateTimeOffset.UnixEpoch, detailed: false);
        var records = new List<Dictionary<string, object?>>();
        startup.Completed += records.Add;
        startup.Completed += _ => throw new InvalidOperationException("Diagnostics failed.");
        startup.IsTransportConnected = () => throw new InvalidOperationException("Probe failed.");
        startup.HostStarted();
        var options = new McpServerOptions();
        startup.Register(options);
        await using var server = CreateServer();
        var id = new RequestId(1);
        var request = Request(server, "tools/list", id);
        var receive = options.Filters.Message.IncomingFilters.Single()(async (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            await Task.CompletedTask;
        });
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await receive(request, new CancellationToken(canceled: true)));
        }
        else
        {
            await receive(request, default);
            var send = options.Filters.Message.OutgoingFilters.Single()((_, _) => throw new IOException("private-error"));
            await Assert.ThrowsAsync<IOException>(async () => await send(Response(server, id), default));
        }

        var fields = Assert.Single(records);
        Assert.Equal("missing", fields["handshake_status"]);
        Assert.Equal(status, fields["tools_list_status"]);
        Assert.Null(fields["tools_list_response_ms"]);
        Assert.False(fields.ContainsKey("tools_list_request_ms"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_reports_incomplete_handshake_only_when_usage_is_enabled(bool enabled)
    {
        using var files = new UsageTestFiles();
        using var usage = new UsageStatisticsService(files.UsageDirectory, enabled);
        var startup = new StartupProfiler(TimeProvider.System.GetTimestamp(), DateTimeOffset.UtcNow, detailed: false);
        usage.TrackStartup(startup);
        var options = new McpServerOptions();
        startup.Register(options);
        await usage.StartAsync(default);
        startup.HostStarted();
        await using var server = CreateServer();
        var receive = options.Filters.Message.IncomingFilters.Single()(async (_, _) => await Task.CompletedTask);
        await receive(Request(server, "server/discover", new RequestId("private-id")), default);
        await usage.StopAsync(default);

        var events = await files.ReadEventsAsync(usage);
        if (!enabled)
        {
            Assert.Empty(events);
            Assert.False(Directory.Exists(files.UsageDirectory));
            return;
        }

        var profile = Assert.Single(events, row => row.GetProperty("ev").GetString() == "startup");
        Assert.Equal("incomplete", profile.GetProperty("handshake_status").GetString());
        Assert.Equal("missing", profile.GetProperty("tools_list_status").GetString());
        Assert.False(profile.TryGetProperty("initialized_ms", out _));
        Assert.DoesNotContain("private-id", profile.GetRawText());
    }

    [Fact]
    public void Process_estimate_rejects_wall_clock_skew()
    {
        var main = DateTimeOffset.UnixEpoch.AddMilliseconds(120);
        Assert.Equal(120d, StartupProfiler.EstimatePreMain(main, DateTimeOffset.UnixEpoch));
        Assert.Null(StartupProfiler.EstimatePreMain(main, main.AddMilliseconds(1)));
    }

    private static McpServer CreateServer() =>
        McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null, "startup-test"), new McpServerOptions());

    private static MessageContext Request(McpServer server, string method, RequestId id) =>
        new(server, new JsonRpcRequest { Id = id, Method = method, Params = new JsonObject { ["secret"] = "private-arg" } });

    private static MessageContext Response(McpServer server, RequestId id) =>
        new(server, new JsonRpcResponse { Id = id, Result = new JsonObject { ["instructions"] = "private-prompt" } });

    private sealed class TestClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        internal long Now { get; set; }

        public override long GetTimestamp() => Now;
    }
}

using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcpServer.Hosting;
using Xunit;

namespace RoslynMcpServer.Tests.Hosting;

[Collection("NavigationOverflowStore")]
public sealed class McpToolGroupEnablementIntegrationTests
{
    [Theory]
    [InlineData("find_usages")]
    [InlineData("find_implementations")]
    public async Task Navigation_accepts_cursor_only_and_legacy_continuations_through_the_sdk(string name)
    {
        await using var session = await LiteSession.StartAsync(McpInitializeHandshake.ProtocolVersion, new McpClientHandlers());
        if (name == "find_implementations")
        {
            var enable = await session.Client.CallToolAsync(
                "enable_tool_group",
                new Dictionary<string, object?> { ["group"] = "navigation" },
                cancellationToken: session.Token);
            Assert.False(enable.IsError ?? false);
        }

        var tools = await session.Client.ListToolsAsync(cancellationToken: session.Token);
        var schema = Assert.Single(tools, tool => tool.Name == name).JsonSchema;
        if (schema.TryGetProperty("required", out var required))
        {
            Assert.DoesNotContain("symbolName", required.EnumerateArray().Select(property => property.GetString()));
        }

        var arguments = new Dictionary<string, object?>();
        var missing = await CallAsync();
        Assert.Contains("provide `symbolName`", missing, StringComparison.Ordinal);
        Assert.Contains("`overflowCursor`", missing, StringComparison.Ordinal);

        // A stored result must be readable even with no workspace available for a new search.
        var first = new string('x', NavigationOverflowStore.ChunkChars);
        var cursor = NavigationOverflowStore.TryStore(first + "last").CursorId;
        Assert.NotNull(cursor);
        arguments["overflowCursor"] = cursor;
        var page = await CallAsync();
        Assert.Contains(first, page, StringComparison.Ordinal);
        Assert.Contains(cursor, page, StringComparison.Ordinal);

        arguments["symbolName"] = "Demo.Widget";
        var last = await CallAsync();
        Assert.Contains("last", last, StringComparison.Ordinal);
        Assert.Contains("Overflow exhausted", last, StringComparison.Ordinal);

        arguments.Remove("symbolName");
        Assert.Contains("unknown or expired", await CallAsync(), StringComparison.Ordinal);

        async Task<string> CallAsync()
        {
            var result = await session.Client.CallToolAsync(name, arguments, cancellationToken: session.Token);
            Assert.False(result.IsError ?? false);
            return ReadText(result);
        }
    }

    [Fact]
    public async Task Initialize_handshake_receives_one_tools_list_changed_without_listen()
    {
        var notifications = 0;
        await using var session = await LiteSession.StartAsync(
            McpInitializeHandshake.ProtocolVersion,
            ListChangedHandlers(() => Interlocked.Increment(ref notifications)));

        Assert.Equal(McpInitializeHandshake.ProtocolVersion, session.Client.NegotiatedProtocolVersion);

        var before = await session.Client.ListToolsAsync(cancellationToken: session.Token);
        Assert.DoesNotContain(before, t => t.Name == "list_directory_tree");
        Assert.Contains(before, t => t.Name == "enable_tool_group");

        var enable = await session.Client.CallToolAsync(
            "enable_tool_group",
            new Dictionary<string, object?> { ["group"] = "files" },
            cancellationToken: session.Token);
        Assert.False(enable.IsError ?? false);
        Assert.Contains("`list_directory_tree`", ReadText(enable), StringComparison.Ordinal);

        await WaitForAsync(() => Volatile.Read(ref notifications) >= 1, session.Token);
        Assert.Equal(1, Volatile.Read(ref notifications));

        var after = await session.Client.ListToolsAsync(cancellationToken: session.Token);
        var tree = Assert.Single(after, t => t.Name == "list_directory_tree");
        Assert.Equal(JsonValueKind.Object, tree.JsonSchema.ValueKind);
        Assert.True(
            tree.JsonSchema.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("directoryPath", out _),
            "list_directory_tree schema should include directoryPath.");

        var temp = Directory.CreateTempSubdirectory("mcp-epoch3-");
        try
        {
            var branch = temp.CreateSubdirectory("branch");
            var deep = branch.CreateSubdirectory("deep");
            temp.CreateSubdirectory("obj");
            await File.WriteAllTextAsync(Path.Combine(deep.FullName, "hidden.txt"), "ok", session.Token);
            await File.WriteAllTextAsync(Path.Combine(branch.FullName, "nested.txt"), "ok", session.Token);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "readme.txt"), "ok", session.Token);
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, "first.txt"), "ok", session.Token);

            var listed = await session.Client.CallToolAsync(
                "list_directory_tree",
                new Dictionary<string, object?>
                {
                    ["directoryPath"] = temp.FullName,
                    ["maxDepth"] = 2,
                },
                cancellationToken: session.Token);

            Assert.False(listed.IsError ?? false);
            var expected = string.Join(
                Environment.NewLine,
                temp.Name,
                "├── branch/",
                "│   ├── deep/",
                "│   └── nested.txt",
                "├── first.txt",
                "└── readme.txt");
            Assert.Equal(expected, ReadText(listed));
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        var noop = await session.Client.CallToolAsync(
            "enable_tool_group",
            new Dictionary<string, object?> { ["group"] = "files" },
            cancellationToken: session.Token);
        Assert.False(noop.IsError ?? false);
        Assert.Contains("already active", ReadText(noop), StringComparison.Ordinal);
        var second = await BecameTrueAsync(() => Volatile.Read(ref notifications) >= 2, TimeSpan.FromMilliseconds(200), session.Token);
        Assert.False(second);
        Assert.Equal(1, Volatile.Read(ref notifications));
    }

    [Fact]
    public async Task July_2026_client_gets_tools_list_changed_only_after_subscriptions_listen()
    {
        var notifications = 0;
        var acknowledged = 0;
        await using var session = await LiteSession.StartAsync(
            McpInitializeHandshake.SubscriptionProtocolVersion,
            ListChangedHandlers(
                () => Interlocked.Increment(ref notifications),
                () => Interlocked.Increment(ref acknowledged)));

        Assert.Equal(McpInitializeHandshake.SubscriptionProtocolVersion, session.Client.NegotiatedProtocolVersion);

        var enableFiles = await session.Client.CallToolAsync(
            "enable_tool_group",
            new Dictionary<string, object?> { ["group"] = "files" },
            cancellationToken: session.Token);
        Assert.False(enableFiles.IsError ?? false);

        // The revision does not push list changes onto the session. A short wait is the negative check.
        var pushedEarly = await BecameTrueAsync(
            () => Volatile.Read(ref notifications) >= 1,
            TimeSpan.FromMilliseconds(300),
            session.Token);
        Assert.False(pushedEarly);
        Assert.Equal(0, Volatile.Read(ref notifications));

        var afterFiles = await session.Client.ListToolsAsync(cancellationToken: session.Token);
        Assert.Contains(afterFiles, t => t.Name == "list_directory_tree");

        await using var listen = session.ListenForToolListChanges();
        var acknowledgedTask = WaitForAsync(() => Volatile.Read(ref acknowledged) >= 1, session.Token);
        var finished = await Task.WhenAny(acknowledgedTask, listen.Completion);
        if (finished == listen.Completion)
        {
            await listen.Completion;
        }

        await acknowledgedTask;

        var enableNavigation = await session.Client.CallToolAsync(
            "enable_tool_group",
            new Dictionary<string, object?> { ["group"] = "navigation" },
            cancellationToken: session.Token);
        Assert.False(enableNavigation.IsError ?? false);
        await WaitForAsync(() => Volatile.Read(ref notifications) >= 1, session.Token);
        Assert.Equal(1, Volatile.Read(ref notifications));
    }

    private static McpClientHandlers ListChangedHandlers(Action onListChanged, Action? onAcknowledged = null)
    {
        List<KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>> handlers =
        [
            new(
                NotificationMethods.ToolListChangedNotification,
                (_, _) =>
                {
                    onListChanged();
                    return ValueTask.CompletedTask;
                }),
        ];
        if (onAcknowledged is not null)
        {
            handlers.Add(new(
                NotificationMethods.SubscriptionsAcknowledgedNotification,
                (_, _) =>
                {
                    onAcknowledged();
                    return ValueTask.CompletedTask;
                }));
        }

        return new McpClientHandlers { NotificationHandlers = handlers };
    }

    private static string ReadText(CallToolResult result) =>
        string.Join(
            Environment.NewLine,
            result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task<bool> BecameTrueAsync(
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            while (!condition())
            {
                await Task.Delay(20, timeoutSource.Token);
            }

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static IHost BuildLiteHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRoslynMcpServerTools(new McpToolProfileOptions { Profile = "lite" });
        return builder.Build();
    }

    private sealed class LiteSession : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly CancellationTokenSource _cts;
        private readonly McpServer _server;
        private readonly StreamServerTransport _serverTransport;
        private readonly Task _serverTask;
        private readonly McpClient _client;

        private LiteSession(
            IHost host,
            CancellationTokenSource cts,
            McpServer server,
            StreamServerTransport serverTransport,
            Task serverTask,
            McpClient client)
        {
            _host = host;
            _cts = cts;
            _server = server;
            _serverTransport = serverTransport;
            _serverTask = serverTask;
            _client = client;
        }

        public McpClient Client => _client;

        public CancellationToken Token => _cts.Token;

        public static async Task<LiteSession> StartAsync(string protocolVersion, McpClientHandlers handlers)
        {
            var host = BuildLiteHost();
            var options = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var serverTransport = new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream(),
                serverName: "group-enablement-test");
            var server = McpServer.Create(
                serverTransport,
                options,
                host.Services.GetService<ILoggerFactory>(),
                host.Services);
            var serverTask = server.RunAsync(cts.Token);
            try
            {
                var client = await McpClient.CreateAsync(
                    new StreamClientTransport(
                        clientToServer.Writer.AsStream(),
                        serverToClient.Reader.AsStream()),
                    new McpClientOptions
                    {
                        ProtocolVersion = protocolVersion,
                        ClientInfo = new Implementation { Name = "group-enablement-test", Version = "1.0" },
                        Handlers = handlers,
                    },
                    cancellationToken: cts.Token);
                return new LiteSession(host, cts, server, serverTransport, serverTask, client);
            }
            catch
            {
                await cts.CancelAsync();
                try
                {
                    await serverTask;
                }
                catch (OperationCanceledException)
                {
                }

                await server.DisposeAsync();
                await serverTransport.DisposeAsync();
                host.Dispose();
                cts.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The listen request stays open until cancelled. Notifications are what the caller waits for.
        /// </summary>
        public ToolListListen ListenForToolListChanges()
        {
            var listenCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var listen = _client.SendRequestAsync<SubscriptionsListenRequestParams, EmptyResult>(
                RequestMethods.SubscriptionsListen,
                new SubscriptionsListenRequestParams
                {
                    Notifications = new SubscriptionsListenNotifications { ToolsListChanged = true },
                },
                McpJsonUtilities.DefaultOptions,
                cancellationToken: listenCancellation.Token);
            return new ToolListListen(listenCancellation, listen);
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _cts.CancelAsync();
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException)
            {
            }

            await _server.DisposeAsync();
            await _serverTransport.DisposeAsync();
            _host.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class ToolListListen : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task<EmptyResult> _listen;

        public ToolListListen(CancellationTokenSource cts, ValueTask<EmptyResult> listen)
        {
            _cts = cts;
            _listen = listen.AsTask();
        }

        public Task<EmptyResult> Completion => _listen;

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try
            {
                await _listen;
            }
            catch (OperationCanceledException)
            {
            }
            catch (McpException) when (_cts.IsCancellationRequested)
            {
            }

            _cts.Dispose();
        }
    }
}

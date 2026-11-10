using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsCommander.McpServer.Bridge;
using WindowsCommander.McpServer.Http;

namespace WindowsCommander.Tests;

/// <summary>
/// Stands in for the shared instance: answers like HttpTransportServer
/// (session header at initialize, 202 for notifications, 404 for an unknown
/// session) and echoes each request id. "slow" waits; "refuse" can be set to
/// make the next posts fail as if nothing listened.
/// </summary>
internal sealed class FakeBridgeTransport : IBridgeTransport
{
    private readonly string sessionId;

    public FakeBridgeTransport(string sessionId, string url = "http://127.0.0.1:1/mcp")
    {
        this.sessionId = sessionId;
        Url = url;
    }

    public string Url { get; }

    public ConcurrentQueue<(string Json, IReadOnlyDictionary<string, string> Headers)> Posts { get; } = new();

    public ConcurrentQueue<string> Deleted { get; } = new();

    /// <summary>When true, every post answers 404 (the session is gone).</summary>
    public bool SessionGone { get; set; }

    /// <summary>When true, every post fails before it is sent (connection refused).</summary>
    public bool Refuse { get; set; }

    public bool Disposed { get; private set; }

    public async Task<BridgeReply> PostAsync(string json, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        if (Refuse)
        {
            throw new BridgeTransportException("connection refused", delivered: false);
        }

        Posts.Enqueue((json, new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)));
        var message = JsonNode.Parse(json)!.AsObject();
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];

        if (method == "initialize")
        {
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["_meta"] = new JsonObject { ["windows-commander"] = new JsonObject { ["mode"] = "http", ["pid"] = 999 } }
                }
            };
            return new BridgeReply(200, body.ToJsonString(), sessionId);
        }

        if (SessionGone || !headers.TryGetValue(HttpTransportServer.SessionHeader, out var presented) || presented != sessionId)
        {
            var notFound = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32001, ["message"] = "Session not found" }
            };
            return new BridgeReply(404, notFound.ToJsonString(), null);
        }

        if (id is null)
        {
            return new BridgeReply(202, null, null);
        }

        if (method == "slow")
        {
            await Task.Delay(400, cancellationToken);
        }

        var result = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = new JsonObject { ["method"] = method, ["session"] = sessionId }
        };
        return new BridgeReply(200, result.ToJsonString(), null);
    }

    public Task DeleteSessionAsync(string id, CancellationToken cancellationToken)
    {
        Deleted.Enqueue(id);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Disposed = true;
    }
}

public class StdioHttpBridgeTests
{
    private const string Initialize = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"claude-code"}}}""";

    private sealed class Harness
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public StdioHttpBridge Create(IBridgeTransport transport, bool unattended = false, Func<CancellationToken, Task<IBridgeTransport?>>? reconnect = null)
        {
            return new StdioHttpBridge(transport, reconnect ?? (_ => Task.FromResult<IBridgeTransport?>(null)), unattended, line =>
            {
                Lines.Enqueue(line);
                return Task.CompletedTask;
            });
        }

        public async Task<JsonObject> WaitForIdAsync(string idJson, int timeoutMs = 3000)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                foreach (var line in Lines)
                {
                    var node = JsonNode.Parse(line)!.AsObject();
                    if (node["id"]?.ToJsonString() == idJson)
                    {
                        return node;
                    }
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"No response with id {idJson}. Lines: {string.Join(" | ", Lines)}");
        }
    }

    [Fact]
    public async Task Initialize_OpensTheSession_AndReportsBridgeMode()
    {
        var harness = new Harness();
        var transport = new FakeBridgeTransport("S1", "http://127.0.0.1:47821/mcp");
        var bridge = harness.Create(transport, unattended: true);

        bridge.Accept(Initialize);
        var response = await harness.WaitForIdAsync("0");

        var meta = response["result"]!["_meta"]!["windows-commander"]!;
        Assert.Equal("bridge", meta["mode"]!.GetValue<string>());
        Assert.Equal("http", meta["instanceMode"]!.GetValue<string>());
        Assert.Equal(Environment.ProcessId, meta["bridgePid"]!.GetValue<int>());
        Assert.Equal("http://127.0.0.1:47821/mcp", meta["sharedUrl"]!.GetValue<string>());
        Assert.Equal("S1", bridge.SessionId);

        Assert.True(transport.Posts.TryPeek(out var post));
        Assert.Equal("1", post.Headers[HttpTransportServer.UnattendedHeader]);
        Assert.Equal("1", post.Headers[HttpTransportServer.BridgeHeader]);
        Assert.False(post.Headers.ContainsKey(HttpTransportServer.SessionHeader));
    }

    [Fact]
    public async Task AttendedClient_SendsUnattendedZero()
    {
        var harness = new Harness();
        var transport = new FakeBridgeTransport("S1");
        harness.Create(transport, unattended: false).Accept(Initialize);
        await harness.WaitForIdAsync("0");

        Assert.True(transport.Posts.TryPeek(out var post));
        Assert.Equal("0", post.Headers[HttpTransportServer.UnattendedHeader]);
    }

    [Fact]
    public async Task ConcurrentRequests_KeepTheirIds_AndASlowCallDoesNotBlockAFastOne()
    {
        var harness = new Harness();
        var transport = new FakeBridgeTransport("S1");
        var bridge = harness.Create(transport);
        bridge.Accept(Initialize);
        bridge.Accept("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        var stopwatch = Stopwatch.StartNew();
        bridge.Accept("""{"jsonrpc":"2.0","id":"slow-1","method":"slow"}""");
        bridge.Accept("""{"jsonrpc":"2.0","id":7,"method":"fast"}""");
        bridge.Accept("""{"jsonrpc":"2.0","id":"slow-2","method":"slow"}""");

        var fast = await harness.WaitForIdAsync("7");
        var fastAt = stopwatch.ElapsedMilliseconds;
        var slow1 = await harness.WaitForIdAsync("\"slow-1\"");
        var slow2 = await harness.WaitForIdAsync("\"slow-2\"");
        var allAt = stopwatch.ElapsedMilliseconds;

        Assert.Equal("fast", fast["result"]!["method"]!.GetValue<string>());
        Assert.Equal("slow", slow1["result"]!["method"]!.GetValue<string>());
        Assert.Equal("slow", slow2["result"]!["method"]!.GetValue<string>());
        Assert.True(fastAt < 350, $"fast reply took {fastAt} ms: blocked behind a slow call");
        Assert.True(allAt < 1100, $"two slow calls took {allAt} ms: they ran one after the other");

        // Fast came back before the slow ones it overtook.
        var order = harness.Lines.Select(l => JsonNode.Parse(l)!["id"]?.ToJsonString()).ToList();
        Assert.True(order.IndexOf("7") < order.IndexOf("\"slow-1\""));

        // Every message after initialize carries the session and the protocol version.
        foreach (var (json, headers) in transport.Posts.Skip(1))
        {
            Assert.Equal("S1", headers[HttpTransportServer.SessionHeader]);
            Assert.Equal("2025-06-18", headers[HttpTransportServer.ProtocolHeader]);
        }

        // The notification was forwarded and produced no line.
        Assert.Contains(transport.Posts, p => p.Json.Contains("notifications/initialized"));
        Assert.Equal(4, harness.Lines.Count);
    }

    [Fact]
    public async Task RequestBeforeInitialize_IsAnError()
    {
        var harness = new Harness();
        var transport = new FakeBridgeTransport("S1");
        harness.Create(transport).Accept("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");

        var response = await harness.WaitForIdAsync("1");

        Assert.Equal(-32002, response["error"]!["code"]!.GetValue<int>());
        Assert.Empty(transport.Posts);
    }

    [Fact]
    public async Task ParseError_AndBatch_AreAnsweredLocally()
    {
        var harness = new Harness();
        var bridge = harness.Create(new FakeBridgeTransport("S1"));

        bridge.Accept("{not json");
        bridge.Accept("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""");
        await Task.Delay(100);

        var codes = harness.Lines.Select(l => JsonNode.Parse(l)!["error"]!["code"]!.GetValue<int>()).OrderBy(c => c).ToArray();
        Assert.Equal(new[] { -32700, -32600 }.OrderBy(c => c), codes);
    }

    [Fact]
    public async Task SessionGone_ReconnectsReplaysInitialize_AndRetriesOnce()
    {
        var harness = new Harness();
        var first = new FakeBridgeTransport("S1");
        var second = new FakeBridgeTransport("S2");
        var reconnects = 0;
        var bridge = harness.Create(first, reconnect: _ =>
        {
            Interlocked.Increment(ref reconnects);
            return Task.FromResult<IBridgeTransport?>(second);
        });

        bridge.Accept(Initialize);
        await harness.WaitForIdAsync("0");
        first.SessionGone = true;   // the instance restarted

        bridge.Accept("""{"jsonrpc":"2.0","id":5,"method":"tools/list"}""");
        var response = await harness.WaitForIdAsync("5");

        Assert.Equal("S2", response["result"]!["session"]!.GetValue<string>());
        Assert.Equal(1, reconnects);
        Assert.Equal("S2", bridge.SessionId);
        Assert.True(first.Disposed);
        // The new instance saw the replayed initialize, notifications/initialized, then the retry.
        var methods = second.Posts.Select(p => JsonNode.Parse(p.Json)!["method"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list" }, methods);
        Assert.Contains("claude-code", second.Posts.First().Json);
    }

    [Fact]
    public async Task ConnectionRefused_Reconnects()
    {
        var harness = new Harness();
        var first = new FakeBridgeTransport("S1");
        var second = new FakeBridgeTransport("S2");
        var bridge = harness.Create(first, reconnect: _ => Task.FromResult<IBridgeTransport?>(second));

        bridge.Accept(Initialize);
        await harness.WaitForIdAsync("0");
        first.Refuse = true;

        bridge.Accept("""{"jsonrpc":"2.0","id":6,"method":"tools/list"}""");
        var response = await harness.WaitForIdAsync("6");

        Assert.Equal("S2", response["result"]!["session"]!.GetValue<string>());
    }

    [Fact]
    public async Task NoInstanceToReconnectTo_ReturnsAnErrorWithTheRequestId()
    {
        var harness = new Harness();
        var first = new FakeBridgeTransport("S1");
        var bridge = harness.Create(first);

        bridge.Accept(Initialize);
        await harness.WaitForIdAsync("0");
        first.Refuse = true;

        bridge.Accept("""{"jsonrpc":"2.0","id":"x","method":"tools/list"}""");
        var response = await harness.WaitForIdAsync("\"x\"");

        Assert.Equal(-32603, response["error"]!["code"]!.GetValue<int>());
        Assert.Contains("unreachable", response["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Complete_EndsTheHttpSession()
    {
        var harness = new Harness();
        var transport = new FakeBridgeTransport("S1");
        var bridge = harness.Create(transport);
        bridge.Accept(Initialize);
        await harness.WaitForIdAsync("0");

        await bridge.CompleteAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(new[] { "S1" }, transport.Deleted.ToArray());
    }

    [Fact]
    public async Task OverRealHttp_TheBridgeTalksToTheTransportServer()
    {
        // End to end without a desktop: bridge -> HttpBridgeTransport -> HttpTransportServer -> fake handler.
        var token = DiscoveryFile.NewToken();
        var listener = HttpTransportServer.Bind(0);
        var port = HttpTransportServer.BoundPort(listener);
        var sessions = new SessionStore();
        await using var server = new HttpTransportServer(listener, port, token, new FakeMcpHandler(), sessions, () => new { pid = Environment.ProcessId });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = server.RunAsync(cts.Token);

        var record = new DiscoveryRecord
        {
            Url = server.Url,
            Port = port,
            Pid = Environment.ProcessId,
            Token = token,
            Version = "test",
            StartedAt = DateTimeOffset.UtcNow,
            InstanceId = "test",
            Running = true
        };
        var harness = new Harness();
        var bridge = harness.Create(new HttpBridgeTransport(record), unattended: true);

        bridge.Accept(Initialize);
        await harness.WaitForIdAsync("0");
        bridge.Accept("""{"jsonrpc":"2.0","id":1,"method":"whoami"}""");
        var whoami = await harness.WaitForIdAsync("1");

        var context = whoami["result"]!;
        Assert.Equal("bridge", context["transport"]!.GetValue<string>());
        Assert.True(context["unattended"]!.GetValue<bool>());
        Assert.Equal("claude-code", context["clientName"]!.GetValue<string>());
        Assert.Equal(1, sessions.Count);

        await bridge.CompleteAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, sessions.Count);

        cts.Cancel();
        await run;
    }
}

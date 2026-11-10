using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WindowsCommander.McpServer;
using WindowsCommander.McpServer.Http;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.Tests;

/// <summary>
/// Stands in for McpRequestHandler: answers initialize like the real one
/// (records client info), echoes the session for "whoami", and waits for
/// "slow".
/// </summary>
internal sealed class FakeMcpHandler : IMcpRequestHandler
{
    public List<string> Notifications { get; } = [];

    public async Task<JsonRpcResponse?> HandleAsync(JsonRpcRequest request, McpSession session, CancellationToken cancellationToken)
    {
        if (request.Id is null)
        {
            lock (Notifications)
            {
                Notifications.Add(request.Method);
            }

            return null;
        }

        switch (request.Method)
        {
            case "initialize":
                var clientInfo = McpRequestHandler.GetProperty(request.Params, "clientInfo");
                var name = McpRequestHandler.GetProperty(clientInfo, "name")?.GetString();
                session.Initialize(name, "1.0", McpRequestHandler.NegotiateProtocolVersion(request.Params));
                return JsonRpcResponse.Success(request.Id, new { protocolVersion = session.ProtocolVersion });
            case "fail-initialize":
                return JsonRpcResponse.Failure(request.Id, -32602, "nope");
            case "whoami":
                return JsonRpcResponse.Success(request.Id, session.ToCallContext());
            case "slow":
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
                return JsonRpcResponse.Success(request.Id, new { slow = true });
            default:
                return JsonRpcResponse.Failure(request.Id, -32601, "Method not found");
        }
    }
}

public class RequestGateTests
{
    private const string Token = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG";

    private static HttpRequestLite Request(params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            map[name] = value;
        }

        return new HttpRequestLite("POST", "/mcp", "HTTP/1.1", map, []);
    }

    [Theory]
    [InlineData("127.0.0.1:47821", true)]
    [InlineData("127.0.0.1:47822", false)]
    [InlineData("localhost:47821", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("[::1]:47821", false)]
    [InlineData("evil.example:47821", false)]
    [InlineData("127.0.0.1:47821.evil.example", false)]
    public void Host_MustBeTheBoundLoopbackAddressAndPort(string host, bool allowed)
    {
        Assert.Equal(allowed, RequestGate.IsHostAllowed(host, 47821));
    }

    [Fact]
    public void ValidRequest_Passes()
    {
        var gate = new RequestGate(47821, Token);
        Assert.Null(gate.Check(Request(("Host", "127.0.0.1:47821"), ("Authorization", "Bearer " + Token))));
        Assert.Null(gate.Check(Request(("Host", "127.0.0.1:47821"), ("Authorization", "bearer " + Token))));
    }

    [Fact]
    public void MissingHost_Is400_WrongHost_Is403()
    {
        var gate = new RequestGate(47821, Token);
        Assert.Equal(400, gate.Check(Request(("Authorization", "Bearer " + Token)))!.StatusCode);
        Assert.Equal(403, gate.Check(Request(("Host", "attacker.example"), ("Authorization", "Bearer " + Token)))!.StatusCode);
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("null")]
    [InlineData("http://127.0.0.1:47821")]
    public void AnyOrigin_IsRejected(string origin)
    {
        var gate = new RequestGate(47821, Token);
        var response = gate.Check(Request(("Host", "127.0.0.1:47821"), ("Origin", origin), ("Authorization", "Bearer " + Token)));
        Assert.Equal(403, response!.StatusCode);
    }

    [Fact]
    public void CrossSiteFetchMarker_IsRejected_ButNoneIsNot()
    {
        Assert.True(RequestGate.IsBrowserRequest(null, "cross-site"));
        Assert.True(RequestGate.IsBrowserRequest(null, "same-origin"));
        Assert.False(RequestGate.IsBrowserRequest(null, "none"));
        Assert.False(RequestGate.IsBrowserRequest(null, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer wrong-token")]
    [InlineData("Bearer 0123456789abcdefghijklmnopqrstuvwxyzABCDEF")]
    [InlineData("Token 0123456789abcdefghijklmnopqrstuvwxyzABCDEFG")]
    public void BadOrMissingToken_Is401(string? authorization)
    {
        var gate = new RequestGate(47821, Token);
        var headers = authorization is null
            ? new[] { ("Host", "127.0.0.1:47821") }
            : new[] { ("Host", "127.0.0.1:47821"), ("Authorization", authorization) };
        var response = gate.Check(Request(headers));
        Assert.Equal(401, response!.StatusCode);
        Assert.Equal("Bearer realm=\"windows-commander\"", response.Header("WWW-Authenticate"));
        Assert.DoesNotContain(Token, response.BodyText);
    }

    [Theory]
    [InlineData(null, "2025-06-18", true)]
    [InlineData("2025-06-18", "2025-06-18", true)]
    [InlineData("2025-03-26", "2025-06-18", true)]
    [InlineData("2099-01-01", "2099-01-01", true)]
    [InlineData("2099-01-01", "2025-06-18", false)]
    [InlineData("garbage", null, false)]
    public void ProtocolVersionHeader(string? header, string? negotiated, bool acceptable)
    {
        Assert.Equal(acceptable, ProtocolVersions.IsHeaderAcceptable(header, negotiated));
    }
}

public class HttpTransportServerTests
{
    private const string Token = "test-token-0123456789abcdefghijklmnopqrstuv";
    private const int Port = 47999;

    private static (HttpTransportServer Server, SessionStore Sessions) CreateServer(Action? onShutdown = null)
    {
        var sessions = new SessionStore();
        var server = new HttpTransportServer(null, Port, Token, new FakeMcpHandler(), sessions, () => new { mode = "http", pid = 1 }, onShutdown);
        return (server, sessions);
    }

    private static HttpRequestLite Post(string json, string? sessionId = null, params (string Name, string Value)[] extra)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Host"] = $"127.0.0.1:{Port}",
            ["Authorization"] = "Bearer " + Token,
            ["Content-Type"] = "application/json",
            ["Accept"] = "application/json, text/event-stream"
        };
        if (sessionId is not null)
        {
            headers[HttpTransportServer.SessionHeader] = sessionId;
        }

        foreach (var (name, value) in extra)
        {
            headers[name] = value;
        }

        return new HttpRequestLite("POST", "/mcp", "HTTP/1.1", headers, Encoding.UTF8.GetBytes(json));
    }

    private static HttpRequestLite Bare(string method, string path, string? sessionId = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Host"] = $"127.0.0.1:{Port}",
            ["Authorization"] = "Bearer " + Token
        };
        if (sessionId is not null)
        {
            headers[HttpTransportServer.SessionHeader] = sessionId;
        }

        return new HttpRequestLite(method, path, "HTTP/1.1", headers, []);
    }

    private const string InitializeJson = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"test-client"}}}""";

    private static async Task<string> InitializeAsync(HttpTransportServer server, params (string Name, string Value)[] extra)
    {
        var response = await server.HandleAsync(Post(InitializeJson, null, extra), CancellationToken.None);
        Assert.Equal(200, response.StatusCode);
        return response.Header(HttpTransportServer.SessionHeader)!;
    }

    [Fact]
    public async Task Initialize_IssuesASessionId()
    {
        var (server, sessions) = CreateServer();
        var response = await server.HandleAsync(Post(InitializeJson), CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("application/json", response.Header("Content-Type"));
        var id = response.Header(HttpTransportServer.SessionHeader);
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.True(sessions.TryGet(id, out var session));
        Assert.Equal("test-client", session.ClientName);
        Assert.Equal("http", session.Transport);
        Assert.False(session.Unattended);
    }

    [Fact]
    public async Task FailedInitialize_LeavesNoSession()
    {
        var sessions = new SessionStore();
        var server = new HttpTransportServer(null, Port, Token, new FailingInitializeHandler(), sessions, () => new { });
        var response = await server.HandleAsync(Post(InitializeJson), CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("bad params", response.BodyText);
        Assert.Null(response.Header(HttpTransportServer.SessionHeader));
        Assert.Equal(0, sessions.Count);
    }

    private sealed class FailingInitializeHandler : IMcpRequestHandler
    {
        public Task<JsonRpcResponse?> HandleAsync(JsonRpcRequest request, McpSession session, CancellationToken cancellationToken) =>
            Task.FromResult<JsonRpcResponse?>(JsonRpcResponse.Failure(request.Id, -32602, "bad params"));
    }

    [Fact]
    public async Task RequestWithoutSessionId_Is400()
    {
        var (server, _) = CreateServer();
        var response = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""), CancellationToken.None);

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("Mcp-Session-Id", response.BodyText);
        Assert.Contains("\"id\":2", response.BodyText);
    }

    [Fact]
    public async Task UnknownSessionId_Is404()
    {
        var (server, _) = CreateServer();
        var response = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":2,"method":"whoami"}""", "0123456789abcdef0123456789abcdef"), CancellationToken.None);

        Assert.Equal(404, response.StatusCode);
    }

    [Fact]
    public async Task Request_RunsInItsOwnSession()
    {
        var (server, _) = CreateServer();
        var first = await InitializeAsync(server);
        var second = await InitializeAsync(server, (HttpTransportServer.UnattendedHeader, "1"));

        var a = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":"a","method":"whoami"}""", first), CancellationToken.None);
        var b = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":"b","method":"whoami"}""", second), CancellationToken.None);

        using var aDoc = JsonDocument.Parse(a.BodyText);
        using var bDoc = JsonDocument.Parse(b.BodyText);
        Assert.Equal("a", aDoc.RootElement.GetProperty("id").GetString());
        Assert.Equal(first, aDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        Assert.False(aDoc.RootElement.GetProperty("result").GetProperty("unattended").GetBoolean());
        Assert.Equal(second, bDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        Assert.True(bDoc.RootElement.GetProperty("result").GetProperty("unattended").GetBoolean());
    }

    [Fact]
    public async Task UnattendedViaInitializeMeta_AndBridgeHeader_AreRecordedOnTheSession()
    {
        var (server, sessions) = CreateServer();
        var json = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"_meta":{"windows-commander/unattended":true},"clientInfo":{"name":"hermes"}}}""";
        var response = await server.HandleAsync(Post(json, null, (HttpTransportServer.BridgeHeader, "1")), CancellationToken.None);

        Assert.True(sessions.TryGet(response.Header(HttpTransportServer.SessionHeader), out var session));
        Assert.True(session.Unattended);
        Assert.Equal("bridge", session.Transport);
    }

    [Fact]
    public async Task UnattendedHeader_WithFalseyValue_StaysAttended()
    {
        var (server, sessions) = CreateServer();
        var id = await InitializeAsync(server, (HttpTransportServer.UnattendedHeader, "0"));

        Assert.True(sessions.TryGet(id, out var session));
        Assert.False(session.Unattended);
    }

    [Fact]
    public async Task Notification_And_ClientResponse_Get202()
    {
        var handler = new FakeMcpHandler();
        var sessions = new SessionStore();
        var server = new HttpTransportServer(null, Port, Token, handler, sessions, () => new { });
        var id = (await server.HandleAsync(Post(InitializeJson), CancellationToken.None)).Header(HttpTransportServer.SessionHeader)!;

        var notification = await server.HandleAsync(Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", id), CancellationToken.None);
        var clientResponse = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":9,"result":{}}""", id), CancellationToken.None);

        Assert.Equal(202, notification.StatusCode);
        Assert.Null(notification.Body);
        Assert.Equal(202, clientResponse.StatusCode);
        Assert.Contains("notifications/initialized", handler.Notifications);
    }

    [Fact]
    public async Task Delete_EndsTheSession()
    {
        var (server, sessions) = CreateServer();
        var id = await InitializeAsync(server);
        Assert.True(sessions.TryGet(id, out var session));

        var deleted = await server.HandleAsync(Bare("DELETE", "/mcp", id), CancellationToken.None);
        var again = await server.HandleAsync(Bare("DELETE", "/mcp", id), CancellationToken.None);
        var afterwards = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":3,"method":"whoami"}""", id), CancellationToken.None);

        Assert.Equal(204, deleted.StatusCode);
        Assert.True(session.Lifetime.IsCancellationRequested);
        Assert.Equal(404, again.StatusCode);
        Assert.Equal(404, afterwards.StatusCode);
        Assert.Equal(400, (await server.HandleAsync(Bare("DELETE", "/mcp"), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Get_Is405_BecauseThereIsNoSseStream()
    {
        var (server, _) = CreateServer();
        var response = await server.HandleAsync(Bare("GET", "/mcp"), CancellationToken.None);

        Assert.Equal(405, response.StatusCode);
        Assert.Equal("POST, DELETE", response.Header("Allow"));
    }

    [Fact]
    public async Task Batch_WrongContentType_AndBadJson_AreRejected()
    {
        var (server, _) = CreateServer();
        var id = await InitializeAsync(server);

        Assert.Equal(400, (await server.HandleAsync(Post("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""", id), CancellationToken.None)).StatusCode);
        Assert.Equal(400, (await server.HandleAsync(Post("{not json", id), CancellationToken.None)).StatusCode);
        Assert.Equal(415, (await server.HandleAsync(Post("{}", id, ("Content-Type", "text/plain")), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task UnsupportedProtocolVersionHeader_Is400()
    {
        var (server, _) = CreateServer();
        var id = await InitializeAsync(server);

        var bad = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":4,"method":"whoami"}""", id, (HttpTransportServer.ProtocolHeader, "1999-01-01")), CancellationToken.None);
        var good = await server.HandleAsync(Post("""{"jsonrpc":"2.0","id":5,"method":"whoami"}""", id, (HttpTransportServer.ProtocolHeader, "2025-06-18")), CancellationToken.None);

        Assert.Equal(400, bad.StatusCode);
        Assert.Equal(200, good.StatusCode);
    }

    [Fact]
    public async Task GateRunsBeforeRouting()
    {
        var (server, _) = CreateServer();
        var request = Post(InitializeJson, null, ("Authorization", "Bearer nope"));

        var response = await server.HandleAsync(request, CancellationToken.None);

        Assert.Equal(401, response.StatusCode);
        Assert.Null(response.Header(HttpTransportServer.SessionHeader));
    }

    [Fact]
    public async Task Health_And_Shutdown()
    {
        var shutdownRequested = false;
        var (server, _) = CreateServer(() => shutdownRequested = true);

        var health = await server.HandleAsync(Bare("GET", "/health"), CancellationToken.None);
        var shutdown = await server.HandleAsync(Bare("POST", "/shutdown"), CancellationToken.None);
        var unknown = await server.HandleAsync(Bare("GET", "/nope"), CancellationToken.None);

        Assert.Equal(200, health.StatusCode);
        Assert.Contains("\"pid\":1", health.BodyText);
        Assert.Equal(202, shutdown.StatusCode);
        // Deferred, so the 202 is written before the listener stops.
        for (var i = 0; i < 40 && !shutdownRequested; i++)
        {
            await Task.Delay(50);
        }

        Assert.True(shutdownRequested);
        Assert.Equal(404, unknown.StatusCode);
    }

    [Fact]
    public async Task OverTheWire_KeepAliveAndConcurrentRequests()
    {
        var listener = HttpTransportServer.Bind(0);
        var port = HttpTransportServer.BoundPort(listener);
        var sessions = new SessionStore();
        await using var server = new HttpTransportServer(listener, port, Token, new FakeMcpHandler(), sessions, () => new { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = server.RunAsync(cts.Token);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        var init = await client.PostAsync("/mcp", new StringContent(InitializeJson, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var sessionId = init.Headers.GetValues(HttpTransportServer.SessionHeader).Single();

        async Task<string> Call(string method, int id)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"}""", Encoding.UTF8, "application/json")
            };
            message.Headers.Add(HttpTransportServer.SessionHeader, sessionId);
            var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        // Three slow calls at once finish in about one delay, not three:
        // no head-of-line blocking between connections.
        var stopwatch = Stopwatch.StartNew();
        var results = await Task.WhenAll(Call("slow", 10), Call("slow", 11), Call("slow", 12));
        stopwatch.Stop();
        Assert.Contains("\"id\":10", results[0]);
        Assert.Contains("\"id\":11", results[1]);
        Assert.Contains("\"id\":12", results[2]);
        Assert.True(stopwatch.ElapsedMilliseconds < 1100, $"took {stopwatch.ElapsedMilliseconds} ms");

        // A chunked body is accepted too.
        using (var chunked = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
        {
            var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":20,"method":"whoami"}""")));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            chunked.Content = content;
            chunked.Headers.TransferEncodingChunked = true;
            chunked.Headers.Add(HttpTransportServer.SessionHeader, sessionId);
            var response = await client.SendAsync(chunked);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(sessionId, await response.Content.ReadAsStringAsync());
        }

        // A browser-style request is refused on the wire as well.
        using (var browser = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(InitializeJson, Encoding.UTF8, "application/json") })
        {
            browser.Headers.Add("Origin", "http://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(browser)).StatusCode);
        }

        cts.Cancel();
        await run;
    }
}

public class HttpWireReaderTests
{
    private static Task<HttpRequestLite?> Parse(string raw) =>
        new HttpWireReader(new MemoryStream(Encoding.Latin1.GetBytes(raw))).ReadRequestAsync(CancellationToken.None);

    [Fact]
    public async Task ParsesContentLengthBody_AndKeepsReadingTheNextRequest()
    {
        var raw = "POST /mcp?x=1 HTTP/1.1\r\nHost: 127.0.0.1:1\r\nContent-Length: 2\r\n\r\n{}"
                + "DELETE /mcp HTTP/1.1\r\nHost: 127.0.0.1:1\r\nConnection: close\r\n\r\n";
        var reader = new HttpWireReader(new MemoryStream(Encoding.Latin1.GetBytes(raw)));

        var first = await reader.ReadRequestAsync(CancellationToken.None);
        var second = await reader.ReadRequestAsync(CancellationToken.None);
        var end = await reader.ReadRequestAsync(CancellationToken.None);

        Assert.Equal("POST", first!.Method);
        Assert.Equal("/mcp", first.Path);
        Assert.Equal("{}", Encoding.UTF8.GetString(first.Body));
        Assert.True(first.KeepAlive);
        Assert.Equal("DELETE", second!.Method);
        Assert.False(second.KeepAlive);
        Assert.Null(end);
    }

    [Fact]
    public async Task ParsesChunkedBody()
    {
        var request = await Parse("POST /mcp HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n2;ext=1\r\nde\r\n0\r\n\r\n");
        Assert.Equal("abcde", Encoding.UTF8.GetString(request!.Body));
    }

    [Theory]
    [InlineData("POST /mcp HTTP/1.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n", 400)]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: 1, 2\r\n\r\nab", 400)]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: -1\r\n\r\n", 400)]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: 999999999\r\n\r\n", 413)]
    [InlineData("POST /mcp HTTP/1.1\r\nTransfer-Encoding: gzip\r\n\r\n", 501)]
    [InlineData("POST /mcp HTTP/1.1\r\nHost: a\r\n folded\r\n\r\n", 400)]
    [InlineData("POST /mcp HTTP/2.0\r\n\r\n", 505)]
    [InlineData("POST http://evil/mcp HTTP/1.1\r\n\r\n", 400)]
    [InlineData("GARBAGE\r\n\r\n", 400)]
    public async Task RejectsAmbiguousOrOversizedRequests(string raw, int status)
    {
        var exception = await Assert.ThrowsAsync<HttpWireException>(() => Parse(raw));
        Assert.Equal(status, exception.StatusCode);
    }
}

public class SessionStoreTests
{
    [Fact]
    public void FullStore_EvictsTheLeastRecentlyUsedSession()
    {
        var store = new SessionStore(capacity: 2);
        var a = store.Create("http", false);
        Thread.Sleep(5);
        var b = store.Create("http", false);
        Thread.Sleep(5);
        a.Touch();

        var c = store.Create("http", false);

        Assert.Equal(2, store.Count);
        Assert.True(store.TryGet(a.Id, out _));
        Assert.False(store.TryGet(b.Id, out _));
        Assert.True(b.Lifetime.IsCancellationRequested);
        Assert.True(store.TryGet(c.Id, out _));
    }

    [Fact]
    public void TryGet_Null_IsFalse()
    {
        Assert.False(new SessionStore().TryGet(null, out _));
    }
}

public class DiscoveryFileTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "wc-discovery-test-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(directory, "http.json");

    private static DiscoveryRecord Record(int pid = 1234, bool running = true, string? instanceId = null) => new()
    {
        Url = "http://127.0.0.1:47999/mcp",
        Port = 47999,
        Pid = pid,
        Token = DiscoveryFile.NewToken(),
        Version = "0.1.1",
        StartedAt = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero),
        InstanceId = instanceId ?? Guid.NewGuid().ToString("N"),
        Running = running
    };

    [Fact]
    public void WriteThenRead_RoundTrips()
    {
        var record = Record();
        DiscoveryFile.Write(FilePath, record);

        Assert.Equal(record, DiscoveryFile.Read(FilePath));
    }

    [Fact]
    public void Write_GrantsTheCurrentUserOnly()
    {
        DiscoveryFile.Write(FilePath, Record());

        var security = new FileInfo(FilePath).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.True(security.AreAccessRulesProtected);
        var rule = Assert.Single(rules);
        Assert.Equal(WindowsIdentity.GetCurrent().User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    }

    [Fact]
    public void Read_MissingOrCorruptFile_IsNull()
    {
        Assert.Null(DiscoveryFile.Read(FilePath));
        Directory.CreateDirectory(directory);
        File.WriteAllText(FilePath, "{ not json");
        Assert.Null(DiscoveryFile.Read(FilePath));
    }

    [Fact]
    public void MarkStopped_KeepsTheToken_AndOnlyTouchesItsOwnRecord()
    {
        var record = Record(instanceId: "mine");
        DiscoveryFile.Write(FilePath, record);

        Assert.False(DiscoveryFile.MarkStopped(FilePath, "someone-else"));
        Assert.True(DiscoveryFile.Read(FilePath)!.Running);

        Assert.True(DiscoveryFile.MarkStopped(FilePath, "mine"));
        var stopped = DiscoveryFile.Read(FilePath)!;
        Assert.False(stopped.Running);
        Assert.Equal(0, stopped.Pid);
        Assert.Equal(record.Token, stopped.Token);
        Assert.NotNull(stopped.StoppedAt);
    }

    [Fact]
    public void IsLive_ChecksRunningFlag_PidAndPidReuse()
    {
        var record = Record(pid: 4242);
        var before = record.StartedAt.AddSeconds(-1);
        var after = record.StartedAt.AddMinutes(5);

        Assert.True(DiscoveryFile.IsLive(record, _ => before));
        Assert.False(DiscoveryFile.IsLive(record, _ => null));                       // pid is gone
        Assert.False(DiscoveryFile.IsLive(record, _ => after));                      // pid reused by a newer process
        Assert.False(DiscoveryFile.IsLive(record with { Running = false }, _ => before));
        Assert.False(DiscoveryFile.IsLive(record with { Pid = 0 }, _ => before));
        Assert.False(DiscoveryFile.IsLive(record with { Token = "short" }, _ => before));
    }

    [Fact]
    public void GetProcessStartTime_OfThisProcess_IsKnown_OfADeadPid_IsNull()
    {
        Assert.NotNull(DiscoveryFile.GetProcessStartTime(Environment.ProcessId));
        Assert.Null(DiscoveryFile.GetProcessStartTime(int.MaxValue - 7));
    }

    [Fact]
    public void Tokens_AreLongRandomAndUrlSafe()
    {
        var a = DiscoveryFile.NewToken();
        var b = DiscoveryFile.NewToken();

        Assert.NotEqual(a, b);
        Assert.Equal(43, a.Length);
        Assert.True(DiscoveryFile.IsUsableToken(a));
        Assert.False(DiscoveryFile.IsUsableToken("has spaces in it and is long enough....."));
        Assert.False(DiscoveryFile.IsUsableToken(null));
    }

    [Fact]
    public void ResolvePath_HonoursTheOverride()
    {
        Assert.Equal(Path.GetFullPath(FilePath), DiscoveryFile.ResolvePath(name => name == DiscoveryFile.PathVariable ? FilePath : null));
        Assert.EndsWith(Path.Combine("WindowsCommander", "http.json"), DiscoveryFile.ResolvePath(_ => null));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class CommandLineTests
{
    [Fact]
    public void NoArguments_IsStdio()
    {
        var options = CommandLineOptions.Parse([], _ => null);
        Assert.Equal(LaunchMode.Stdio, options.Mode);
        Assert.Null(options.Error);
    }

    [Fact]
    public void Http_WithPort_AndRotateToken()
    {
        var options = CommandLineOptions.Parse(["--http", "--port", "47900", "--rotate-token"], _ => null);
        Assert.Equal(new CommandLineOptions(LaunchMode.Http, 47900, true, null), options);
    }

    [Fact]
    public void Http_DefaultPort_ComesFromTheEnvironment_ThenTheConstant()
    {
        Assert.Equal(47901, CommandLineOptions.Parse(["--http"], n => n == CommandLineOptions.PortVariable ? "47901" : null).Port);
        Assert.Equal(CommandLineOptions.DefaultPort, CommandLineOptions.Parse(["--http"], _ => null).Port);
    }

    [Fact]
    public void PortEnvironmentVariable_DoesNotBreakStdioMode()
    {
        Assert.Equal(LaunchMode.Stdio, CommandLineOptions.Parse([], n => n == CommandLineOptions.PortVariable ? "47901" : null).Mode);
    }

    [Theory]
    [InlineData("--port", "47900")]
    [InlineData("--http", "--port")]
    [InlineData("--http", "--port", "70000")]
    [InlineData("--bogus")]
    public void BadArguments_AreReported(params string[] args)
    {
        var options = CommandLineOptions.Parse(args, _ => null);
        Assert.Equal(LaunchMode.Help, options.Mode);
        Assert.NotNull(options.Error);
    }
}

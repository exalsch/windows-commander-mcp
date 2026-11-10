using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// The MCP Streamable HTTP transport on one loopback endpoint, <c>/mcp</c>:
/// POST carries one JSON-RPC message and gets an <c>application/json</c>
/// reply (202 for notifications and responses), <c>Mcp-Session-Id</c> is
/// issued at initialize and required afterwards, DELETE ends a session, GET
/// is 405 (the server never pushes messages, so there is no SSE stream).
/// Long polls such as wait_for_context_change are simply slow replies.
/// Every request first passes the <see cref="RequestGate"/> (Host, Origin,
/// bearer token).
/// </summary>
public sealed class HttpTransportServer : IAsyncDisposable
{
    public const string SessionHeader = "Mcp-Session-Id";
    public const string ProtocolHeader = "MCP-Protocol-Version";

    /// <summary>Sent with initialize: <c>1</c> asks to bypass the confirmation dialog for this session only.</summary>
    public const string UnattendedHeader = "Windows-Commander-Unattended";

    /// <summary>Sent with initialize by a stdio bridge, so the session reports transport <c>bridge</c>.</summary>
    public const string BridgeHeader = "Windows-Commander-Bridge";

    /// <summary><c>initialize.params._meta</c> key with the same meaning as <see cref="UnattendedHeader"/>.</summary>
    public const string UnattendedMetaKey = "windows-commander/unattended";

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    private readonly TcpListener? listener;
    private readonly IMcpRequestHandler handler;
    private readonly SessionStore sessions;
    private readonly RequestGate gate;
    private readonly Func<object> describeInstance;
    private readonly Action? onShutdownRequested;
    private readonly CancellationTokenSource stopping = new();

    /// <param name="listener">A listener from <see cref="Bind"/>, or null to use <see cref="HandleAsync"/> only (tests).</param>
    public HttpTransportServer(
        TcpListener? listener,
        int port,
        string token,
        IMcpRequestHandler handler,
        SessionStore sessions,
        Func<object> describeInstance,
        Action? onShutdownRequested = null)
    {
        this.listener = listener;
        Port = port;
        this.handler = handler;
        this.sessions = sessions;
        this.describeInstance = describeInstance;
        this.onShutdownRequested = onShutdownRequested;
        gate = new RequestGate(port, token);
    }

    public int Port { get; }

    public string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>
    /// Binds 127.0.0.1 only (never 0.0.0.0, never ::), with exclusive address
    /// use so no other process can bind the same port beside us. Port 0 picks
    /// a free port. Throws <see cref="SocketException"/> when the port is taken.
    /// </summary>
    public static TcpListener Bind(int port)
    {
        var tcp = new TcpListener(IPAddress.Loopback, port);
        tcp.Server.ExclusiveAddressUse = true;
        tcp.Start(backlog: 64);
        return tcp;
    }

    public static int BoundPort(TcpListener tcp) => ((IPEndPoint)tcp.LocalEndpoint).Port;

    /// <summary>Accepts connections until <paramref name="cancellationToken"/> or <see cref="DisposeAsync"/>.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (listener is null)
        {
            throw new InvalidOperationException("This server has no listener.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var token = linked.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = Task.Run(() => ServeConnectionAsync(client, token), CancellationToken.None);
        }
    }

    private async Task ServeConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            // We only bind 127.0.0.1, so this is belt and braces.
            if (client.Client.RemoteEndPoint is not IPEndPoint { Address: var remote } || !IPAddress.IsLoopback(remote))
            {
                return;
            }

            client.NoDelay = true;
            var stream = client.GetStream();
            var reader = new HttpWireReader(stream);

            while (!cancellationToken.IsCancellationRequested)
            {
                HttpRequestLite? request;
                using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    readTimeout.CancelAfter(IdleTimeout);
                    try
                    {
                        request = await reader.ReadRequestAsync(readTimeout.Token).ConfigureAwait(false);
                    }
                    catch (HttpWireException exception)
                    {
                        await TryWriteAsync(stream, HttpResponseLite.Text(exception.StatusCode, exception.Message), keepAlive: false, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        return;
                    }
                }

                if (request is null)
                {
                    return;
                }

                HttpResponseLite response;
                try
                {
                    response = await HandleAsync(request, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"windows-commander: http {request.Method} {request.Path} failed: {exception.Message}");
                    response = HttpResponseLite.Text(500, "Internal server error.");
                }

                // Write even while shutting down: the call already ran.
                var keepAlive = request.KeepAlive && !cancellationToken.IsCancellationRequested;
                if (!await TryWriteAsync(stream, response, keepAlive, CancellationToken.None).ConfigureAwait(false) || !keepAlive)
                {
                    return;
                }
            }
        }
    }

    private static async Task<bool> TryWriteAsync(Stream stream, HttpResponseLite response, bool keepAlive, CancellationToken cancellationToken)
    {
        try
        {
            await HttpWireWriter.WriteAsync(stream, response, keepAlive, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away; nobody is left to read the response.
            return false;
        }
    }

    /// <summary>Routes one parsed request. Public for tests: no socket needed.</summary>
    public async Task<HttpResponseLite> HandleAsync(HttpRequestLite request, CancellationToken cancellationToken)
    {
        var rejection = gate.Check(request);
        if (rejection is not null)
        {
            // Log the refusal, never a header value (the token must not leak).
            Console.Error.WriteLine($"windows-commander: http refused {request.Method} {request.Path}: {rejection.StatusCode}");
            return rejection;
        }

        return request.Path switch
        {
            "/mcp" => request.Method switch
            {
                "POST" => await HandlePostAsync(request, cancellationToken).ConfigureAwait(false),
                "DELETE" => HandleDelete(request),
                _ => HttpResponseLite.Text(405, "Use POST for messages and DELETE to end a session. This server opens no SSE stream.",
                    new KeyValuePair<string, string>("Allow", "POST, DELETE"))
            },
            "/health" => request.Method == "GET"
                ? HttpResponseLite.Json(200, JsonSerializer.Serialize(describeInstance(), JsonOptions.Default))
                : HttpResponseLite.Text(405, "Use GET.", new KeyValuePair<string, string>("Allow", "GET")),
            "/shutdown" => request.Method == "POST"
                ? RequestShutdown()
                : HttpResponseLite.Text(405, "Use POST.", new KeyValuePair<string, string>("Allow", "POST")),
            _ => HttpResponseLite.Text(404, "Not found. The MCP endpoint is /mcp.")
        };
    }

    private HttpResponseLite RequestShutdown()
    {
        Console.Error.WriteLine("windows-commander: shutdown requested over http.");
        if (onShutdownRequested is { } shutdown)
        {
            // Let the 202 reach the caller before the listener stops.
            _ = Task.Delay(200).ContinueWith(_ => shutdown(), TaskScheduler.Default);
        }

        return HttpResponseLite.Empty(202);
    }

    private HttpResponseLite HandleDelete(HttpRequestLite request)
    {
        var id = request.Header(SessionHeader);
        if (id is null)
        {
            return HttpResponseLite.Text(400, $"Missing {SessionHeader} header.");
        }

        return sessions.Remove(id)
            ? HttpResponseLite.Empty(204)
            : HttpResponseLite.Text(404, "Session not found.");
    }

    private async Task<HttpResponseLite> HandlePostAsync(HttpRequestLite request, CancellationToken cancellationToken)
    {
        var contentType = request.Header("Content-Type");
        if (contentType is null || !contentType.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return HttpResponseLite.Text(415, "Content-Type must be application/json.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(request.Body);
        }
        catch (JsonException exception)
        {
            return RpcError(400, null, -32700, $"Parse error: {exception.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return RpcError(400, null, -32600, "Batch requests are not supported; send one JSON-RPC message per POST.");
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return RpcError(400, null, -32600, "Invalid Request: expected a JSON-RPC object.");
            }

            var hasMethod = root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String;
            JsonElement? id = root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null
                ? idElement.Clone()
                : null;

            if (hasMethod && id is not null && methodElement.GetString() == "initialize")
            {
                return await InitializeAsync(request, root, cancellationToken).ConfigureAwait(false);
            }

            var sessionId = request.Header(SessionHeader);
            if (sessionId is null)
            {
                return RpcError(400, id, -32600, $"Missing {SessionHeader} header: send initialize first.");
            }

            if (!sessions.TryGet(sessionId, out var session))
            {
                // The client must start a new session with a fresh initialize.
                return RpcError(404, id, -32001, "Session not found: it ended or the server restarted. Send initialize again.");
            }

            session.Touch();
            var protocolVersion = request.Header(ProtocolHeader);
            if (!ProtocolVersions.IsHeaderAcceptable(protocolVersion, session.ProtocolVersion))
            {
                return RpcError(400, id, -32600, $"Unsupported {ProtocolHeader}: {protocolVersion}.");
            }

            // A response or a notification from the client: accepted, no reply.
            if (!hasMethod || id is null)
            {
                if (hasMethod)
                {
                    var notification = root.Deserialize<JsonRpcRequest>(JsonOptions.Default)!;
                    await handler.HandleAsync(notification, session, session.Lifetime.Token).ConfigureAwait(false);
                }

                return HttpResponseLite.Empty(202);
            }

            var rpcRequest = root.Deserialize<JsonRpcRequest>(JsonOptions.Default)!;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token, cancellationToken);
            var response = await handler.HandleAsync(rpcRequest, session, linked.Token).ConfigureAwait(false)
                ?? JsonRpcResponse.Failure(id, -32603, "No response.");
            return HttpResponseLite.Json(200, JsonSerializer.Serialize(response, JsonOptions.Default));
        }
    }

    private async Task<HttpResponseLite> InitializeAsync(HttpRequestLite request, JsonElement root, CancellationToken cancellationToken)
    {
        var rpcRequest = root.Deserialize<JsonRpcRequest>(JsonOptions.Default)!;
        var unattended = StdioServer.IsTruthy(request.Header(UnattendedHeader)) || MetaFlag(rpcRequest.Params, UnattendedMetaKey);
        var transport = StdioServer.IsTruthy(request.Header(BridgeHeader)) ? "bridge" : "http";
        var session = sessions.Create(transport, unattended);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token, cancellationToken);
        var response = await handler.HandleAsync(rpcRequest, session, linked.Token).ConfigureAwait(false)
            ?? JsonRpcResponse.Failure(rpcRequest.Id, -32603, "No response.");
        var json = JsonSerializer.Serialize(response, JsonOptions.Default);

        if (response.Error is not null)
        {
            sessions.Remove(session.Id);
            return HttpResponseLite.Json(200, json);
        }

        Console.Error.WriteLine($"windows-commander: session {session.Id[..8]} started ({transport}, client '{session.ClientName ?? "?"}', {(unattended ? "unattended" : "attended")}).");
        return HttpResponseLite.Json(200, json, new KeyValuePair<string, string>(SessionHeader, session.Id));
    }

    private static bool MetaFlag(JsonElement? requestParams, string key)
    {
        var meta = McpRequestHandler.GetProperty(requestParams, "_meta");
        var flag = McpRequestHandler.GetProperty(meta, key);
        return flag is { ValueKind: JsonValueKind.True }
            || (flag is { ValueKind: JsonValueKind.String } && StdioServer.IsTruthy(flag.Value.GetString()));
    }

    private static HttpResponseLite RpcError(int status, JsonElement? id, int code, string message)
    {
        return HttpResponseLite.Json(status, JsonSerializer.Serialize(JsonRpcResponse.Failure(id, code, message), JsonOptions.Default));
    }

    public ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener?.Stop();
        sessions.Clear();
        return ValueTask.CompletedTask;
    }
}

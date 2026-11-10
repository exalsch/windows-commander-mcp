using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using WindowsCommander.McpServer.Http;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer.Bridge;

/// <summary>
/// Forwards a stdio MCP client to the shared HTTP instance, so a client that
/// starts the exe in stdio mode shares that instance without a config change.
/// Every line is posted on its own task: a long poll never blocks other
/// calls, and responses go back as they complete, ids untouched (the bodies
/// pass through as they are). The bridge runs no desktop services itself.
///
/// The client's own initialize opens the HTTP session, with this process's
/// unattended setting as a session property. If the instance restarts (404 for
/// the session, or connection refused), the bridge finds the new instance,
/// replays the initialize and retries the message once.
/// </summary>
public sealed class StdioHttpBridge
{
    private readonly Func<CancellationToken, Task<IBridgeTransport?>> reconnect;
    private readonly bool unattended;
    private readonly Func<string, Task> writeLine;
    private readonly SemaphoreSlim reconnectGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Task> inFlight = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly object stateGate = new();

    private IBridgeTransport transport;
    private string? sessionId;
    private string? protocolVersion;
    private string? initializeJson;
    private TaskCompletionSource<bool>? initialized;
    private int generation;
    private long counter;

    /// <param name="transport">The connection to the shared instance.</param>
    /// <param name="reconnect">Finds the shared instance again after it restarted; null when there is none.</param>
    /// <param name="unattended">This client's WINDOWS_COMMANDER_UNATTENDED, sent as a session property.</param>
    /// <param name="writeLine">Writes one line to the client (stdout); must be safe to call concurrently.</param>
    public StdioHttpBridge(
        IBridgeTransport transport,
        Func<CancellationToken, Task<IBridgeTransport?>> reconnect,
        bool unattended,
        Func<string, Task> writeLine)
    {
        this.transport = transport;
        this.reconnect = reconnect;
        this.unattended = unattended;
        this.writeLine = writeLine;
    }

    /// <summary>The current HTTP session id (null before initialize).</summary>
    public string? SessionId
    {
        get
        {
            lock (stateGate)
            {
                return sessionId;
            }
        }
    }

    /// <summary>
    /// Takes one line from the client. Call in read order: the line is parsed
    /// here, synchronously, so an initialize is known before anything that
    /// follows it is forwarded.
    /// </summary>
    public void Accept(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException exception)
        {
            Track(WriteErrorAsync(null, -32700, $"Parse error: {exception.Message}"));
            return;
        }

        if (node is not JsonObject message)
        {
            Track(WriteErrorAsync(null, -32600, "Batch requests are not supported; send one JSON-RPC message per line."));
            return;
        }

        var method = message["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var name) ? name : null;
        var id = message["id"];
        var isRequest = method is not null && id is not null;

        if (method == "initialize" && isRequest)
        {
            TaskCompletionSource<bool> ready;
            lock (stateGate)
            {
                initializeJson = line;
                ready = initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            Track(InitializeAsync(line, id!, ready));
            return;
        }

        Track(ForwardAsync(line, id, isRequest));
    }

    /// <summary>Waits for running calls (up to <paramref name="grace"/>), then ends the HTTP session.</summary>
    public async Task CompleteAsync(TimeSpan grace)
    {
        await Task.WhenAny(Task.WhenAll(inFlight.Values), Task.Delay(grace)).ConfigureAwait(false);
        stopping.Cancel();

        var id = SessionId;
        if (id is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await transport.DeleteSessionAsync(id, timeout.Token).ConfigureAwait(false);
        }
    }

    private void Track(Task task)
    {
        var key = Interlocked.Increment(ref counter);
        inFlight[key] = task;
        _ = task.ContinueWith(_ => inFlight.TryRemove(key, out Task? _), TaskScheduler.Default);
    }

    private async Task InitializeAsync(string json, JsonNode id, TaskCompletionSource<bool> ready)
    {
        try
        {
            var current = transport;
            var reply = await PostInitializeAsync(current, json).ConfigureAwait(false);
            if (reply.StatusCode == 200 && reply.SessionId is not null && reply.Body is not null)
            {
                var body = JsonNode.Parse(reply.Body);
                lock (stateGate)
                {
                    sessionId = reply.SessionId;
                    protocolVersion = body?["result"]?["protocolVersion"]?.GetValue<string>();
                }

                ready.TrySetResult(true);
                await writeLine(DescribeAsBridge(body, current).ToJsonString()).ConfigureAwait(false);
                return;
            }

            ready.TrySetResult(false);
            await WriteReplyOrErrorAsync(reply, id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BridgeTransportException or JsonException or InvalidOperationException)
        {
            ready.TrySetResult(false);
            await WriteErrorAsync(id, -32603, $"The shared windows-commander instance is unreachable: {exception.Message}").ConfigureAwait(false);
        }
    }

    private async Task ForwardAsync(string json, JsonNode? id, bool isRequest)
    {
        TaskCompletionSource<bool>? ready;
        lock (stateGate)
        {
            ready = initialized;
        }

        if (ready is null)
        {
            if (isRequest)
            {
                await WriteErrorAsync(id, -32002, "Server not initialized: send initialize first.").ConfigureAwait(false);
            }

            return;
        }

        if (!await ready.Task.ConfigureAwait(false))
        {
            if (isRequest)
            {
                await WriteErrorAsync(id, -32603, "initialize with the shared instance failed.").ConfigureAwait(false);
            }

            return;
        }

        BridgeReply? reply = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            IBridgeTransport current;
            int observed;
            Dictionary<string, string> headers;
            lock (stateGate)
            {
                current = transport;
                observed = generation;
                headers = SessionHeaders();
            }

            try
            {
                reply = await current.PostAsync(json, headers, stopping.Token).ConfigureAwait(false);
            }
            catch (BridgeTransportException exception) when (!exception.Delivered && attempt == 0)
            {
                if (await ReconnectAsync(observed).ConfigureAwait(false))
                {
                    continue;
                }

                await FailAsync(exception.Message).ConfigureAwait(false);
                return;
            }
            catch (BridgeTransportException exception)
            {
                await FailAsync(exception.Message).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // 404: the session is gone (the instance restarted). Never ran.
            if (reply.StatusCode == 404 && attempt == 0 && await ReconnectAsync(observed).ConfigureAwait(false))
            {
                continue;
            }

            break;
        }

        if (reply is null || reply.StatusCode == 202 || !isRequest)
        {
            return;
        }

        await WriteReplyOrErrorAsync(reply, id).ConfigureAwait(false);

        Task FailAsync(string reason) => isRequest
            ? WriteErrorAsync(id, -32603, $"The shared windows-commander instance is unreachable: {reason}")
            : Task.CompletedTask;
    }

    private async Task<bool> ReconnectAsync(int observedGeneration)
    {
        await reconnectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (stateGate)
            {
                if (generation != observedGeneration)
                {
                    return true;  // another call already reconnected
                }
            }

            string? replay;
            lock (stateGate)
            {
                replay = initializeJson;
            }

            if (replay is null)
            {
                return false;
            }

            var fresh = await reconnect(stopping.Token).ConfigureAwait(false);
            if (fresh is null)
            {
                return false;
            }

            BridgeReply reply;
            try
            {
                reply = await PostInitializeAsync(fresh, replay).ConfigureAwait(false);
            }
            catch (BridgeTransportException)
            {
                fresh.Dispose();
                return false;
            }

            if (reply.StatusCode != 200 || reply.SessionId is null)
            {
                fresh.Dispose();
                return false;
            }

            IBridgeTransport old;
            Dictionary<string, string> headers;
            lock (stateGate)
            {
                old = transport;
                transport = fresh;
                sessionId = reply.SessionId;
                generation++;
                headers = SessionHeaders();
            }

            old.Dispose();
            try
            {
                await fresh.PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", headers, stopping.Token).ConfigureAwait(false);
            }
            catch (BridgeTransportException)
            {
            }

            Console.Error.WriteLine($"windows-commander: bridge reconnected to the shared instance at {fresh.Url}.");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            reconnectGate.Release();
        }
    }

    private Task<BridgeReply> PostInitializeAsync(IBridgeTransport target, string json)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [HttpTransportServer.UnattendedHeader] = unattended ? "1" : "0",
            [HttpTransportServer.BridgeHeader] = "1"
        };
        return target.PostAsync(json, headers, stopping.Token);
    }

    // Caller holds stateGate.
    private Dictionary<string, string> SessionHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sessionId is not null)
        {
            headers[HttpTransportServer.SessionHeader] = sessionId;
        }

        if (protocolVersion is not null)
        {
            headers[HttpTransportServer.ProtocolHeader] = protocolVersion;
        }

        return headers;
    }

    // The client sees mode "bridge"; the instance's own mode moves to instanceMode.
    private static JsonNode DescribeAsBridge(JsonNode? body, IBridgeTransport through)
    {
        body ??= new JsonObject();
        if (body["result"]?["_meta"]?["windows-commander"] is JsonObject meta)
        {
            meta["instanceMode"] = meta["mode"]?.DeepClone();
            meta["mode"] = ServerRuntime.ModeBridge;
            meta["bridgePid"] = Environment.ProcessId;
            meta["sharedUrl"] = through.Url;
        }

        return body;
    }

    private async Task WriteReplyOrErrorAsync(BridgeReply reply, JsonNode? id)
    {
        // The instance answers protocol errors (400, 404) with a JSON-RPC
        // error body; pass any JSON-RPC response through as it is.
        if (reply.Body is not null)
        {
            try
            {
                if (JsonNode.Parse(reply.Body) is JsonObject response && (response.ContainsKey("result") || response.ContainsKey("error")))
                {
                    response["id"] = id?.DeepClone();
                    await writeLine(response.ToJsonString()).ConfigureAwait(false);
                    return;
                }
            }
            catch (JsonException)
            {
            }
        }

        await WriteErrorAsync(id, -32603, $"The shared windows-commander instance answered HTTP {reply.StatusCode}: {reply.Body?.Trim()}").ConfigureAwait(false);
    }

    private Task WriteErrorAsync(JsonNode? id, int code, string message)
    {
        var error = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return writeLine(error.ToJsonString());
    }
}

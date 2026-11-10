using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using WindowsCommander.Core.Activity;
using WindowsCommander.McpServer.Mcp;
using WindowsCommander.Safety.Audit;
using WindowsCommander.Safety.Policy;
using WindowsCommander.Windows.Services;
using WindowsCommander.McpServer;

// High-risk tools are gated behind a local confirmation dialog by default.
// Setting WINDOWS_COMMANDER_UNATTENDED=1 disables the gate for automated
// harness/CI runs that cannot answer a dialog.
var requireConfirmation = !IsUnattended();

// Per-monitor DPI awareness before any window or screen API is touched, so
// every coordinate the server reports or accepts is a physical pixel on every
// monitor, whatever its scaling.
DpiAwareness.EnablePerMonitorV2();

var windowService = new WindowService();
var visionService = new VisionService();
var uiAutomationService = new UiAutomationService();

// The activity timeline starts with the server: it hooks foreground, focus and
// title events on its own thread. WINDOWS_COMMANDER_ACTIVITY=0 turns it off.
// Diagnostics go to stderr; stdout carries only JSON-RPC.
var activityOptions = ActivityOptions.FromEnvironment(Environment.GetEnvironmentVariable);
foreach (var problem in activityOptions.Problems)
{
    Console.Error.WriteLine($"windows-commander: {problem}");
}

var activityTracker = new ActivityTracker(activityOptions);
activityTracker.Start();

var dispatcher = new ToolDispatcher(
    new ProcessService(),
    windowService,
    new ScreenService(),
    new SystemInfoService(),
    new ExecutionService(),
    new EnvironmentService(),
    new ClipboardService(),
    new FileSystemService(),
    new ShellService(),
    new WindowsServiceDiscoveryService(),
    new RegistryService(),
    new ApplicationService(),
    new InputService(),
    visionService,
    uiAutomationService,
    new ControlIndicatorService(),
    new AnnotationOverlayService(uiAutomationService, visionService, windowService),
    activityTracker,
    new PointerContextService(uiAutomationService, visionService, activityOptions.BlockList),
    new InMemoryAuditLog(),
    new RiskPolicyService(),
    requireConfirmation);

// The MCP stdio transport is strictly UTF-8. Bind explicit UTF-8 (no BOM)
// streams so non-ASCII characters survive regardless of the host code page;
// the default Console streams decode with the OEM code page and corrupt them.
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
await using var output = new StreamWriter(Console.OpenStandardOutput(), utf8)
{
    AutoFlush = false,
    NewLine = "\n"
};

// Requests are read without waiting for earlier tool calls to finish, so a
// long poll (wait_for_context_change, ask_user) never blocks the connection.
// Each tools/call runs on its own task and writes its response, tagged with
// its request id, when done; responses may therefore arrive out of order.
// ToolCallScheduler keeps desktop-driving tools strictly one at a time, in
// arrival order. A write lock keeps each response line whole.
var scheduler = new ToolCallScheduler();
var writeLock = new SemaphoreSlim(1, 1);
var inFlight = new ConcurrentDictionary<long, Task>();
var shutdown = new CancellationTokenSource();
long callCounter = 0;

Func<JsonRpcResponse, Task> writeResponse = async response =>
{
    await writeLock.WaitAsync();
    try
    {
        await output.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions.Default));
        await output.FlushAsync();
    }
    catch (IOException)
    {
        // The client went away; nobody is left to read the response.
    }
    finally
    {
        writeLock.Release();
    }
};

while (await input.ReadLineAsync() is { } line)
{
    if (string.IsNullOrWhiteSpace(line))
    {
        continue;
    }

    JsonRpcRequest? request = null;
    JsonRpcResponse response;

    try
    {
        request = JsonSerializer.Deserialize<JsonRpcRequest>(line, JsonOptions.Default)
            ?? throw new InvalidOperationException("Request body is empty.");

        // JSON-RPC notifications omit "id" (e.g. "notifications/initialized").
        // They require no action here and the server must never send a reply.
        if (request.Id is null)
        {
            continue;
        }

        if (request.Method == "tools/call")
        {
            var id = request.Id;
            var name = GetRequiredString(request.Params, "name");
            var arguments = GetProperty(request.Params, "arguments");
            var key = Interlocked.Increment(ref callCounter);
            inFlight[key] = Task.Run(async () =>
            {
                JsonRpcResponse callResponse;
                try
                {
                    callResponse = JsonRpcResponse.Success(id, await scheduler.RunAsync(
                        name,
                        () => dispatcher.CallToolAsync(name, arguments, shutdown.Token)));
                }
                catch (Exception exception)
                {
                    callResponse = JsonRpcResponse.Failure(id, ErrorCodeFor(exception), exception.Message);
                }

                await writeResponse(callResponse);
                inFlight.TryRemove(key, out _);
            });
            continue;
        }

        response = request.Method switch
        {
            "initialize" => JsonRpcResponse.Success(request.Id, new
            {
                protocolVersion = NegotiateProtocolVersion(request.Params),
                capabilities = new
                {
                    tools = new { }
                },
                serverInfo = new
                {
                    name = ServerInfo.Name,
                    version = ServerInfo.Version
                }
            }),
            "tools/list" => JsonRpcResponse.Success(request.Id, dispatcher.ListTools()),
            _ => JsonRpcResponse.Failure(request.Id, -32601, $"Method not found: {request.Method}")
        };
    }
    catch (JsonException exception)
    {
        response = JsonRpcResponse.Failure(request?.Id, -32700, exception.Message);
    }
    catch (Exception exception)
    {
        // A single failing request must not crash the server and drop the
        // connection.
        response = JsonRpcResponse.Failure(request?.Id, ErrorCodeFor(exception), exception.Message);
    }

    await writeResponse(response);
}

// stdin closed: the client is gone. End long polls, give running calls a
// moment to finish, then stop the background tracker.
shutdown.Cancel();
await Task.WhenAny(Task.WhenAll(inFlight.Values), Task.Delay(TimeSpan.FromSeconds(2)));
activityTracker.Dispose();

// Invalid arguments map to -32602, anything else to -32603.
static int ErrorCodeFor(Exception exception)
{
    return exception is ArgumentException or InvalidOperationException ? -32602 : -32603;
}


static bool IsUnattended()
{
    var value = Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_UNATTENDED");
    return value is "1" or "true" or "TRUE" or "True" or "yes";
}

static string NegotiateProtocolVersion(JsonElement? requestParams)
{
    // Echo the client's requested protocol version so the handshake always
    // agrees; fall back to the baseline version for clients that omit it.
    const string baseline = "2024-11-05";
    var requested = GetProperty(requestParams, "protocolVersion");

    return requested is { ValueKind: JsonValueKind.String }
        ? requested.Value.GetString() ?? baseline
        : baseline;
}

static string GetRequiredString(JsonElement? element, string propertyName)
{
    var property = GetProperty(element, propertyName);

    return property is not null && property.Value.ValueKind == JsonValueKind.String
        ? property.Value.GetString() ?? string.Empty
        : throw new ArgumentException($"Missing or invalid string property: {propertyName}");
}

static JsonElement? GetProperty(JsonElement? element, string propertyName)
{
    return element is not null
        && element.Value.ValueKind == JsonValueKind.Object
        && element.Value.TryGetProperty(propertyName, out var property)
            ? property
            : null;
}

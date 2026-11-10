using System.Text.Json;

namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// Answers one JSON-RPC message for one session. Transports (stdio, HTTP)
/// only move bytes; every MCP method is handled here, so all of them behave
/// the same way.
/// </summary>
public interface IMcpRequestHandler
{
    /// <summary>
    /// Returns the response, or null for a notification (no <c>id</c>),
    /// which must never get a reply.
    /// </summary>
    Task<JsonRpcResponse?> HandleAsync(JsonRpcRequest request, McpSession session, CancellationToken cancellationToken);
}

public sealed class McpRequestHandler : IMcpRequestHandler
{
    // The version answered when a client does not say which one it wants.
    public const string BaselineProtocolVersion = "2024-11-05";

    private readonly ToolDispatcher dispatcher;
    private readonly ToolCallScheduler scheduler;
    private readonly ServerRuntime runtime;

    public McpRequestHandler(ToolDispatcher dispatcher, ToolCallScheduler scheduler, ServerRuntime runtime)
    {
        this.dispatcher = dispatcher;
        this.scheduler = scheduler;
        this.runtime = runtime;
    }

    public async Task<JsonRpcResponse?> HandleAsync(JsonRpcRequest request, McpSession session, CancellationToken cancellationToken)
    {
        // JSON-RPC notifications omit "id" (e.g. "notifications/initialized").
        // They require no action here and the server must never send a reply.
        if (request.Id is null)
        {
            return null;
        }

        try
        {
            switch (request.Method)
            {
                case "initialize":
                {
                    var protocolVersion = NegotiateProtocolVersion(request.Params);
                    var clientInfo = GetProperty(request.Params, "clientInfo");
                    session.Initialize(GetOptionalString(clientInfo, "name"), GetOptionalString(clientInfo, "version"), protocolVersion);
                    return JsonRpcResponse.Success(request.Id, new
                    {
                        protocolVersion,
                        capabilities = new
                        {
                            tools = new { }
                        },
                        serverInfo = new
                        {
                            name = ServerInfo.Name,
                            version = ServerInfo.Version
                        },
                        // Which instance answered: standalone, the shared http
                        // instance, or (rewritten by the bridge) a bridge to it.
                        _meta = new Dictionary<string, object>
                        {
                            ["windows-commander"] = runtime.Describe(session.ToCallContext())
                        }
                    });
                }

                case "ping":
                    return JsonRpcResponse.Success(request.Id, new { });

                case "tools/list":
                    return JsonRpcResponse.Success(request.Id, dispatcher.ListTools());

                case "tools/call":
                {
                    var name = GetRequiredString(request.Params, "name");
                    var arguments = GetProperty(request.Params, "arguments");
                    var context = session.ToCallContext();
                    var result = await scheduler.RunAsync(
                        name,
                        () => dispatcher.CallToolAsync(name, arguments, cancellationToken, context));
                    return JsonRpcResponse.Success(request.Id, result);
                }

                default:
                    return JsonRpcResponse.Failure(request.Id, -32601, $"Method not found: {request.Method}");
            }
        }
        catch (Exception exception)
        {
            // A single failing request must not crash the server and drop the
            // connection.
            return JsonRpcResponse.Failure(request.Id, ErrorCodeFor(exception), exception.Message);
        }
    }

    // Invalid arguments map to -32602, anything else to -32603.
    public static int ErrorCodeFor(Exception exception)
    {
        return exception is ArgumentException or InvalidOperationException ? -32602 : -32603;
    }

    public static string NegotiateProtocolVersion(JsonElement? requestParams)
    {
        // Echo the client's requested protocol version so the handshake always
        // agrees; fall back to the baseline version for clients that omit it.
        var requested = GetProperty(requestParams, "protocolVersion");

        return requested is { ValueKind: JsonValueKind.String }
            ? requested.Value.GetString() ?? BaselineProtocolVersion
            : BaselineProtocolVersion;
    }

    private static string GetRequiredString(JsonElement? element, string propertyName)
    {
        var property = GetProperty(element, propertyName);

        return property is not null && property.Value.ValueKind == JsonValueKind.String
            ? property.Value.GetString() ?? string.Empty
            : throw new ArgumentException($"Missing or invalid string property: {propertyName}");
    }

    private static string? GetOptionalString(JsonElement? element, string propertyName)
    {
        var property = GetProperty(element, propertyName);
        return property is { ValueKind: JsonValueKind.String } ? property.Value.GetString() : null;
    }

    public static JsonElement? GetProperty(JsonElement? element, string propertyName)
    {
        return element is not null
            && element.Value.ValueKind == JsonValueKind.Object
            && element.Value.TryGetProperty(propertyName, out var property)
                ? property
                : null;
    }
}

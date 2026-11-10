namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// Facts about this server process that a client may want to see: which mode
/// it runs in and which instance it is. Reported in the <c>initialize</c>
/// result (<c>_meta["windows-commander"]</c>) and by <c>get_server_info</c>.
/// </summary>
public sealed class ServerRuntime
{
    public const string ModeStandalone = "standalone";
    public const string ModeHttp = "http";
    public const string ModeBridge = "bridge";

    public ServerRuntime(string mode, string? url = null, Func<int>? sessionCount = null)
    {
        Mode = mode;
        Url = url;
        this.sessionCount = sessionCount;
    }

    private readonly Func<int>? sessionCount;

    /// <summary><c>standalone</c> (own services, one stdio client) or <c>http</c> (the shared instance).</summary>
    public string Mode { get; }

    public string? Url { get; }

    public int Pid { get; } = Environment.ProcessId;

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Describes the instance and, when given, the calling session.</summary>
    public object Describe(ToolCallContext? context)
    {
        return new
        {
            name = ServerInfo.Name,
            version = ServerInfo.Version,
            mode = Mode,
            pid = Pid,
            instanceId = InstanceId,
            startedAt = StartedAt,
            url = Url,
            sessionCount = sessionCount?.Invoke(),
            session = context is null
                ? null
                : new
                {
                    id = context.SessionId,
                    transport = context.Transport,
                    clientName = context.ClientName,
                    clientVersion = context.ClientVersion,
                    protocolVersion = context.ProtocolVersion,
                    unattended = context.Unattended
                }
        };
    }
}

using System.Security.Cryptography;

namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// One MCP client connection: the stdio client of a standalone server, or one
/// <c>Mcp-Session-Id</c> of the shared HTTP instance. Created before the
/// client's <c>initialize</c> is handled; <see cref="Initialize"/> records
/// what the client said about itself.
/// </summary>
public sealed class McpSession
{
    private readonly object gate = new();
    private long lastSeenTicks;

    public McpSession(string id, string transport, bool unattended)
    {
        Id = id;
        Transport = transport;
        Unattended = unattended;
        CreatedAt = DateTimeOffset.UtcNow;
        lastSeenTicks = CreatedAt.UtcTicks;
    }

    public string Id { get; }

    /// <summary><c>stdio</c>, <c>http</c> or <c>bridge</c>.</summary>
    public string Transport { get; }

    /// <summary>True when this session bypasses the high-risk confirmation dialog.</summary>
    public bool Unattended { get; }

    public DateTimeOffset CreatedAt { get; }

    public string? ClientName { get; private set; }

    public string? ClientVersion { get; private set; }

    public string? ProtocolVersion { get; private set; }

    public bool IsInitialized { get; private set; }

    /// <summary>Cancelled when the session ends (DELETE, eviction, shutdown): ends its long polls.</summary>
    public CancellationTokenSource Lifetime { get; } = new();

    public DateTimeOffset LastSeen => new(Interlocked.Read(ref lastSeenTicks), TimeSpan.Zero);

    public void Touch()
    {
        Interlocked.Exchange(ref lastSeenTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    public void Initialize(string? clientName, string? clientVersion, string protocolVersion)
    {
        lock (gate)
        {
            ClientName = clientName;
            ClientVersion = clientVersion;
            ProtocolVersion = protocolVersion;
            IsInitialized = true;
        }
    }

    public ToolCallContext ToCallContext()
    {
        lock (gate)
        {
            return new ToolCallContext(Id, Transport, ClientName, ClientVersion, ProtocolVersion, Unattended);
        }
    }

    /// <summary>
    /// A new session id: 128 random bits as 32 lowercase hex characters
    /// (visible ASCII, as the Streamable HTTP transport requires).
    /// </summary>
    public static string NewId()
    {
        return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    }
}

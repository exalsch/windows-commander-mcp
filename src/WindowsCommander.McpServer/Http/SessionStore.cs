using System.Collections.Concurrent;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// The live MCP sessions of the shared instance, by <c>Mcp-Session-Id</c>.
/// Sessions end on DELETE or at shutdown. Clients that vanish without DELETE
/// leave a small record behind; past <see cref="Capacity"/> the least
/// recently used session is evicted.
/// </summary>
public sealed class SessionStore
{
    private readonly ConcurrentDictionary<string, McpSession> sessions = new(StringComparer.Ordinal);
    private readonly object createGate = new();

    public SessionStore(int capacity = 256)
    {
        Capacity = Math.Max(1, capacity);
    }

    public int Capacity { get; }

    public int Count => sessions.Count;

    public McpSession Create(string transport, bool unattended)
    {
        lock (createGate)
        {
            while (sessions.Count >= Capacity)
            {
                var oldest = sessions.Values.MinBy(s => s.LastSeen);
                if (oldest is null || !Remove(oldest.Id))
                {
                    break;
                }
            }

            var session = new McpSession(McpSession.NewId(), transport, unattended);
            sessions[session.Id] = session;
            return session;
        }
    }

    public bool TryGet(string? id, out McpSession session)
    {
        if (id is not null && sessions.TryGetValue(id, out var found))
        {
            session = found;
            return true;
        }

        session = null!;
        return false;
    }

    /// <summary>Ends a session: forgets it and cancels its long polls.</summary>
    public bool Remove(string id)
    {
        if (!sessions.TryRemove(id, out var session))
        {
            return false;
        }

        try
        {
            session.Lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return true;
    }

    public void Clear()
    {
        foreach (var id in sessions.Keys.ToArray())
        {
            Remove(id);
        }
    }
}

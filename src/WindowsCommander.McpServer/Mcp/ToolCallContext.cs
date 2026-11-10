namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// The MCP client session a tool call belongs to. One shared HTTP instance
/// serves several clients at once, so everything that used to be a process
/// setting and is really a client setting travels with the call: who is
/// calling (audit log, confirmation dialog) and whether that client runs
/// unattended (confirmation gate bypassed for this session only).
/// </summary>
/// <param name="SessionId">Session id (the <c>Mcp-Session-Id</c> over HTTP).</param>
/// <param name="Transport"><c>stdio</c>, <c>http</c> or <c>bridge</c> (a stdio exe forwarding to the shared instance).</param>
/// <param name="ClientName"><c>initialize.params.clientInfo.name</c>, when given.</param>
/// <param name="ClientVersion"><c>initialize.params.clientInfo.version</c>, when given.</param>
/// <param name="ProtocolVersion">The protocol version agreed at initialize.</param>
/// <param name="Unattended">True when this session asked to bypass the high-risk confirmation dialog.</param>
public sealed record ToolCallContext(
    string SessionId,
    string Transport,
    string? ClientName,
    string? ClientVersion,
    string? ProtocolVersion,
    bool Unattended)
{
    /// <summary>The client label used in the audit log and the confirmation dialog.</summary>
    public string ClientLabel => string.IsNullOrWhiteSpace(ClientName) ? "unknown client" : ClientName!;
}

/// <summary>
/// Decides whether a call must wait for the local confirmation dialog.
/// </summary>
public static class ConfirmationGate
{
    /// <summary>
    /// True when the call needs the local user's approval: the server gates
    /// at all (<paramref name="requireConfirmation"/>), the calling session
    /// did not opt out (unattended), the policy classifies the call as
    /// needing confirmation, and the call is not the confirmation tool itself
    /// (gating it would be circular).
    /// </summary>
    public static bool IsRequired(bool requireConfirmation, ToolCallContext? context, string toolName, bool policyRequiresConfirmation)
    {
        return requireConfirmation
            && !(context?.Unattended ?? false)
            && toolName != "request_user_confirmation"
            && policyRequiresConfirmation;
    }
}

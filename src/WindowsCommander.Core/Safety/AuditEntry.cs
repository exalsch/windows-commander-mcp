namespace WindowsCommander.Core.Safety;

/// <summary>
/// One recorded tool call. <see cref="SessionId"/> and <see cref="ClientName"/>
/// name the MCP client session that made the call (one shared HTTP instance
/// serves several clients); both are null for calls made outside a session.
/// </summary>
public sealed record AuditEntry(
    string OperationId,
    string ToolName,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string Status,
    IReadOnlyDictionary<string, object?> RedactedArguments,
    string? ErrorSummary,
    RiskLevel Risk = RiskLevel.Low,
    string? SessionId = null,
    string? ClientName = null);

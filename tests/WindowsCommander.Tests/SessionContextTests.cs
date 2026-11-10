using System.Text.Json;
using WindowsCommander.Core.Safety;
using WindowsCommander.McpServer.Mcp;
using WindowsCommander.Safety.Audit;

namespace WindowsCommander.Tests;

public class ConfirmationGateTests
{
    private static ToolCallContext Context(bool unattended) =>
        new("s-1", "http", "client-a", "1.0", "2025-06-18", unattended);

    [Fact]
    public void HighRiskCall_FromAttendedSession_IsGated()
    {
        Assert.True(ConfirmationGate.IsRequired(true, Context(unattended: false), "write_file", policyRequiresConfirmation: true));
    }

    [Fact]
    public void HighRiskCall_FromUnattendedSession_IsNotGated()
    {
        Assert.False(ConfirmationGate.IsRequired(true, Context(unattended: true), "write_file", policyRequiresConfirmation: true));
    }

    [Fact]
    public void UnattendedSession_DoesNotChangeTheGateOfAnotherSession()
    {
        // Two clients on one shared instance: the bypass is decided per call
        // context, never by a process-wide flag.
        var attended = Context(unattended: false);
        var unattended = Context(unattended: true) with { SessionId = "s-2", ClientName = "harness" };

        Assert.False(ConfirmationGate.IsRequired(true, unattended, "execute_process", true));
        Assert.True(ConfirmationGate.IsRequired(true, attended, "execute_process", true));
    }

    [Fact]
    public void NoContext_FallsBackToTheServerSetting()
    {
        Assert.True(ConfirmationGate.IsRequired(true, null, "write_file", true));
        Assert.False(ConfirmationGate.IsRequired(false, null, "write_file", true));
    }

    [Fact]
    public void LowRiskCall_IsNeverGated()
    {
        Assert.False(ConfirmationGate.IsRequired(true, Context(false), "list_windows", policyRequiresConfirmation: false));
    }

    [Fact]
    public void ConfirmationTool_IsNeverGated()
    {
        Assert.False(ConfirmationGate.IsRequired(true, Context(false), "request_user_confirmation", true));
    }
}

public class McpSessionTests
{
    [Fact]
    public void NewId_Is32LowercaseHexCharacters_AndUnique()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => McpSession.NewId()).ToHashSet();

        Assert.Equal(200, ids.Count);
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
    }

    [Fact]
    public void Initialize_RecordsClientInfo_InTheCallContext()
    {
        var session = new McpSession("abc", "bridge", unattended: true);
        session.Initialize("claude-code", "2.1.0", "2025-06-18");

        var context = session.ToCallContext();

        Assert.True(session.IsInitialized);
        Assert.Equal(new ToolCallContext("abc", "bridge", "claude-code", "2.1.0", "2025-06-18", true), context);
        Assert.Equal("claude-code", context.ClientLabel);
    }

    [Fact]
    public void ClientLabel_WithoutClientInfo_IsUnknownClient()
    {
        Assert.Equal("unknown client", new McpSession("x", "http", false).ToCallContext().ClientLabel);
    }

    [Fact]
    public void NegotiateProtocolVersion_EchoesTheClient_OrFallsBackToBaseline()
    {
        using var withVersion = JsonDocument.Parse("""{"protocolVersion":"2025-06-18"}""");
        using var without = JsonDocument.Parse("{}");

        Assert.Equal("2025-06-18", McpRequestHandler.NegotiateProtocolVersion(withVersion.RootElement));
        Assert.Equal(McpRequestHandler.BaselineProtocolVersion, McpRequestHandler.NegotiateProtocolVersion(without.RootElement));
        Assert.Equal(McpRequestHandler.BaselineProtocolVersion, McpRequestHandler.NegotiateProtocolVersion(null));
    }

    [Fact]
    public void ServerRuntime_Describe_NamesModeAndSession()
    {
        var runtime = new ServerRuntime(ServerRuntime.ModeHttp, "http://127.0.0.1:1/mcp", () => 3);
        var json = JsonSerializer.Serialize(runtime.Describe(new McpSession("abc", "http", false).ToCallContext()));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("http", root.GetProperty("mode").GetString());
        Assert.Equal(Environment.ProcessId, root.GetProperty("pid").GetInt32());
        Assert.Equal(3, root.GetProperty("sessionCount").GetInt32());
        Assert.Equal("abc", root.GetProperty("session").GetProperty("id").GetString());
    }
}

public class AuditSessionTests
{
    [Fact]
    public void AuditEntry_KeepsSessionAndClient()
    {
        var log = new InMemoryAuditLog();
        log.Record(new AuditEntry("op", "list_windows", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "success",
            new Dictionary<string, object?>(), null, RiskLevel.Low, "s-42", "hermes"));

        var entry = Assert.Single(log.GetRecent(5, includeSensitiveArguments: false));

        Assert.Equal("s-42", entry.SessionId);
        Assert.Equal("hermes", entry.ClientName);
    }
}

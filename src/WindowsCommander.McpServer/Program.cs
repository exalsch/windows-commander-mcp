using WindowsCommander.McpServer;

// High-risk tools are gated behind a local confirmation dialog by default.
// Setting WINDOWS_COMMANDER_UNATTENDED=1 disables the gate for automated
// harness/CI runs that cannot answer a dialog.
var unattended = StdioServer.IsTruthy(Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_UNATTENDED"));

return await StdioServer.RunStandaloneAsync(unattended);

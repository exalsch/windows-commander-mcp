using System.Globalization;

namespace WindowsCommander.McpServer;

public enum LaunchMode
{
    /// <summary>Default: stdio. Bridges to a live shared instance, else standalone.</summary>
    Stdio,

    /// <summary><c>--http</c>: run the shared instance.</summary>
    Http,

    /// <summary><c>--stop</c>: ask the running shared instance to shut down.</summary>
    Stop,

    /// <summary><c>--status</c>: print whether a shared instance runs (never the token).</summary>
    Status,

    Help
}

public sealed record CommandLineOptions(LaunchMode Mode, int Port, bool RotateToken, string? Error)
{
    public const int DefaultPort = 47821;
    public const string PortVariable = "WINDOWS_COMMANDER_HTTP_PORT";

    public static CommandLineOptions Parse(IReadOnlyList<string> args, Func<string, string?> getEnvironmentVariable)
    {
        var mode = LaunchMode.Stdio;
        var rotateToken = false;
        int? port = null;

        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--http":
                    mode = LaunchMode.Http;
                    break;
                case "--stop":
                    mode = LaunchMode.Stop;
                    break;
                case "--status":
                    mode = LaunchMode.Status;
                    break;
                case "--help" or "-h" or "/?":
                    mode = LaunchMode.Help;
                    break;
                case "--rotate-token":
                    rotateToken = true;
                    break;
                case "--port":
                    if (i + 1 >= args.Count || !TryParsePort(args[++i], out var parsed))
                    {
                        return Fail("--port needs a number from 0 to 65535.");
                    }

                    port = parsed;
                    break;
                default:
                    return Fail($"Unknown argument: {args[i]}");
            }
        }

        if ((port is not null || rotateToken) && mode != LaunchMode.Http)
        {
            return Fail("--port and --rotate-token apply to --http only.");
        }

        if (port is null && mode == LaunchMode.Http)
        {
            var fromEnvironment = getEnvironmentVariable(PortVariable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                if (!TryParsePort(fromEnvironment, out var parsed))
                {
                    return Fail($"{PortVariable} must be a number from 0 to 65535.");
                }

                port = parsed;
            }
        }

        return new CommandLineOptions(mode, port ?? DefaultPort, rotateToken, null);

        CommandLineOptions Fail(string error) => new(LaunchMode.Help, DefaultPort, false, error);
    }

    private static bool TryParsePort(string text, out int port)
    {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 0 and <= 65535;
    }

    public const string Usage = """
        windows-commander MCP server

        Usage:
          WindowsCommander.McpServer.exe                 stdio MCP server (bridges to a running shared instance, else standalone)
          WindowsCommander.McpServer.exe --http [--port N] [--rotate-token]
                                                         run the shared instance on http://127.0.0.1:N/mcp (default 47821)
          WindowsCommander.McpServer.exe --status        show the shared instance (exit 0 running, 1 not running)
          WindowsCommander.McpServer.exe --stop          stop the shared instance

        Environment:
          WINDOWS_COMMANDER_STANDALONE=1      stdio: never bridge, always run own services
          WINDOWS_COMMANDER_UNATTENDED=1      no confirmation dialog for this client (stdio and bridge)
          WINDOWS_COMMANDER_HTTP_PORT=N       default port for --http
          WINDOWS_COMMANDER_DISCOVERY_FILE    path of the discovery record (default %LOCALAPPDATA%\WindowsCommander\http.json)
        """;
}

/// <summary>Process exit codes, so launchers can tell outcomes apart.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int NotRunning = 1;
    public const int BadArguments = 2;
    public const int AlreadyRunning = 3;
    public const int PortInUse = 4;
    public const int StartFailed = 5;
}

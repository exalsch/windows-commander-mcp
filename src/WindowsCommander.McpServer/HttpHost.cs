using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using WindowsCommander.McpServer.Http;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer;

/// <summary>
/// <c>--http</c>: the one shared, long-running instance. It owns the desktop
/// services (tracker, overlays, audit log, confirmation dialog) and serves
/// every client over the Streamable HTTP transport on 127.0.0.1.
/// </summary>
internal static class HttpHost
{
    public static async Task<int> RunAsync(CommandLineOptions options)
    {
        var discoveryPath = DiscoveryFile.ResolvePath(Environment.GetEnvironmentVariable);

        if (StdioServer.IsTruthy(Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_UNATTENDED")))
        {
            // One client's setting must not decide for all of them.
            Console.Error.WriteLine("windows-commander: WINDOWS_COMMANDER_UNATTENDED is ignored in --http mode; each client session states it at initialize (see docs/safety.md).");
        }

        // One instance per user session and discovery file. A second start
        // (from any launcher) exits at once with a clear message.
        using var instanceLock = SingleInstanceLock.TryAcquire(SingleInstanceLock.MutexNameFor(discoveryPath));
        if (instanceLock is null)
        {
            var running = DiscoveryFile.Read(discoveryPath);
            Console.Error.WriteLine(running is not null && DiscoveryFile.IsLive(running, DiscoveryFile.GetProcessStartTime)
                ? $"windows-commander: a shared instance is already running (pid {running.Pid}, {running.Url}). Use --stop to stop it."
                : $"windows-commander: another --http instance is starting or running for {discoveryPath}.");
            return ExitCodes.AlreadyRunning;
        }

        System.Net.Sockets.TcpListener listener;
        try
        {
            listener = HttpTransportServer.Bind(options.Port);
        }
        catch (SocketException exception)
        {
            Console.Error.WriteLine($"windows-commander: cannot listen on 127.0.0.1:{options.Port}: {exception.Message}");
            return ExitCodes.PortInUse;
        }

        var port = HttpTransportServer.BoundPort(listener);
        var existing = DiscoveryFile.Read(discoveryPath);
        var token = !options.RotateToken && DiscoveryFile.IsUsableToken(existing?.Token)
            ? existing!.Token
            : DiscoveryFile.NewToken();

        var sessions = new SessionStore();
        var runtime = new ServerRuntime(ServerRuntime.ModeHttp, $"http://127.0.0.1:{port}/mcp", () => sessions.Count);
        using var shutdown = new CancellationTokenSource();

        // The shared instance always gates high-risk tools; a session that
        // runs unattended says so itself (header or initialize _meta).
        using var composition = ServerComposition.Create(runtime, requireConfirmation: true);
        var handler = new McpRequestHandler(composition.Dispatcher, new ToolCallScheduler(), runtime);
        await using var server = new HttpTransportServer(
            listener,
            port,
            token,
            handler,
            sessions,
            () => runtime.Describe(null),
            () => shutdown.Cancel());

        var record = new DiscoveryRecord
        {
            Url = server.Url,
            Port = port,
            Pid = runtime.Pid,
            Token = token,
            Version = ServerInfo.Version,
            StartedAt = runtime.StartedAt,
            InstanceId = runtime.InstanceId,
            Running = true
        };

        try
        {
            DiscoveryFile.Write(discoveryPath, record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"windows-commander: cannot write the discovery record {discoveryPath}: {exception.Message}");
            return ExitCodes.StartFailed;
        }

        // Ctrl+C, Ctrl+Break, console close, logoff/shutdown: stop cleanly so
        // the discovery record is invalidated.
        using var signals = new SignalScope(shutdown);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DiscoveryFile.MarkStopped(discoveryPath, runtime.InstanceId);

        Console.Error.WriteLine($"windows-commander: shared instance {ServerInfo.Version} listening on {server.Url} (pid {runtime.Pid}).");
        Console.Error.WriteLine($"windows-commander: discovery record {discoveryPath} (the bearer token is in that file).");

        // Only the shared instance: it is long-running and will be used. A stdio
        // process per client would burn CPU for captures that may never come.
        _ = composition.WarmUpAsync();

        try
        {
            await server.RunAsync(shutdown.Token);
        }
        finally
        {
            DiscoveryFile.MarkStopped(discoveryPath, runtime.InstanceId);
            Console.Error.WriteLine("windows-commander: shared instance stopped.");
        }

        return ExitCodes.Ok;
    }

    /// <summary><c>--status</c>: prints the shared instance (never the token). Exit 0 running, 1 not.</summary>
    public static async Task<int> StatusAsync()
    {
        var discoveryPath = DiscoveryFile.ResolvePath(Environment.GetEnvironmentVariable);
        var record = await SharedInstanceClient.FindLiveAsync(discoveryPath, TimeSpan.FromSeconds(2));
        if (record is null)
        {
            Console.WriteLine($"not running (discovery record: {discoveryPath})");
            return ExitCodes.NotRunning;
        }

        Console.WriteLine($"running: {record.Url} pid {record.Pid} version {record.Version} since {record.StartedAt:u}");
        Console.WriteLine($"discovery record: {discoveryPath}");
        return ExitCodes.Ok;
    }

    /// <summary><c>--stop</c>: asks the shared instance to shut down cleanly.</summary>
    public static async Task<int> StopAsync()
    {
        var discoveryPath = DiscoveryFile.ResolvePath(Environment.GetEnvironmentVariable);
        var record = await SharedInstanceClient.FindLiveAsync(discoveryPath, TimeSpan.FromSeconds(2));
        if (record is null)
        {
            Console.Error.WriteLine("windows-commander: no shared instance is running.");
            return ExitCodes.NotRunning;
        }

        try
        {
            if (await SharedInstanceClient.StopAsync(record, TimeSpan.FromSeconds(10)))
            {
                Console.Error.WriteLine($"windows-commander: stopped the shared instance (pid {record.Pid}).");
                return ExitCodes.Ok;
            }
        }
        catch (Exception exception) when (exception is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            Console.Error.WriteLine($"windows-commander: cannot reach the shared instance: {exception.Message}");
            return ExitCodes.StartFailed;
        }

        Console.Error.WriteLine($"windows-commander: the shared instance (pid {record.Pid}) did not stop in time.");
        return ExitCodes.StartFailed;
    }

    /// <summary>Turns termination signals into a cancellation, so shutdown runs the cleanup.</summary>
    private sealed class SignalScope : IDisposable
    {
        private readonly List<PosixSignalRegistration> registrations = [];

        public SignalScope(CancellationTokenSource shutdown)
        {
            foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
            {
                registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    shutdown.Cancel();
                }));
            }
        }

        public void Dispose()
        {
            foreach (var registration in registrations)
            {
                registration.Dispose();
            }
        }
    }
}

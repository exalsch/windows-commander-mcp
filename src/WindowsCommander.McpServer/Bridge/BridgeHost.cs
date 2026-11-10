using System.IO;
using WindowsCommander.McpServer.Http;

namespace WindowsCommander.McpServer.Bridge;

/// <summary>
/// stdio mode with a live shared instance: forward stdin/stdout to it. No
/// tracker, no overlays, no audit log here; they all live in the instance.
/// </summary>
internal static class BridgeHost
{
    /// <summary>
    /// Returns the live shared instance to bridge to, or null to run
    /// standalone (none running, or WINDOWS_COMMANDER_STANDALONE=1).
    /// </summary>
    public static async Task<DiscoveryRecord?> FindTargetAsync()
    {
        if (StdioServer.IsTruthy(Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_STANDALONE")))
        {
            return null;
        }

        var discoveryPath = DiscoveryFile.ResolvePath(Environment.GetEnvironmentVariable);
        return await SharedInstanceClient.FindLiveAsync(discoveryPath, TimeSpan.FromMilliseconds(1500));
    }

    public static async Task<int> RunAsync(DiscoveryRecord record, bool unattended)
    {
        var discoveryPath = DiscoveryFile.ResolvePath(Environment.GetEnvironmentVariable);
        Console.Error.WriteLine($"windows-commander: bridging stdio to the shared instance {record.Url} (pid {record.Pid}); set WINDOWS_COMMANDER_STANDALONE=1 to run standalone.");
        if (record.Version != ServerInfo.Version)
        {
            Console.Error.WriteLine($"windows-commander: note: the shared instance runs version {record.Version}, this exe is {ServerInfo.Version}.");
        }

        using var input = new StreamReader(Console.OpenStandardInput(), StdioServer.Utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), StdioServer.Utf8)
        {
            AutoFlush = false,
            NewLine = "\n"
        };
        var writeLock = new SemaphoreSlim(1, 1);

        async Task WriteLineAsync(string line)
        {
            await writeLock.WaitAsync();
            try
            {
                await output.WriteLineAsync(line);
                await output.FlushAsync();
            }
            catch (IOException)
            {
                // The client went away; nobody is left to read the response.
            }
            finally
            {
                writeLock.Release();
            }
        }

        var bridge = new StdioHttpBridge(
            new HttpBridgeTransport(record),
            async cancellationToken =>
            {
                var fresh = await SharedInstanceClient.FindLiveAsync(discoveryPath, TimeSpan.FromSeconds(2), cancellationToken);
                return fresh is null ? null : new HttpBridgeTransport(fresh);
            },
            unattended,
            WriteLineAsync);

        while (await input.ReadLineAsync() is { } line)
        {
            bridge.Accept(line);
        }

        // stdin closed: the client is gone. Let running calls finish briefly,
        // then end the HTTP session (its long polls end with it).
        await bridge.CompleteAsync(TimeSpan.FromSeconds(2));
        return ExitCodes.Ok;
    }
}

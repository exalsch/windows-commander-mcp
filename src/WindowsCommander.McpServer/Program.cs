using WindowsCommander.McpServer;
using WindowsCommander.McpServer.Bridge;

var options = CommandLineOptions.Parse(args, Environment.GetEnvironmentVariable);

switch (options.Mode)
{
    case LaunchMode.Help:
        if (options.Error is not null)
        {
            Console.Error.WriteLine($"windows-commander: {options.Error}");
        }

        Console.Error.WriteLine(CommandLineOptions.Usage);
        return options.Error is null ? ExitCodes.Ok : ExitCodes.BadArguments;

    case LaunchMode.Http:
        return await HttpHost.RunAsync(options);

    case LaunchMode.Status:
        return await HttpHost.StatusAsync();

    case LaunchMode.Stop:
        return await HttpHost.StopAsync();
}

// High-risk tools are gated behind a local confirmation dialog by default.
// Setting WINDOWS_COMMANDER_UNATTENDED=1 disables the gate for this client
// (automated harness/CI runs that cannot answer a dialog). Through a bridge
// it applies to this client's session only.
var unattended = StdioServer.IsTruthy(Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_UNATTENDED"));

// A live shared instance (--http) serves every client: forward to it.
// WINDOWS_COMMANDER_STANDALONE=1 always runs this process's own services.
if (await BridgeHost.FindTargetAsync() is { } sharedInstance)
{
    return await BridgeHost.RunAsync(sharedInstance, unattended);
}

return await StdioServer.RunStandaloneAsync(unattended);

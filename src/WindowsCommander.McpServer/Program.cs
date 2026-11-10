using WindowsCommander.McpServer;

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
// Setting WINDOWS_COMMANDER_UNATTENDED=1 disables the gate for automated
// harness/CI runs that cannot answer a dialog.
var unattended = StdioServer.IsTruthy(Environment.GetEnvironmentVariable("WINDOWS_COMMANDER_UNATTENDED"));

return await StdioServer.RunStandaloneAsync(unattended);

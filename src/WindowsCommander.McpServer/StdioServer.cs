using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.McpServer;

/// <summary>
/// The stdio transport: one client, newline-delimited JSON-RPC on stdin and
/// stdout. In standalone mode this process owns all desktop services.
/// </summary>
internal static class StdioServer
{
    // The MCP stdio transport is strictly UTF-8. Bind explicit UTF-8 (no BOM)
    // streams so non-ASCII characters survive regardless of the host code page;
    // the default Console streams decode with the OEM code page and corrupt them.
    public static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunStandaloneAsync(bool unattended)
    {
        var runtime = new ServerRuntime(ServerRuntime.ModeStandalone);
        using var composition = ServerComposition.Create(runtime, requireConfirmation: !unattended);
        var handler = new McpRequestHandler(composition.Dispatcher, new ToolCallScheduler(), runtime);
        var session = new McpSession("stdio-" + McpSession.NewId()[..12], "stdio", unattended);

        using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), Utf8)
        {
            AutoFlush = false,
            NewLine = "\n"
        };

        // Requests are read without waiting for earlier tool calls to finish,
        // so a long poll (wait_for_context_change, ask_user) never blocks the
        // connection. Each tools/call runs on its own task and writes its
        // response, tagged with its request id, when done; responses may
        // therefore arrive out of order. ToolCallScheduler keeps
        // desktop-driving tools strictly one at a time, in arrival order. A
        // write lock keeps each response line whole.
        var writeLock = new SemaphoreSlim(1, 1);
        var inFlight = new ConcurrentDictionary<long, Task>();
        long callCounter = 0;

        async Task WriteResponseAsync(JsonRpcResponse response)
        {
            await writeLock.WaitAsync();
            try
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(response, JsonOptions.Default));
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

        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonRpcRequest request;
            try
            {
                request = JsonSerializer.Deserialize<JsonRpcRequest>(line, JsonOptions.Default)
                    ?? throw new JsonException("Request body is empty.");
            }
            catch (JsonException exception)
            {
                await WriteResponseAsync(JsonRpcResponse.Failure(null, -32700, exception.Message));
                continue;
            }

            if (request.Method == "tools/call" && request.Id is not null)
            {
                var key = Interlocked.Increment(ref callCounter);
                inFlight[key] = Task.Run(async () =>
                {
                    var response = await handler.HandleAsync(request, session, session.Lifetime.Token);
                    if (response is not null)
                    {
                        await WriteResponseAsync(response);
                    }

                    inFlight.TryRemove(key, out _);
                });
                continue;
            }

            var reply = await handler.HandleAsync(request, session, session.Lifetime.Token);
            if (reply is not null)
            {
                await WriteResponseAsync(reply);
            }
        }

        // stdin closed: the client is gone. End long polls, give running calls
        // a moment to finish, then stop the background tracker (Dispose).
        session.Lifetime.Cancel();
        await Task.WhenAny(Task.WhenAll(inFlight.Values), Task.Delay(TimeSpan.FromSeconds(2)));
        return 0;
    }

    /// <summary>True when an env value turns a switch on (1 / true / yes).</summary>
    public static bool IsTruthy(string? value)
    {
        return value is not null
            && (value == "1"
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}

using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// Finds and talks to the shared instance from outside: a stdio exe that may
/// bridge to it, and the <c>--status</c> / <c>--stop</c> commands.
/// </summary>
public static class SharedInstanceClient
{
    /// <summary>
    /// The live shared instance for this discovery file, or null. Live means:
    /// the record says running, its pid is alive and not reused, and the
    /// instance answers /health with the same pid and our token.
    /// </summary>
    public static async Task<DiscoveryRecord?> FindLiveAsync(string discoveryPath, TimeSpan probeTimeout, CancellationToken cancellationToken = default)
    {
        var record = DiscoveryFile.Read(discoveryPath);
        if (record is null || !DiscoveryFile.IsLive(record, DiscoveryFile.GetProcessStartTime))
        {
            return null;
        }

        return await ProbeAsync(record, probeTimeout, cancellationToken).ConfigureAwait(false) ? record : null;
    }

    public static async Task<bool> ProbeAsync(DiscoveryRecord record, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            using var client = CreateClient(record, timeout);
            using var response = await client.GetAsync("/health", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var health = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return health.RootElement.TryGetProperty("pid", out var pid)
                && pid.TryGetInt32(out var value)
                && value == record.Pid;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Asks the instance to stop and waits for its process to exit.</summary>
    public static async Task<bool> StopAsync(DiscoveryRecord record, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        using (var client = CreateClient(record, TimeSpan.FromSeconds(5)))
        using (var response = await client.PostAsync("/shutdown", content: null, cancellationToken).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(record.Pid);
            return process.WaitForExit(wait);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>An HttpClient for the instance, with its bearer token. The token never leaves this process.</summary>
    public static HttpClient CreateClient(DiscoveryRecord record, TimeSpan timeout)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{record.Port}"),
            Timeout = timeout
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", record.Token);
        return client;
    }
}

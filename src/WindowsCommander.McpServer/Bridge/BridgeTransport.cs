using System.Net.Http;
using System.Text;
using WindowsCommander.McpServer.Http;

namespace WindowsCommander.McpServer.Bridge;

/// <summary>The HTTP side of the bridge: one POST per JSON-RPC message.</summary>
public interface IBridgeTransport : IDisposable
{
    /// <summary>The shared instance's MCP endpoint.</summary>
    string Url { get; }

    Task<BridgeReply> PostAsync(string json, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);

    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken);
}

/// <param name="StatusCode">HTTP status.</param>
/// <param name="Body">Response body (a JSON-RPC message for 200), or null.</param>
/// <param name="SessionId">The <c>Mcp-Session-Id</c> response header, when present.</param>
public sealed record BridgeReply(int StatusCode, string? Body, string? SessionId);

/// <summary>
/// The shared instance could not be reached. <see cref="Delivered"/> is false
/// when the request certainly never arrived (connection refused), so it is
/// safe to send it again after reconnecting.
/// </summary>
public sealed class BridgeTransportException : Exception
{
    public BridgeTransportException(string message, bool delivered, Exception? inner = null) : base(message, inner)
    {
        Delivered = delivered;
    }

    public bool Delivered { get; }
}

/// <summary>Posts to the shared instance over loopback HTTP with its bearer token.</summary>
public sealed class HttpBridgeTransport : IBridgeTransport
{
    private readonly HttpClient client;

    public HttpBridgeTransport(DiscoveryRecord record)
    {
        Url = record.Url;
        Pid = record.Pid;
        // No client timeout: long polls (wait_for_context_change, ask_user)
        // are slow replies, and the server bounds every one of them.
        client = SharedInstanceClient.CreateClient(record, Timeout.InfiniteTimeSpan);
    }

    public string Url { get; }

    public int Pid { get; }

    public async Task<BridgeReply> PostAsync(string json, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var sessionId = response.Headers.TryGetValues(HttpTransportServer.SessionHeader, out var values) ? values.FirstOrDefault() : null;
            return new BridgeReply((int)response.StatusCode, string.IsNullOrEmpty(body) ? null : body, sessionId);
        }
        catch (HttpRequestException exception)
        {
            // ConnectionError: the TCP connect failed, nothing was sent.
            throw new BridgeTransportException(exception.Message, delivered: exception.HttpRequestError != HttpRequestError.ConnectionError, exception);
        }
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        request.Headers.TryAddWithoutValidation(HttpTransportServer.SessionHeader, sessionId);
        try
        {
            using var _ = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // Best effort: the instance may already be gone.
        }
    }

    public void Dispose()
    {
        client.Dispose();
    }
}

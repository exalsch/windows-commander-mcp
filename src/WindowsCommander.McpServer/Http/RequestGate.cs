using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// The checks every HTTP request must pass before it reaches MCP: the Host is
/// the loopback address and port we bound (DNS rebinding protection), no
/// browser sent it (Origin), and it carries the bearer token.
/// </summary>
public sealed class RequestGate
{
    private readonly int port;
    private readonly byte[] token;

    public RequestGate(int port, string token)
    {
        this.port = port;
        this.token = Encoding.UTF8.GetBytes(token);
    }

    /// <summary>Returns the rejection to send, or null when the request may proceed.</summary>
    public HttpResponseLite? Check(HttpRequestLite request)
    {
        var host = request.Header("Host");
        if (host is null)
        {
            return HttpResponseLite.Text(400, "Missing Host header.");
        }

        if (!IsHostAllowed(host, port))
        {
            return HttpResponseLite.Text(403, $"Forbidden: Host must be 127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (IsBrowserRequest(request.Header("Origin"), request.Header("Sec-Fetch-Site")))
        {
            return HttpResponseLite.Text(403, "Forbidden: browser origins are not allowed.");
        }

        if (!IsAuthorized(request.Header("Authorization")))
        {
            return HttpResponseLite.Text(
                401,
                "Unauthorized: send Authorization: Bearer <token> (see the discovery file).",
                new KeyValuePair<string, string>("WWW-Authenticate", "Bearer realm=\"windows-commander\""));
        }

        return null;
    }

    /// <summary>
    /// The Host header must name exactly the loopback address and port the
    /// server bound. A rebinding attack resolves an attacker's domain to
    /// 127.0.0.1, so its Host is that domain; <c>localhost</c> is refused too,
    /// since it may resolve to ::1, where nothing listens.
    /// </summary>
    public static bool IsHostAllowed(string? host, int port)
    {
        return host is not null
            && host.Trim().Equals("127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// MCP clients are not browsers and send no Origin. Any Origin (even
    /// <c>null</c> or our own address) or a cross-site fetch marker means a web
    /// page is talking to us, and a web page must never drive the desktop.
    /// </summary>
    public static bool IsBrowserRequest(string? origin, string? secFetchSite)
    {
        return origin is not null
            || (secFetchSite is not null && !secFetchSite.Equals("none", StringComparison.OrdinalIgnoreCase));
    }

    public bool IsAuthorized(string? authorization)
    {
        return IsTokenValid(authorization, token);
    }

    /// <summary>Checks <c>Bearer &lt;token&gt;</c> in constant time.</summary>
    public static bool IsTokenValid(string? authorization, byte[] expectedToken)
    {
        const string scheme = "Bearer ";
        if (authorization is null
            || expectedToken.Length == 0
            || authorization.Length <= scheme.Length
            || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = Encoding.UTF8.GetBytes(authorization[scheme.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(presented, expectedToken);
    }
}

/// <summary>Protocol revisions the server accepts in the <c>MCP-Protocol-Version</c> header.</summary>
public static class ProtocolVersions
{
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18",
        "2025-11-25"
    };

    /// <summary>
    /// A missing header is accepted (the spec says to assume 2025-03-26).
    /// A present header must be a known revision or the one the session
    /// agreed at initialize (the server echoes the client's version).
    /// </summary>
    public static bool IsHeaderAcceptable(string? header, string? negotiated)
    {
        return header is null
            || Supported.Contains(header)
            || (negotiated is not null && header.Equals(negotiated, StringComparison.Ordinal));
    }
}

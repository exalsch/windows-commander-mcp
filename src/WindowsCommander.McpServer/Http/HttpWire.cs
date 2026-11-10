using System.Globalization;
using System.IO;
using System.Text;

namespace WindowsCommander.McpServer.Http;

/// <summary>One parsed HTTP/1.1 request.</summary>
public sealed class HttpRequestLite
{
    public HttpRequestLite(string method, string target, string version, IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        Method = method;
        Target = target;
        Version = version;
        Headers = headers;
        Body = body;
    }

    public string Method { get; }

    /// <summary>The request target as sent, e.g. <c>/mcp</c> or <c>/mcp?x=1</c>.</summary>
    public string Target { get; }

    /// <summary>The path part of <see cref="Target"/> (no query).</summary>
    public string Path => Target.Split('?', 2)[0];

    public string Version { get; }

    /// <summary>Headers by case-insensitive name; repeated headers are joined with ", ".</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    public byte[] Body { get; }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>True when the connection may serve another request after this one.</summary>
    public bool KeepAlive
    {
        get
        {
            var connection = Header("Connection");
            if (Version == "HTTP/1.0")
            {
                return connection is not null && connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);
            }

            return connection is null || !connection.Contains("close", StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>A malformed or oversized request; answered with <see cref="StatusCode"/> and the connection is closed.</summary>
public sealed class HttpWireException : Exception
{
    public HttpWireException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>
/// A deliberately small HTTP/1.1 reader and writer for the loopback MCP
/// endpoint. It accepts only what MCP clients send: a request line, headers,
/// and a body framed by Content-Length or chunked transfer encoding. Anything
/// ambiguous (both framings, obsolete line folding, bad lengths) is rejected
/// rather than guessed, which also rules out request smuggling.
/// </summary>
public sealed class HttpWireReader
{
    public const int MaxHeaderBytes = 32 * 1024;
    public const int MaxHeaderCount = 100;
    public const int MaxBodyBytes = 64 * 1024 * 1024;

    private readonly Stream stream;
    private readonly byte[] buffer = new byte[16 * 1024];
    private int start;
    private int end;

    public HttpWireReader(Stream stream)
    {
        this.stream = stream;
    }

    /// <summary>
    /// Reads the next request, or returns null when the peer closed the
    /// connection cleanly before sending one.
    /// </summary>
    public async Task<HttpRequestLite?> ReadRequestAsync(CancellationToken cancellationToken)
    {
        var headerBudget = MaxHeaderBytes;

        // Tolerate empty lines before the request line (RFC 9112 2.2).
        string? requestLine;
        do
        {
            requestLine = await ReadLineAsync(headerBudget, allowEof: true, cancellationToken).ConfigureAwait(false);
            if (requestLine is null)
            {
                return null;
            }
        }
        while (requestLine.Length == 0);

        headerBudget -= requestLine.Length;
        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            throw new HttpWireException(400, "Malformed request line.");
        }

        var (method, target, version) = (parts[0], parts[1], parts[2]);
        if (version is not ("HTTP/1.1" or "HTTP/1.0"))
        {
            throw new HttpWireException(505, "Only HTTP/1.1 is supported.");
        }

        if (!target.StartsWith('/'))
        {
            throw new HttpWireException(400, "Only origin-form request targets are supported.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        while (true)
        {
            var line = await ReadLineAsync(headerBudget, allowEof: false, cancellationToken).ConfigureAwait(false)
                ?? throw new HttpWireException(400, "Connection closed inside the headers.");
            headerBudget -= line.Length + 2;
            if (line.Length == 0)
            {
                break;
            }

            if (++count > MaxHeaderCount)
            {
                throw new HttpWireException(431, "Too many headers.");
            }

            if (line[0] is ' ' or '\t')
            {
                throw new HttpWireException(400, "Obsolete header line folding is not supported.");
            }

            var colon = line.IndexOf(':');
            if (colon <= 0 || line.AsSpan(0, colon).IndexOfAny(" \t") >= 0)
            {
                throw new HttpWireException(400, "Malformed header line.");
            }

            var name = line[..colon];
            var value = line[(colon + 1)..].Trim(' ', '\t');
            headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
        }

        var body = await ReadBodyAsync(headers, cancellationToken).ConfigureAwait(false);
        return new HttpRequestLite(method, target, version, headers, body);
    }

    private async Task<byte[]> ReadBodyAsync(Dictionary<string, string> headers, CancellationToken cancellationToken)
    {
        headers.TryGetValue("Transfer-Encoding", out var transferEncoding);
        headers.TryGetValue("Content-Length", out var contentLength);

        if (transferEncoding is not null)
        {
            if (contentLength is not null)
            {
                throw new HttpWireException(400, "Both Transfer-Encoding and Content-Length are present.");
            }

            if (!transferEncoding.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpWireException(501, "Only chunked transfer encoding is supported.");
            }

            return await ReadChunkedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (contentLength is null)
        {
            return [];
        }

        // A repeated header arrives joined ("12, 12"); every copy must agree.
        var lengths = contentLength.Split(',', StringSplitOptions.TrimEntries).Distinct().ToArray();
        if (lengths.Length != 1
            || lengths[0].Length is 0 or > 10
            || !lengths[0].All(char.IsAsciiDigit)
            || !long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            throw new HttpWireException(400, "Invalid Content-Length.");
        }

        if (length > MaxBodyBytes)
        {
            throw new HttpWireException(413, "Request body too large.");
        }

        var body = new byte[length];
        await ReadExactAsync(body, cancellationToken).ConfigureAwait(false);
        return body;
    }

    private async Task<byte[]> ReadChunkedAsync(CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        while (true)
        {
            var sizeLine = await ReadLineAsync(256, allowEof: false, cancellationToken).ConfigureAwait(false)
                ?? throw new HttpWireException(400, "Connection closed inside a chunked body.");
            var sizeText = sizeLine.Split(';', 2)[0].Trim();
            if (sizeText.Length is 0 or > 8
                || !int.TryParse(sizeText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size)
                || size < 0)
            {
                throw new HttpWireException(400, "Invalid chunk size.");
            }

            if (size == 0)
            {
                // Trailer section: skip header lines up to the empty line.
                while (true)
                {
                    var trailer = await ReadLineAsync(MaxHeaderBytes, allowEof: false, cancellationToken).ConfigureAwait(false)
                        ?? throw new HttpWireException(400, "Connection closed inside the trailers.");
                    if (trailer.Length == 0)
                    {
                        return body.ToArray();
                    }
                }
            }

            if (body.Length + size > MaxBodyBytes)
            {
                throw new HttpWireException(413, "Request body too large.");
            }

            var chunk = new byte[size];
            await ReadExactAsync(chunk, cancellationToken).ConfigureAwait(false);
            body.Write(chunk);

            var terminator = await ReadLineAsync(2, allowEof: false, cancellationToken).ConfigureAwait(false);
            if (terminator is not { Length: 0 })
            {
                throw new HttpWireException(400, "Missing CRLF after a chunk.");
            }
        }
    }

    // Reads one line terminated by LF (a preceding CR is dropped), decoded as
    // Latin-1 so every byte maps to one char. Returns null on a clean EOF
    // before any byte when allowEof is set.
    private async Task<string?> ReadLineAsync(int maxLength, bool allowEof, CancellationToken cancellationToken)
    {
        StringBuilder? pending = null;
        while (true)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
            if (newline >= 0)
            {
                var segment = Encoding.Latin1.GetString(buffer, start, newline - start);
                start = newline + 1;
                var line = pending is null ? segment : pending.Append(segment).ToString();
                if (line.Length > maxLength + 1)
                {
                    throw new HttpWireException(431, "Header line too long.");
                }

                return line.EndsWith('\r') ? line[..^1] : line;
            }

            if (end > start)
            {
                pending ??= new StringBuilder();
                pending.Append(Encoding.Latin1.GetString(buffer, start, end - start));
                start = end;
                if (pending.Length > maxLength + 1)
                {
                    throw new HttpWireException(431, "Header line too long.");
                }
            }

            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (allowEof && pending is null)
                {
                    return null;
                }

                throw new HttpWireException(400, "Connection closed mid-line.");
            }

            start = 0;
            end = read;
        }
    }

    private async Task ReadExactAsync(byte[] destination, CancellationToken cancellationToken)
    {
        var offset = 0;
        var buffered = Math.Min(end - start, destination.Length);
        if (buffered > 0)
        {
            Buffer.BlockCopy(buffer, start, destination, 0, buffered);
            start += buffered;
            offset = buffered;
        }

        while (offset < destination.Length)
        {
            var read = await stream.ReadAsync(destination.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new HttpWireException(400, "Connection closed inside the body.");
            }

            offset += read;
        }
    }
}

/// <summary>An HTTP response to write: status, headers and an optional body.</summary>
public sealed record HttpResponseLite(int StatusCode, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[]? Body)
{
    public static HttpResponseLite Empty(int statusCode, params KeyValuePair<string, string>[] headers) =>
        new(statusCode, headers, null);

    public static HttpResponseLite Text(int statusCode, string text, params KeyValuePair<string, string>[] headers) =>
        new(statusCode, [.. headers, new("Content-Type", "text/plain; charset=utf-8")], Encoding.UTF8.GetBytes(text + "\n"));

    public static HttpResponseLite Json(int statusCode, string json, params KeyValuePair<string, string>[] headers) =>
        new(statusCode, [.. headers, new("Content-Type", "application/json")], Encoding.UTF8.GetBytes(json));

    public string? Header(string name) =>
        Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    public string BodyText => Body is null ? string.Empty : Encoding.UTF8.GetString(Body);
}

public static class HttpWireWriter
{
    public static async Task WriteAsync(Stream stream, HttpResponseLite response, bool keepAlive, CancellationToken cancellationToken)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(response.StatusCode.ToString(CultureInfo.InvariantCulture))
            .Append(' ').Append(ReasonPhrase(response.StatusCode)).Append("\r\n");
        foreach (var (name, value) in response.Headers)
        {
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        // 204 and 304 never carry a body or a length.
        if (response.StatusCode is not (204 or 304))
        {
            head.Append("Content-Length: ").Append((response.Body?.Length ?? 0).ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        head.Append("Cache-Control: no-store\r\n");
        head.Append(keepAlive ? "Connection: keep-alive\r\n" : "Connection: close\r\n");
        head.Append("\r\n");

        await stream.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), cancellationToken).ConfigureAwait(false);
        if (response.Body is { Length: > 0 } body && response.StatusCode is not (204 or 304))
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static string ReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        406 => "Not Acceptable",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Content Too Large",
        415 => "Unsupported Media Type",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        505 => "HTTP Version Not Supported",
        _ => "Status"
    };
}

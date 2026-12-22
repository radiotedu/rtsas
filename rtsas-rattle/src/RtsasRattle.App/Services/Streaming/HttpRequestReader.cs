using System.Text;
using System.Net.Sockets;

namespace RtsasRattle.Services.Streaming;

public sealed class HttpHeaderException : Exception
{
    public HttpHeaderException(int statusCode, string message) : base(message) => StatusCode = statusCode;
    public int StatusCode { get; }
}

public sealed class HttpRequestData
{
    public string Method { get; init; } = string.Empty;
    public string RawUri { get; init; } = string.Empty;
    public string RawPath { get; init; } = string.Empty;
    public string QueryString { get; init; } = string.Empty;
    public string Version { get; init; } = "HTTP/1.0";
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Leftover { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Bounded HTTP/1.x header reader. It preserves any bytes read past the header
/// terminator so an encoder that sends its first audio frame together with the
/// handshake never loses audio. Slow or oversized headers are rejected with a
/// timeout/431 rather than leaking tasks.
/// </summary>
public static class HttpRequestReader
{
    public static async Task<HttpRequestData?> ReadAsync(
        NetworkStream stream,
        CancellationToken cancellationToken,
        TimeSpan timeout,
        int maxHeaderBytes = 32768,
        int maxHeaders = 64)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        var buffer = new List<byte>(1024);
        var chunk = new byte[4096];
        var headerEnd = -1;
        var terminatorLength = 0;

        try
        {
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), linked.Token).ConfigureAwait(false);
                if (read <= 0)
                {
                    if (buffer.Count == 0)
                        return null;
                    throw new HttpHeaderException(400, "Incomplete request headers");
                }

                var scanFrom = Math.Max(0, buffer.Count - 3);
                for (var i = 0; i < read; i++)
                    buffer.Add(chunk[i]);
                if (buffer.Count > maxHeaderBytes)
                    throw new HttpHeaderException(431, "Request headers are too large");

                for (var i = scanFrom; i < buffer.Count; i++)
                {
                    var count = buffer.Count;
                    if (i + 4 <= count &&
                        buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n' &&
                        buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                    {
                        headerEnd = i;
                        terminatorLength = 4;
                        break;
                    }
                    if (i + 2 <= count && buffer[i] == (byte)'\n' && buffer[i + 1] == (byte)'\n')
                    {
                        headerEnd = i;
                        terminatorLength = 2;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpHeaderException(408, "Request header timeout");
        }

        var headerBytes = new byte[headerEnd];
        buffer.CopyTo(0, headerBytes, 0, headerEnd);
        var leftover = new byte[buffer.Count - headerEnd - terminatorLength];
        buffer.CopyTo(headerEnd + terminatorLength, leftover, 0, leftover.Length);
        var headerText = Encoding.Latin1.GetString(headerBytes);
        var lines = headerText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            throw new HttpHeaderException(400, "Missing request line");

        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new HttpHeaderException(400, "Malformed request line");
        var method = parts[0].ToUpperInvariant();
        var rawUri = parts[1];
        var version = parts.Length >= 3 ? parts[2] : "HTTP/1.0";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new HttpHeaderException(400, "Malformed request header");
            var name = line[..colon].Trim();
            if (!IsToken(name))
                throw new HttpHeaderException(400, "Invalid request header name");
            var value = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out var existing))
                headers[name] = existing + ", " + value;
            else
                headers[name] = value;
            if (headers.Count > maxHeaders)
                throw new HttpHeaderException(431, "Too many request headers");
        }

        var (path, query) = SplitUri(rawUri);
        return new HttpRequestData
        {
            Method = method,
            RawUri = rawUri,
            RawPath = path,
            QueryString = query,
            Version = version,
            Headers = headers,
            Leftover = leftover
        };
    }

    public static async Task<byte[]> ReadBodyAsync(
        NetworkStream stream,
        HttpRequestData request,
        int maxBodyBytes,
        CancellationToken cancellationToken)
    {
        if (!request.Headers.TryGetValue("Content-Length", out var lengthText))
            return Array.Empty<byte>();
        if (!int.TryParse(lengthText, out var length) || length < 0 || length > maxBodyBytes)
            throw new HttpHeaderException(413, "Request body is too large or has an invalid length");
        if (length == 0)
            return Array.Empty<byte>();

        var body = new byte[length];
        var copied = Math.Min(length, request.Leftover.Length);
        if (copied > 0)
            Array.Copy(request.Leftover, 0, body, 0, copied);
        var total = copied;
        while (total < length)
        {
            var read = await stream.ReadAsync(body.AsMemory(total, length - total), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
                throw new HttpHeaderException(400, "Incomplete request body");
            total += read;
        }
        return body;
    }

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
            return result;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = pair.Split('=', 2);
            try
            {
                var key = Uri.UnescapeDataString(pieces[0].Replace('+', ' '));
                var value = pieces.Length > 1 ? Uri.UnescapeDataString(pieces[1].Replace('+', ' ')) : string.Empty;
                if (key.Length > 0)
                    result[key] = value;
            }
            catch
            {
                // Ignore malformed query fields rather than failing the request thread.
            }
        }
        return result;
    }

    private static (string path, string query) SplitUri(string rawUri)
    {
        var uri = rawUri;
        if (rawUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            rawUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try { uri = new Uri(rawUri).PathAndQuery; } catch { }
        }
        var question = uri.IndexOf('?');
        return question >= 0 ? (uri[..question], uri[(question + 1)..]) : (uri, string.Empty);
    }

    private static bool IsToken(string name)
    {
        if (name.Length == 0)
            return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~'))
                return false;
        }
        return true;
    }
}

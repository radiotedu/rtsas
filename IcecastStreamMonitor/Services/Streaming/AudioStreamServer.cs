using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IcecastStreamMonitor.Models;

namespace IcecastStreamMonitor.Services.Streaming;

public class AudioStreamServer
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, MountPointStream> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _trustedProxies = new(StringComparer.OrdinalIgnoreCase) { "127.0.0.1", "::1", "localhost" };
    private DateTime _serverStartTime = DateTime.UtcNow;

    public int Port { get; private set; } = 11154;
    public string DefaultSourcePassword { get; set; } = "hackme";
    public string Hostname { get; set; } = "stream.radiotedu.com";
    public string AdminUser { get; set; } = "radiotedu";
    public string AdminPassword { get; set; } = "hackme";
    public bool IsRunning { get; private set; }

    // Advanced resilience, webhooks & security
    public RateLimiterService RateLimiter { get; } = new(maxAttempts: 5, windowSeconds: 60);
    public WebhookService? WebhookService { get; set; }
    public int ReconnectGracePeriodSeconds { get; set; } = 15;
    public bool DeadAirDetectionEnabled { get; set; } = true;
    public int DeadAirTimeoutSeconds { get; set; } = 20;

    public event Action<string, string>? OnSourceConnected;
    public event Action<string>? OnSourceDisconnected;
    public event Action<string, string>? OnClientConnected;
    public event Action<string, string>? OnClientDisconnected;

    public void SetTrustedProxies(IEnumerable<string> proxies)
    {
        _trustedProxies.Clear();
        foreach (var p in proxies)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                _trustedProxies.Add(p.Trim());
            }
        }
    }

    public MountPointStream EnsureMount(string mountPath, string password = "", bool enabled = true)
    {
        var cleanPath = NormalizeMountPath(mountPath);
        return _mounts.GetOrAdd(cleanPath, path =>
        {
            var mount = new MountPointStream(path)
            {
                Password = password,
                Enabled = enabled,
                ReconnectGracePeriodSeconds = ReconnectGracePeriodSeconds,
                DeadAirDetectionEnabled = DeadAirDetectionEnabled,
                DeadAirTimeoutSeconds = DeadAirTimeoutSeconds
            };

            // Wire observability & webhook events
            mount.OnTrackChanged += (m, title) =>
            {
                WebhookService?.DispatchEvent("track.changed", new { mount = m, title });
            };
            mount.OnDeadAirDetected += (m, sec) =>
            {
                WebhookService?.DispatchEvent("stream.deadair", new { mount = m, silenceSeconds = sec });
            };
            mount.OnDeadAirRecovered += m =>
            {
                WebhookService?.DispatchEvent("stream.deadair.recovered", new { mount = m });
            };
            mount.OnPeakListenersReached += (m, peak) =>
            {
                WebhookService?.DispatchEvent("listener.peak", new { mount = m, peakListeners = peak });
            };

            return mount;
        });
    }

    public bool RemoveMount(string mountPath)
    {
        var cleanPath = NormalizeMountPath(mountPath);
        if (_mounts.TryRemove(cleanPath, out var mount))
        {
            mount.SetSourceDisconnected();
            return true;
        }
        return false;
    }

    public MountPointStream? GetMount(string mountPath)
    {
        var cleanPath = NormalizeMountPath(mountPath);
        if (_mounts.TryGetValue(cleanPath, out var mount))
        {
            return mount;
        }

        // Try stripped extension (e.g., /lofi.ogg -> /lofi)
        if (cleanPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.EndsWith(".opus", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
        {
            int dot = cleanPath.LastIndexOf('.');
            var stripped = cleanPath.Substring(0, dot);
            if (_mounts.TryGetValue(stripped, out var strippedMount))
            {
                return strippedMount;
            }
        }

        // Try with common extensions (e.g. /lofi -> /lofi.ogg)
        foreach (var ext in new[] { ".ogg", ".opus", ".mp3", ".aac", ".flac" })
        {
            if (_mounts.TryGetValue(cleanPath + ext, out var extMount))
            {
                return extMount;
            }
        }

        return null;
    }

    public IEnumerable<MountPointStream> GetAllMounts() => _mounts.Values;

    public void Start(int port = 11154)
    {
        if (IsRunning) return;

        Port = port;
        _serverStartTime = DateTime.UtcNow;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, Port);
        _listener.Start(500);
        IsRunning = true;

        Task.Run(() => AcceptConnectionsLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        if (!IsRunning) return;

        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        foreach (var mount in _mounts.Values)
        {
            mount.SetSourceDisconnected();
        }
    }

    private async Task AcceptConnectionsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientConnectionAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!IsRunning) break;
            }
        }
    }

    private async Task HandleClientConnectionAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        client.SendTimeout = 3000;
        client.ReceiveTimeout = 3000;

        using var stream = client.GetStream();
        stream.WriteTimeout = 3000;
        stream.ReadTimeout = 3000;

        try
        {
            // Read HTTP request header lines
            var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(requestLine)) return;

            var parts = requestLine.Split(' ', 3);
            if (parts.Length < 2) return;

            var method = parts[0].ToUpperInvariant();
            var rawUri = parts[1];

            // Read all headers
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct)))
            {
                var colonPos = line.IndexOf(':');
                if (colonPos > 0)
                {
                    var key = line.Substring(0, colonPos).Trim();
                    var val = line.Substring(colonPos + 1).Trim();
                    headers[key] = val;
                }
            }

            // Determine actual client IP (honor X-Forwarded-For or X-Real-IP if from trusted proxy)
            var remoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
            var socketIp = remoteEndPoint?.Address.ToString() ?? "127.0.0.1";
            var clientIp = ResolveClientIp(socketIp, headers);
            var userAgent = headers.TryGetValue("User-Agent", out var ua) ? ua : "Generic Player";

            // 1. DJ Audio Ingest (SOURCE or PUT)
            if (method == "SOURCE" || method == "PUT")
            {
                await HandleSourceIngestAsync(rawUri, headers, stream, clientIp, userAgent, ct);
                return;
            }

            // 2. Prometheus Metrics (/metrics)
            if (rawUri.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase))
            {
                await SendPrometheusMetricsAsync(stream);
                return;
            }

            // 3. Icecast 2 Compatible Status JSON (/status-json.xsl, /stats.json)
            if (rawUri.StartsWith("/status-json.xsl", StringComparison.OrdinalIgnoreCase) ||
                rawUri.StartsWith("/stats.json", StringComparison.OrdinalIgnoreCase))
            {
                await SendJsonStatsResponseAsync(stream);
                return;
            }

            // 4. Icecast 2 Compatible Admin XML Stats (/admin/stats.xml, /stats)
            if (rawUri.StartsWith("/admin/stats.xml", StringComparison.OrdinalIgnoreCase) ||
                rawUri.StartsWith("/stats", StringComparison.OrdinalIgnoreCase))
            {
                await SendXmlStatsResponseAsync(stream);
                return;
            }

            // 5. Admin Dynamic Metadata Update (/admin/metadata)
            if (rawUri.StartsWith("/admin/metadata", StringComparison.OrdinalIgnoreCase))
            {
                await HandleMetadataUpdateAsync(rawUri, headers, stream);
                return;
            }

            // 6. Admin Connected Listener List (/admin/listclients)
            if (rawUri.StartsWith("/admin/listclients", StringComparison.OrdinalIgnoreCase))
            {
                await HandleListClientsAsync(rawUri, stream);
                return;
            }

            // 7. Admin Kill / Kick Client (/admin/killclient)
            if (rawUri.StartsWith("/admin/killclient", StringComparison.OrdinalIgnoreCase))
            {
                await HandleKillClientAsync(rawUri, stream);
                return;
            }

            // 8. Embedded Modern Web Dashboard (GET / or GET /index.html)
            if ((method == "GET" || method == "HEAD") && (rawUri == "/" || rawUri.StartsWith("/index.html", StringComparison.OrdinalIgnoreCase)))
            {
                await SendWebDashboardAsync(stream);
                return;
            }

            // 9. Listener Audio Playback (GET /mount or GET /mount.mp3)
            if (method == "GET" || method == "HEAD")
            {
                await HandleListenerPlaybackAsync(rawUri, headers, stream, clientIp, userAgent, method == "HEAD", ct);
                return;
            }

            // Fallback: 404
            await SendHttpResponseAsync(stream, 404, "Not Found", "text/plain", "404 Endpoint Not Found\r\n");
        }
        catch
        {
            // Connection closed
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private string ResolveClientIp(string socketIp, Dictionary<string, string> headers)
    {
        if (_trustedProxies.Contains(socketIp))
        {
            if (headers.TryGetValue("X-Forwarded-For", out var xff) && !string.IsNullOrWhiteSpace(xff))
            {
                var firstIp = xff.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(firstIp)) return firstIp;
            }
            if (headers.TryGetValue("X-Real-IP", out var xrip) && !string.IsNullOrWhiteSpace(xrip))
            {
                return xrip.Trim();
            }
        }
        return socketIp;
    }

    private async Task HandleSourceIngestAsync(string rawUri, Dictionary<string, string> headers, NetworkStream stream, string clientIp, string userAgent, CancellationToken ct)
    {
        // Rate-limit check against brute-force password guessing
        if (RateLimiter.IsBlocked(clientIp))
        {
            await SendHttpResponseAsync(stream, 429, "Too Many Requests", "text/plain", "429 Too Many Requests: IP temporarily blocked due to repeated failed authentication attempts.\r\n");
            return;
        }

        var mountPath = NormalizeMountPath(rawUri);
        var mount = GetMount(mountPath) ?? EnsureMount(mountPath);

        // Authenticate DJ Source
        if (!AuthenticateSource(headers, mount))
        {
            RateLimiter.RecordFailure(clientIp);
            await SendHttpResponseAsync(stream, 401, "Unauthorized", "text/plain", "401 Unauthorized: Invalid Source Password\r\n");
            return;
        }

        RateLimiter.RecordSuccess(clientIp);

        // Extract broadcast parameters
        var contentType = headers.TryGetValue("Content-Type", out var ctHeader) && !string.IsNullOrWhiteSpace(ctHeader)
            ? ctHeader
            : (mountPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ? "audio/ogg" : (mountPath.EndsWith(".opus", StringComparison.OrdinalIgnoreCase) ? "audio/opus" : "audio/mpeg"));

        int bitrate = 320;
        if (headers.TryGetValue("ice-bitrate", out var brStr) && int.TryParse(brStr, out var br)) bitrate = br;
        else if (headers.TryGetValue("icy-br", out var icyBr) && int.TryParse(icyBr, out var ibr)) bitrate = ibr;

        var streamName = headers.TryGetValue("ice-name", out var iname) ? iname : (headers.TryGetValue("icy-name", out var yname) ? yname : mount.StreamName);
        var streamGenre = headers.TryGetValue("ice-genre", out var igenre) ? igenre : (headers.TryGetValue("icy-genre", out var ygenre) ? ygenre : mount.StreamGenre);
        var streamDesc = headers.TryGetValue("ice-description", out var idesc) ? idesc : mount.StreamDescription;

        mount.StreamDescription = streamDesc;
        mount.SetSourceConnected(clientIp, userAgent, contentType, bitrate, streamName, streamGenre);
        OnSourceConnected?.Invoke(mount.MountPath, clientIp);

        WebhookService?.DispatchEvent("source.connected", new
        {
            mount = mount.MountPath,
            clientIp,
            userAgent,
            bitrate,
            streamName
        });

        // Send Icecast 2 handshake OK
        var okResponse = Encoding.Latin1.GetBytes("HTTP/1.0 200 OK\r\nServer: RTSAS/1.1\r\nConnection: Keep-Alive\r\n\r\n");
        await stream.WriteAsync(okResponse, 0, okResponse.Length, ct);

        // Read audio payload chunks continuously
        var buffer = new byte[16384];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (bytesRead <= 0) break;

                mount.WriteAudioChunk(buffer, 0, bytesRead);
            }
        }
        catch
        {
            // DJ dropped
        }
        finally
        {
            mount.SetSourceDisconnected();
            OnSourceDisconnected?.Invoke(mountPath);
            WebhookService?.DispatchEvent("source.disconnected", new { mount = mountPath });
        }
    }

    private bool AuthenticateSource(Dictionary<string, string> headers, MountPointStream mount)
    {
        var targetPass = !string.IsNullOrEmpty(mount.Password) ? mount.Password : DefaultSourcePassword;

        // Check ice-password header
        if (headers.TryGetValue("ice-password", out var icePass) && icePass == targetPass)
        {
            return true;
        }

        // Check Basic Authorization header
        if (headers.TryGetValue("Authorization", out var auth) && auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var base64 = auth.Substring(6).Trim();
                var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                var parts = credentials.Split(':', 2);
                var pass = parts.Length > 1 ? parts[1] : parts[0];
                if (pass == targetPass || pass == AdminPassword)
                {
                    return true;
                }
            }
            catch { }
        }

        return false;
    }

    private async Task HandleListenerPlaybackAsync(string rawUri, Dictionary<string, string> headers, NetworkStream stream, string clientIp, string userAgent, bool isHead, CancellationToken ct)
    {
        var mount = GetMount(rawUri);

        if (mount == null || (!mount.IsOnline && !mount.IsInGracePeriod))
        {
            await SendHttpResponseAsync(stream, 404, "Mount Not Found", "text/plain", "404 Mount Offline or Not Found\r\n");
            return;
        }

        bool supportsIcy = !mount.IsOggStream && headers.TryGetValue("Icy-MetaData", out var icyVal) && icyVal == "1";

        var sb = new StringBuilder();
        sb.Append("HTTP/1.0 200 OK\r\n");
        sb.Append($"Content-Type: {mount.ContentType}\r\n");
        sb.Append("Server: RADIOTEDU Stream Audio Server/1.1.0 (Icecast 2 Compatible)\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Pragma: no-cache\r\n");
        sb.Append("Cache-Control: no-cache, no-store, no-transform, must-revalidate, max-age=0\r\n");
        sb.Append("Expires: 0\r\n");
        sb.Append("Accept-Ranges: none\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
        sb.Append("Access-Control-Expose-Headers: *\r\n");
        sb.Append($"icy-name: {mount.StreamName}\r\n");
        sb.Append($"icy-genre: {mount.StreamGenre}\r\n");
        sb.Append($"icy-br: {mount.BitRateKbps}\r\n");
        sb.Append($"icy-description: {mount.StreamDescription}\r\n");
        sb.Append("icy-pub: 1\r\n");

        if (supportsIcy)
        {
            sb.Append($"icy-metaint: {IcyMetadataInjector.DefaultMetaInterval}\r\n");
        }
        sb.Append("\r\n");

        var headerBytes = Encoding.Latin1.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);

        // If this is a HEAD request or automated health check / verifier bot, do NOT register as permanent listener
        if (isHead || IsMonitoringProbe(userAgent))
        {
            return;
        }

        var client = mount.RegisterClient(clientIp, userAgent, supportsIcy, stream);
        OnClientConnected?.Invoke(mount.MountPath, clientIp);

        // Keep connection open and wait until disconnected or cancelled
        try
        {
            await Task.Delay(Timeout.Infinite, client.Cts.Token);
        }
        catch
        {
            // Disconnected
        }
        finally
        {
            mount.RemoveClient(client.Id);
            OnClientDisconnected?.Invoke(mount.MountPath, clientIp);
        }
    }

    private static bool IsMonitoringProbe(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return false;
        return userAgent.Contains("verifier", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("healthcheck", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("uptime", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("probe", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("ping", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Go-http-client", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("curl", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Wget", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SendPrometheusMetricsAsync(NetworkStream stream)
    {
        var uptimeSeconds = (long)(DateTime.UtcNow - _serverStartTime).TotalSeconds;
        var sb = new StringBuilder();

        sb.AppendLine("# HELP rtsas_server_uptime_seconds Total runtime of RTSAS streaming server in seconds");
        sb.AppendLine("# TYPE rtsas_server_uptime_seconds gauge");
        sb.AppendLine($"rtsas_server_uptime_seconds {uptimeSeconds}");
        sb.AppendLine();

        sb.AppendLine("# HELP rtsas_stream_online Indicates whether the stream mount is actively receiving audio (1) or offline (0)");
        sb.AppendLine("# TYPE rtsas_stream_online gauge");
        foreach (var mount in _mounts.Values)
        {
            sb.AppendLine($"rtsas_stream_online{{mount=\"{mount.MountPath}\"}} {(mount.IsOnline ? 1 : 0)}");
        }
        sb.AppendLine();

        sb.AppendLine("# HELP rtsas_stream_listeners Current concurrent listeners connected to this mount");
        sb.AppendLine("# TYPE rtsas_stream_listeners gauge");
        foreach (var mount in _mounts.Values)
        {
            sb.AppendLine($"rtsas_stream_listeners{{mount=\"{mount.MountPath}\"}} {mount.ConcurrentListeners}");
        }
        sb.AppendLine();

        sb.AppendLine("# HELP rtsas_stream_peak_listeners Peak concurrent listeners recorded on this mount");
        sb.AppendLine("# TYPE rtsas_stream_peak_listeners counter");
        foreach (var mount in _mounts.Values)
        {
            sb.AppendLine($"rtsas_stream_peak_listeners{{mount=\"{mount.MountPath}\"}} {mount.PeakListeners}");
        }
        sb.AppendLine();

        sb.AppendLine("# HELP rtsas_stream_bytes_transferred_total Total audio payload bytes delivered to listeners");
        sb.AppendLine("# TYPE rtsas_stream_bytes_transferred_total counter");
        foreach (var mount in _mounts.Values)
        {
            sb.AppendLine($"rtsas_stream_bytes_transferred_total{{mount=\"{mount.MountPath}\"}} {mount.TotalBytesTransferred}");
        }
        sb.AppendLine();

        sb.AppendLine("# HELP rtsas_stream_bitrate_kbps Ingest stream bitrate in kbps");
        sb.AppendLine("# TYPE rtsas_stream_bitrate_kbps gauge");
        foreach (var mount in _mounts.Values)
        {
            sb.AppendLine($"rtsas_stream_bitrate_kbps{{mount=\"{mount.MountPath}\"}} {mount.BitRateKbps}");
        }
        sb.AppendLine();

        await SendHttpResponseAsync(stream, 200, "OK", "text/plain; version=0.0.4; charset=utf-8", sb.ToString());
    }

    private async Task SendWebDashboardAsync(NetworkStream stream)
    {
        var onlineCount = _mounts.Values.Count(m => m.IsOnline);
        var totalListeners = _mounts.Values.Sum(m => m.ConcurrentListeners);
        var uptime = DateTime.UtcNow - _serverStartTime;
        var uptimeStr = $"{(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">");
        sb.AppendLine("  <title>RTSAS — RadioTEDU Stream Application Suite</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root { --bg: #0f172a; --card: #1e293b; --text: #f8fafc; --muted: #94a3b8; --accent: #38bdf8; --green: #22c55e; --border: #334155; }");
        sb.AppendLine("    body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, Helvetica, Arial, sans-serif; background: var(--bg); color: var(--text); padding: 2rem; }");
        sb.AppendLine("    .container { max-width: 1000px; margin: 0 auto; }");
        sb.AppendLine("    .header { display: flex; justify-content: space-between; align-items: center; border-bottom: 1px solid var(--border); padding-bottom: 1.5rem; margin-bottom: 2rem; }");
        sb.AppendLine("    .header h1 { margin: 0; font-size: 1.6rem; color: var(--accent); }");
        sb.AppendLine("    .header p { margin: 0.25rem 0 0; color: var(--muted); font-size: 0.9rem; }");
        sb.AppendLine("    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 1rem; margin-bottom: 2rem; }");
        sb.AppendLine("    .stat-card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 1.25rem; }");
        sb.AppendLine("    .stat-label { font-size: 0.8rem; text-transform: uppercase; letter-spacing: 0.05em; color: var(--muted); }");
        sb.AppendLine("    .stat-val { font-size: 1.8rem; font-weight: bold; margin-top: 0.5rem; color: var(--text); }");
        sb.AppendLine("    .table-container { background: var(--card); border: 1px solid var(--border); border-radius: 8px; overflow: hidden; }");
        sb.AppendLine("    table { width: 100%; border-collapse: collapse; text-align: left; }");
        sb.AppendLine("    th, td { padding: 1rem; border-bottom: 1px solid var(--border); }");
        sb.AppendLine("    th { background: #162032; font-size: 0.85rem; color: var(--muted); font-weight: 600; text-transform: uppercase; }");
        sb.AppendLine("    .badge-online { background: #166534; color: #86efac; padding: 0.2rem 0.6rem; border-radius: 9999px; font-size: 0.75rem; font-weight: 600; }");
        sb.AppendLine("    .badge-offline { background: #451a1a; color: #fca5a5; padding: 0.2rem 0.6rem; border-radius: 9999px; font-size: 0.75rem; font-weight: 600; }");
        sb.AppendLine("    a { color: var(--accent); text-decoration: none; font-weight: 500; }");
        sb.AppendLine("    a:hover { text-decoration: underline; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <div class=\"container\">");
        sb.AppendLine("    <div class=\"header\">");
        sb.AppendLine("      <div>");
        sb.AppendLine("        <h1>RTSAS Station Dashboard</h1>");
        sb.AppendLine("        <p>RadioTEDU High-Performance Audio Streaming Engine</p>");
        sb.AppendLine("      </div>");
        sb.AppendLine("      <div>");
        sb.AppendLine($"        <span class=\"badge-online\">SERVER ONLINE : {Port}</span>");
        sb.AppendLine("      </div>");
        sb.AppendLine("    </div>");

        sb.AppendLine("    <div class=\"grid\">");
        sb.AppendLine($"      <div class=\"stat-card\"><div class=\"stat-label\">Active Streams</div><div class=\"stat-val\">{onlineCount} / {_mounts.Count}</div></div>");
        sb.AppendLine($"      <div class=\"stat-card\"><div class=\"stat-label\">Connected Listeners</div><div class=\"stat-val\">{totalListeners}</div></div>");
        sb.AppendLine($"      <div class=\"stat-card\"><div class=\"stat-label\">Server Uptime</div><div class=\"stat-val\">{uptimeStr}</div></div>");
        sb.AppendLine("    </div>");

        sb.AppendLine("    <div class=\"table-container\">");
        sb.AppendLine("      <table>");
        sb.AppendLine("        <thead>");
        sb.AppendLine("          <tr>");
        sb.AppendLine("            <th>Mount Point</th>");
        sb.AppendLine("            <th>Status</th>");
        sb.AppendLine("            <th>Listeners</th>");
        sb.AppendLine("            <th>Bitrate</th>");
        sb.AppendLine("            <th>Now Playing</th>");
        sb.AppendLine("            <th>Audio Format</th>");
        sb.AppendLine("          </tr>");
        sb.AppendLine("        </thead>");
        sb.AppendLine("        <tbody>");

        if (_mounts.IsEmpty)
        {
            sb.AppendLine("          <tr><td colspan=\"6\" style=\"text-align: center; color: var(--muted);\">No broadcast mounts configured yet.</td></tr>");
        }
        else
        {
            foreach (var m in _mounts.Values)
            {
                var badge = m.IsOnline ? "<span class=\"badge-online\">ONLINE</span>" : (m.IsInGracePeriod ? "<span class=\"badge-online\" style=\"background: #854d0e; color: #fde047;\">GRACE PERIOD</span>" : "<span class=\"badge-offline\">OFFLINE</span>");
                var safeMount = System.Net.WebUtility.HtmlEncode(m.MountPath);
                var safeTitle = System.Net.WebUtility.HtmlEncode(m.StreamTitle);
                var safeContentType = System.Net.WebUtility.HtmlEncode(m.ContentType);
                sb.AppendLine("          <tr>");
                sb.AppendLine($"            <td><a href=\"{safeMount}\" target=\"_blank\">{safeMount}</a></td>");
                sb.AppendLine($"            <td>{badge}</td>");
                sb.AppendLine($"            <td>{m.ConcurrentListeners} (Peak: {m.PeakListeners})</td>");
                sb.AppendLine($"            <td>{m.BitRateKbps} kbps</td>");
                sb.AppendLine($"            <td>{safeTitle}</td>");
                sb.AppendLine($"            <td>{safeContentType}</td>");
                sb.AppendLine("          </tr>");
            }
        }

        sb.AppendLine("        </tbody>");
        sb.AppendLine("      </table>");
        sb.AppendLine("    </div>");

        sb.AppendLine("    <div style=\"margin-top: 1.5rem; text-align: center; font-size: 0.85rem; color: var(--muted);\">");
        sb.AppendLine("      Endpoints: <a href=\"/status-json.xsl\">/status-json.xsl</a> &bull; <a href=\"/admin/stats.xml\">/admin/stats.xml</a> &bull; <a href=\"/metrics\">/metrics (Prometheus)</a>");
        sb.AppendLine("    </div>");

        sb.AppendLine("  </div>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        await SendHttpResponseAsync(stream, 200, "OK", "text/html", sb.ToString());
    }

    private async Task SendJsonStatsResponseAsync(NetworkStream stream)
    {
        var sources = _mounts.Values.Where(m => m.IsOnline).Select(m => new
        {
            listenurl = $"https://{Hostname}{m.MountPath}",
            listeners = m.ConcurrentListeners,
            listener_peak = m.PeakListeners,
            bitrate = m.BitRateKbps,
            title = m.StreamTitle,
            genre = m.StreamGenre,
            server_name = m.StreamName,
            server_description = m.StreamDescription,
            server_type = m.ContentType,
            stream_start = m.SourceConnectedAt?.ToString("s") ?? "",
            total_bytes = m.TotalBytesTransferred
        }).ToList();

        var jsonObj = new
        {
            icestats = new
            {
                admin = $"{AdminUser}@{Hostname}",
                host = Hostname,
                location = "RadioTEDU Cloud",
                server_id = "RTSAS/1.1 (Icecast 2.4.4 Compatible)",
                server_start = _serverStartTime.ToString("s"),
                source = sources.Count == 1 ? (object)sources[0] : sources
            }
        };

        var json = JsonSerializer.Serialize(jsonObj, new JsonSerializerOptions { WriteIndented = true });
        await SendHttpResponseAsync(stream, 200, "OK", "application/json", json);
    }

    private async Task SendXmlStatsResponseAsync(NetworkStream stream)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<icestats>");
        sb.AppendLine($"  <admin>{AdminUser}@{Hostname}</admin>");
        sb.AppendLine($"  <host>{Hostname}</host>");
        sb.AppendLine($"  <location>RadioTEDU Cloud</location>");
        sb.AppendLine($"  <server_id>RTSAS/1.1 (Icecast 2.4.4)</server_id>");

        foreach (var m in _mounts.Values.Where(m => m.IsOnline))
        {
            sb.AppendLine($"  <source mount=\"{m.MountPath}\">");
            sb.AppendLine($"    <listeners>{m.ConcurrentListeners}</listeners>");
            sb.AppendLine($"    <listener_peak>{m.PeakListeners}</listener_peak>");
            sb.AppendLine($"    <bitrate>{m.BitRateKbps}</bitrate>");
            sb.AppendLine($"    <title>{System.Security.SecurityElement.Escape(m.StreamTitle)}</title>");
            sb.AppendLine($"    <genre>{System.Security.SecurityElement.Escape(m.StreamGenre)}</genre>");
            sb.AppendLine($"    <server_name>{System.Security.SecurityElement.Escape(m.StreamName)}</server_name>");
            sb.AppendLine($"    <server_type>{m.ContentType}</server_type>");
            sb.AppendLine($"  </source>");
        }

        sb.AppendLine("</icestats>");
        await SendHttpResponseAsync(stream, 200, "OK", "application/xml", sb.ToString());
    }

    private async Task HandleMetadataUpdateAsync(string rawUri, Dictionary<string, string> headers, NetworkStream stream)
    {
        // /admin/metadata?mount=/lofi&mode=updinfo&song=Artist%20-%20Title
        var query = ParseQueryString(rawUri);
        if (query.TryGetValue("mount", out var mountPath) && query.TryGetValue("song", out var song))
        {
            var mount = GetMount(mountPath);
            if (mount != null)
            {
                mount.UpdateTitle(song);
                await SendHttpResponseAsync(stream, 200, "OK", "text/plain", "Metadata updated successfully\r\n");
                return;
            }
        }

        await SendHttpResponseAsync(stream, 400, "Bad Request", "text/plain", "Missing mount or song parameter\r\n");
    }

    private async Task HandleListClientsAsync(string rawUri, NetworkStream stream)
    {
        var query = ParseQueryString(rawUri);
        if (query.TryGetValue("mount", out var mountPath))
        {
            var mount = GetMount(mountPath);
            if (mount != null)
            {
                var listeners = mount.GetConnectedListeners();
                var json = JsonSerializer.Serialize(listeners, new JsonSerializerOptions { WriteIndented = true });
                await SendHttpResponseAsync(stream, 200, "OK", "application/json", json);
                return;
            }
        }

        await SendHttpResponseAsync(stream, 404, "Not Found", "text/plain", "Mount not found\r\n");
    }

    private async Task HandleKillClientAsync(string rawUri, NetworkStream stream)
    {
        var query = ParseQueryString(rawUri);
        if (query.TryGetValue("id", out var idStr) && long.TryParse(idStr, out var clientId))
        {
            foreach (var mount in _mounts.Values)
            {
                if (mount.KickClient(clientId))
                {
                    await SendHttpResponseAsync(stream, 200, "OK", "text/plain", "Client disconnected\r\n");
                    return;
                }
            }
        }

        await SendHttpResponseAsync(stream, 404, "Not Found", "text/plain", "Client ID not found\r\n");
    }

    private static async Task SendHttpResponseAsync(NetworkStream stream, int statusCode, string reason, string contentType, string body)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headers = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                      $"Content-Type: {contentType}; charset=utf-8\r\n" +
                      $"Content-Length: {bodyBytes.Length}\r\n" +
                      "Access-Control-Allow-Origin: *\r\n" +
                      "Connection: close\r\n\r\n";

        var headerBytes = Encoding.Latin1.GetBytes(headers);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
        await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length);
    }

    private static string NormalizeMountPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/live";
        var clean = path.Trim().Split('?')[0];
        return clean.StartsWith('/') ? clean : "/" + clean;
    }

    private static Dictionary<string, string> ParseQueryString(string rawUri)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int q = rawUri.IndexOf('?');
        if (q < 0 || q >= rawUri.Length - 1) return dict;

        var query = rawUri.Substring(q + 1);
        var pairs = query.Split('&');
        foreach (var pair in pairs)
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2)
            {
                dict[Uri.UnescapeDataString(kv[0])] = Uri.UnescapeDataString(kv[1]);
            }
        }
        return dict;
    }
}

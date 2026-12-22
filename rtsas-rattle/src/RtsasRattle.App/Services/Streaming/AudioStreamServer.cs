using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services.Streaming;

/// <summary>
/// RTSAS-compatible ingest and listener streaming server. Listener output is
/// isolated per connection (bounded queue + writer task), source sessions are
/// generation-guarded, headers are size/time limited, and every connection
/// failure is contained to its own socket.
/// </summary>
public sealed class AudioStreamServer : IDisposable
{
    private readonly RattleDecisions _rattle;
    private readonly ConcurrentDictionary<string, MountPointStream> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private volatile string[] _trustedProxies = { "127.0.0.1", "::1", "localhost" };
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public AudioStreamServer(RattleDecisions rattle) => _rattle = rattle;

    public int Port { get; private set; } = 11154;
    public string DefaultSourcePassword { get; set; } = "hackme";
    public string Hostname { get; set; } = "stream.radiotedu.com";
    public string PublicProtocol { get; set; } = "https";
    public string AdminUser { get; set; } = "radiotedu";
    public string AdminPassword { get; set; } = "hackme";
    public int MaxListenersPerMount { get; set; } = 2000;
    public bool IsRunning { get; private set; }
    public DateTime StartedAtUtc { get; private set; } = DateTime.UtcNow;
    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public event Action<string, string>? OnSourceConnected;
    public event Action<string>? OnSourceDisconnected;
    public event Action<string, string>? OnClientConnected;
    public event Action<string, string>? OnClientDisconnected;
    public event Action<string>? OnServerError;

    public void SetTrustedProxies(IEnumerable<string> proxies)
    {
        _trustedProxies = proxies
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private string? TryNormalizeMount(string? raw)
    {
        if (raw == null)
            return null;
        try { return _rattle.NormalizeMount(raw); }
        catch (RattleRuleException) { return null; }
        catch
        {
            try { return RattleReference.NormalizeMount(raw); }
            catch { return null; }
        }
    }

    public MountPointStream EnsureMount(string mountPath, string password = "", bool enabled = true)
    {
        var cleanPath = TryNormalizeMount(mountPath)
            ?? throw new ArgumentException("Invalid mount path", nameof(mountPath));
        var mount = _mounts.GetOrAdd(cleanPath, path => new MountPointStream(path, _rattle));
        mount.Password = password ?? string.Empty;
        mount.Enabled = enabled;
        return mount;
    }

    public bool RemoveMount(string mountPath)
    {
        var cleanPath = TryNormalizeMount(mountPath);
        if (cleanPath == null || !_mounts.TryRemove(cleanPath, out var mount))
            return false;
        var wasOnline = mount.IsOnline;
        mount.StopAll();
        if (wasOnline)
            RaiseDisconnected(mount.MountPath);
        return true;
    }

    public MountPointStream? GetMount(string? mountPath)
    {
        var cleanPath = TryNormalizeMount(mountPath);
        if (cleanPath == null)
            return null;
        if (_mounts.TryGetValue(cleanPath, out var exact))
            return exact;
        foreach (var mount in _mounts.Values)
        {
            try
            {
                if (_rattle.MountAlias(cleanPath, mount.MountPath))
                    return mount;
            }
            catch
            {
                if (RattleReference.MountAlias(cleanPath, mount.MountPath))
                    return mount;
            }
        }
        return null;
    }

    public List<MountPointStream> GetAllMounts() => _mounts.Values.ToList();

    public void Start(int port = 11154)
    {
        if (IsRunning)
            return;
        if (port < 1 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535");
        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Any, port);
        try
        {
            listener.Start(512);
        }
        catch (Exception ex)
        {
            listener.Stop();
            cts.Dispose();
            throw new InvalidOperationException($"Could not bind streaming port {port}: {ex.Message}", ex);
        }
        _cts = cts;
        _listener = listener;
        Port = port;
        StartedAtUtc = DateTime.UtcNow;
        IsRunning = true;
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
    }

    public void Stop()
    {
        if (!IsRunning)
            return;
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var mount in _mounts.Values)
            mount.StopAll();
        try { _acceptTask?.Wait(1500); } catch { }
        try { _cts?.Dispose(); } catch { }
        _acceptTask = null;
        _cts = null;
        _listener = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested || !IsRunning)
                    break;
                RaiseServerError($"Accept error: {ex.Message}");
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                    break;
                RaiseServerError($"Accept loop error: {ex.Message}");
                break;
            }
            _ = HandleClientSafeAsync(client, ct);
        }
    }

    private async Task HandleClientSafeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            await HandleClientAsync(client, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            RaiseServerError($"Client handler error: {ex.Message}");
        }
        finally
        {
            try { client.Dispose(); } catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        HttpRequestData? request;
        try
        {
            request = await HttpRequestReader.ReadAsync(stream, ct, HeaderTimeout).ConfigureAwait(false);
        }
        catch (HttpHeaderException ex)
        {
            await TrySendTextAsync(stream, ex.StatusCode, ReasonPhrase(ex.StatusCode), ex.Message, ct).ConfigureAwait(false);
            return;
        }
        if (request == null)
            return;

        var method = request.Method;
        var path = request.RawPath;
        if (method == "OPTIONS")
        {
            await SendResponseAsync(stream, 204, "No Content", "text/plain", string.Empty, ct, allowCors: true,
                extraHeaders: new[] { "Access-Control-Allow-Headers: Content-Type, Authorization, Icy-MetaData" }).ConfigureAwait(false);
            return;
        }

        if (method is "SOURCE" or "PUT")
        {
            await HandleSourceIngestAsync(request, stream, client, ct).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/status-json.xsl", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/stats.json", StringComparison.OrdinalIgnoreCase))
        {
            await SendJsonStatsResponseAsync(stream, ct).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/admin/stats.xml", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/stats", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/stats.xml", StringComparison.OrdinalIgnoreCase))
        {
            await SendXmlStatsResponseAsync(stream, ct).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/admin/metadata", StringComparison.OrdinalIgnoreCase))
        {
            await HandleMetadataUpdateAsync(request, stream, ct).ConfigureAwait(false);
            return;
        }
        if (path.StartsWith("/admin/listclients", StringComparison.OrdinalIgnoreCase))
        {
            await HandleListClientsAsync(request, stream, ct).ConfigureAwait(false);
            return;
        }
        if (path.StartsWith("/admin/killclient", StringComparison.OrdinalIgnoreCase))
        {
            await HandleKillClientAsync(request, stream, ct).ConfigureAwait(false);
            return;
        }
        if (method is "GET" or "HEAD")
        {
            await HandleListenerPlaybackAsync(request, stream, client, ct).ConfigureAwait(false);
            return;
        }

        await TrySendTextAsync(stream, 404, "Not Found", "404 Endpoint Not Found\r\n", ct).ConfigureAwait(false);
    }

    private string ResolveSocketIp(TcpClient client)
    {
        try
        {
            return (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    private string ResolveClientIp(string socketIp, HttpRequestData request, string userAgent)
    {
        request.Headers.TryGetValue("X-Forwarded-For", out var forwardedFor);
        request.Headers.TryGetValue("X-Real-IP", out var realIp);
        try
        {
            return _rattle.DecideListener(socketIp, _trustedProxies, forwardedFor ?? string.Empty, realIp ?? string.Empty,
                userAgent, false, 0, 0).ResolvedIp;
        }
        catch
        {
            return RattleReference.ResolveClientIp(socketIp, string.Join(",", _trustedProxies), forwardedFor ?? string.Empty, realIp ?? string.Empty);
        }
    }

    private bool AuthenticateSource(HttpRequestData request, MountPointStream mount)
    {
        var target = !string.IsNullOrEmpty(mount.Password) ? mount.Password : DefaultSourcePassword;
        if (request.Headers.TryGetValue("ice-password", out var icePassword) &&
            SecurityHelper.FixedTimeEquals(icePassword, target))
            return true;

        if (!request.Headers.TryGetValue("Authorization", out var auth) ||
            !auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim()));
            var colon = credentials.IndexOf(':');
            var password = colon >= 0 ? credentials[(colon + 1)..] : credentials;
            if (target.Length > 0 && SecurityHelper.FixedTimeEquals(password, target))
                return true;
            return AdminPassword.Length > 0 && SecurityHelper.FixedTimeEquals(password, AdminPassword);
        }
        catch
        {
            return false;
        }
    }

    private bool IsAdminAuthorized(HttpRequestData request)
    {
        if (AdminPassword.Length == 0)
            return false;
        if (!request.Headers.TryGetValue("Authorization", out var auth) ||
            !auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim()));
            var colon = credentials.IndexOf(':');
            var password = colon >= 0 ? credentials[(colon + 1)..] : credentials;
            return SecurityHelper.FixedTimeEquals(password, AdminPassword);
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleSourceIngestAsync(HttpRequestData request, NetworkStream stream, TcpClient tcpClient, CancellationToken ct)
    {
        var mountPath = TryNormalizeMount(request.RawPath);
        if (mountPath == null)
        {
            await TrySendTextAsync(stream, 400, "Bad Request", "Invalid mount path\r\n", ct).ConfigureAwait(false);
            return;
        }
        var mount = GetMount(mountPath) ?? EnsureMount(mountPath, DefaultSourcePassword);
        if (!AuthenticateSource(request, mount))
        {
            await SendResponseAsync(stream, 401, "Unauthorized", "text/plain",
                "401 Unauthorized: Invalid Source Password\r\n", ct, allowCors: false,
                extraHeaders: new[] { "WWW-Authenticate: Basic realm=\"RTSAS Source\"" }).ConfigureAwait(false);
            return;
        }

        var socketIp = ResolveSocketIp(tcpClient);
        request.Headers.TryGetValue("User-Agent", out var userAgent);
        userAgent ??= "Encoder";
        var clientIp = ResolveClientIp(socketIp, request, userAgent);
        request.Headers.TryGetValue("Content-Type", out var contentType);
        request.Headers.TryGetValue("ice-audio-info", out var audioInfo);
        audioInfo ??= request.Headers.TryGetValue("icy-audio-info", out var icyAudioInfo) ? icyAudioInfo : string.Empty;

        var bitrate = 0;
        if (request.Headers.TryGetValue("ice-bitrate", out var iceBitrate) ||
            request.Headers.TryGetValue("icy-br", out iceBitrate))
        {
            try { bitrate = _rattle.ParseBitrate(iceBitrate); }
            catch { bitrate = RattleReference.ParseBitrate(iceBitrate); }
        }
        if (bitrate <= 0 && audioInfo.Length > 0)
        {
            try { bitrate = _rattle.ParseAudioInfo(audioInfo).bitrate; }
            catch { bitrate = RattleReference.ParseAudioInfo(audioInfo).bitrate; }
        }
        if (bitrate <= 0)
            bitrate = 320;

        request.Headers.TryGetValue("ice-name", out var name);
        if (string.IsNullOrWhiteSpace(name)) request.Headers.TryGetValue("icy-name", out name);
        request.Headers.TryGetValue("ice-genre", out var genre);
        if (string.IsNullOrWhiteSpace(genre)) request.Headers.TryGetValue("icy-genre", out genre);
        request.Headers.TryGetValue("ice-description", out var description);

        var session = mount.BeginSource(clientIp, userAgent, contentType ?? string.Empty, bitrate,
            name ?? string.Empty, genre ?? string.Empty, description ?? string.Empty, audioInfo, out var replaced);
        if (replaced != null)
            RaiseSourceConnected(mount.MountPath, clientIp);

        if (request.Headers.TryGetValue("Expect", out var expect) && expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var continueBytes = Encoding.Latin1.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(continueBytes, ct).ConfigureAwait(false);
        }

        var handshake = Encoding.Latin1.GetBytes("HTTP/1.0 200 OK\r\nServer: RTSAS-Rattle/1.0\r\nConnection: Keep-Alive\r\n\r\n");
        await stream.WriteAsync(handshake, ct).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Cts.Token);
        var token = linked.Token;
        try
        {
            if (request.Leftover.Length > 0 && !mount.PublishAudio(session, request.Leftover))
                return;

            var buffer = new byte[16384];
            while (!token.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (read <= 0)
                    break;
                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                if (!mount.PublishAudio(session, chunk))
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        finally
        {
            if (mount.EndSource(session))
                RaiseDisconnected(mount.MountPath);
        }
    }

    private async Task HandleListenerPlaybackAsync(HttpRequestData request, NetworkStream stream, TcpClient tcpClient, CancellationToken ct)
    {
        var mount = GetMount(request.RawPath);
        if (mount == null || !mount.IsOnline)
        {
            await TrySendTextAsync(stream, 404, "Mount Not Found", "404 Mount Offline or Not Found\r\n", ct).ConfigureAwait(false);
            return;
        }

        var socketIp = ResolveSocketIp(tcpClient);
        request.Headers.TryGetValue("User-Agent", out var userAgent);
        userAgent ??= "Generic Audio Player";
        request.Headers.TryGetValue("X-Forwarded-For", out var forwardedFor);
        request.Headers.TryGetValue("X-Real-IP", out var realIp);
        var isHead = request.Method == "HEAD";
        ListenerDecision decision;
        try
        {
            decision = _rattle.DecideListener(socketIp, _trustedProxies, forwardedFor ?? string.Empty, realIp ?? string.Empty,
                userAgent, isHead, mount.ConcurrentListeners, MaxListenersPerMount);
        }
        catch
        {
            decision = RattleReference.DecideListener(socketIp, string.Join(",", _trustedProxies),
                forwardedFor ?? string.Empty, realIp ?? string.Empty, userAgent, isHead,
                mount.ConcurrentListeners, MaxListenersPerMount);
        }

        if (decision.Decision == "reject")
        {
            await SendResponseAsync(stream, 503, "Service Unavailable", "text/plain", decision.Reason + "\r\n", ct,
                allowCors: true, extraHeaders: new[] { "Retry-After: 5" }).ConfigureAwait(false);
            return;
        }

        var supportsIcy = !mount.IsOggStream &&
                          request.Headers.TryGetValue("Icy-MetaData", out var icyValue) &&
                          icyValue.Trim() == "1";
        string Sanitize(string value, int max)
        {
            try { return _rattle.SanitizeHeader(value, max); }
            catch { return RattleReference.SanitizeHeader(value, max); }
        }

        var contentType = Sanitize(mount.ContentType, 120);
        var headers = new StringBuilder();
        headers.Append("HTTP/1.0 200 OK\r\n");
        headers.Append($"Content-Type: {contentType}\r\n");
        headers.Append("Server: RADIOTEDU Stream Audio Server/1.1.0 (RTSAS Rattle Edition)\r\n");
        headers.Append("Connection: close\r\n");
        headers.Append("Pragma: no-cache\r\n");
        headers.Append("Cache-Control: no-cache, no-store, no-transform, must-revalidate, max-age=0\r\n");
        headers.Append("Expires: 0\r\n");
        headers.Append("Accept-Ranges: none\r\n");
        headers.Append("X-Content-Type-Options: nosniff\r\n");
        headers.Append("Access-Control-Allow-Origin: *\r\n");
        headers.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
        headers.Append("Access-Control-Expose-Headers: *\r\n");
        headers.Append($"icy-name: {Sanitize(mount.StreamName, 200)}\r\n");
        headers.Append($"icy-genre: {Sanitize(mount.StreamGenre, 120)}\r\n");
        headers.Append($"icy-br: {mount.BitRateKbps}\r\n");
        headers.Append($"icy-description: {Sanitize(mount.StreamDescription, 400)}\r\n");
        headers.Append("icy-pub: 1\r\n");
        if (supportsIcy)
            headers.Append($"icy-metaint: {IcyMetadataInjector.DefaultMetaInterval}\r\n");
        headers.Append("\r\n");
        var headerBytes = Encoding.Latin1.GetBytes(headers.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        if (decision.Decision == "probe")
            return;

        var client = mount.RegisterClient(decision.ResolvedIp, userAgent, supportsIcy, stream);
        if (client == null)
            return;
        RaiseClientConnected(mount.MountPath, decision.ResolvedIp);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, client.Cts.Token);
        try
        {
            await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            mount.KickClient(client.Id);
            if (client.WriterTask != null)
            {
                try { await client.WriterTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            RaiseClientDisconnected(mount.MountPath, decision.ResolvedIp);
        }
    }

    private async Task SendJsonStatsResponseAsync(NetworkStream stream, CancellationToken ct)
    {
        var sources = GetAllMounts().Where(m => m.IsOnline).Select(m =>
        {
            var status = m.GetStatusSnapshot(Guid.Empty);
            return new
            {
                listenurl = $"{PublicProtocol}://{Hostname}{m.MountPath}",
                listeners = status.ConcurrentListeners,
                listener_peak = status.PeakListeners,
                bitrate = status.BitRateKbps,
                title = status.StreamTitle,
                genre = m.StreamGenre,
                server_name = m.StreamName,
                server_description = m.StreamDescription,
                server_type = status.RawContentType,
                stream_start = m.SourceConnectedAt?.ToString("s") ?? string.Empty,
                total_bytes = m.TotalBytesTransferred
            };
        }).ToList();

        object source = sources.Count == 1 ? sources[0] : sources;
        var jsonObj = new
        {
            icestats = new
            {
                admin = $"{AdminUser}@{Hostname}",
                host = Hostname,
                location = "RadioTEDU Cloud",
                server_id = "RTSAS-Rattle/1.0 (Icecast 2.4.4 Compatible)",
                server_start = StartedAtUtc.ToString("s"),
                source
            }
        };
        var json = JsonSerializer.Serialize(jsonObj, new JsonSerializerOptions { WriteIndented = true });
        await SendResponseAsync(stream, 200, "OK", "application/json", json, ct, allowCors: true).ConfigureAwait(false);
    }

    private async Task SendXmlStatsResponseAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<icestats>");
        sb.AppendLine($"  <admin>{SecurityElement.Escape($"{AdminUser}@{Hostname}")}</admin>");
        sb.AppendLine($"  <host>{SecurityElement.Escape(Hostname)}</host>");
        sb.AppendLine("  <location>RadioTEDU Cloud</location>");
        sb.AppendLine("  <server_id>RTSAS-Rattle/1.0 (Icecast 2.4.4)</server_id>");
        foreach (var m in GetAllMounts().Where(m => m.IsOnline))
        {
            sb.AppendLine($"  <source mount=\"{SecurityElement.Escape(m.MountPath)}\">");
            sb.AppendLine($"    <listeners>{m.ConcurrentListeners}</listeners>");
            sb.AppendLine($"    <listener_peak>{m.PeakListeners}</listener_peak>");
            sb.AppendLine($"    <bitrate>{m.BitRateKbps}</bitrate>");
            sb.AppendLine($"    <title>{SecurityElement.Escape(m.StreamTitle)}</title>");
            sb.AppendLine($"    <genre>{SecurityElement.Escape(m.StreamGenre)}</genre>");
            sb.AppendLine($"    <server_name>{SecurityElement.Escape(m.StreamName)}</server_name>");
            sb.AppendLine($"    <server_type>{SecurityElement.Escape(m.ContentType)}</server_type>");
            sb.AppendLine("  </source>");
        }
        sb.AppendLine("</icestats>");
        await SendResponseAsync(stream, 200, "OK", "application/xml", sb.ToString(), ct, allowCors: true).ConfigureAwait(false);
    }

    private async Task HandleMetadataUpdateAsync(HttpRequestData request, NetworkStream stream, CancellationToken ct)
    {
        if (!IsAdminAuthorized(request))
        {
            await SendAdminUnauthorizedAsync(stream, ct).ConfigureAwait(false);
            return;
        }
        var query = HttpRequestReader.ParseQuery(request.QueryString);
        if (query.TryGetValue("mount", out var mountPath) && query.TryGetValue("song", out var song))
        {
            var mount = GetMount(mountPath);
            if (mount != null)
            {
                mount.UpdateTitle(song);
                await SendResponseAsync(stream, 200, "OK", "text/plain", "Metadata updated successfully\r\n", ct, allowCors: false).ConfigureAwait(false);
                return;
            }
            await TrySendTextAsync(stream, 404, "Not Found", "Mount not found\r\n", ct).ConfigureAwait(false);
            return;
        }
        await TrySendTextAsync(stream, 400, "Bad Request", "Missing mount or song parameter\r\n", ct).ConfigureAwait(false);
    }

    private async Task HandleListClientsAsync(HttpRequestData request, NetworkStream stream, CancellationToken ct)
    {
        if (!IsAdminAuthorized(request))
        {
            await SendAdminUnauthorizedAsync(stream, ct).ConfigureAwait(false);
            return;
        }
        var query = HttpRequestReader.ParseQuery(request.QueryString);
        if (query.TryGetValue("mount", out var mountPath))
        {
            var mount = GetMount(mountPath);
            if (mount != null)
            {
                var json = JsonSerializer.Serialize(mount.GetConnectedListeners(), new JsonSerializerOptions { WriteIndented = true });
                await SendResponseAsync(stream, 200, "OK", "application/json", json, ct, allowCors: false).ConfigureAwait(false);
                return;
            }
        }
        await TrySendTextAsync(stream, 404, "Not Found", "Mount not found\r\n", ct).ConfigureAwait(false);
    }

    private async Task HandleKillClientAsync(HttpRequestData request, NetworkStream stream, CancellationToken ct)
    {
        if (!IsAdminAuthorized(request))
        {
            await SendAdminUnauthorizedAsync(stream, ct).ConfigureAwait(false);
            return;
        }
        var query = HttpRequestReader.ParseQuery(request.QueryString);
        if (query.TryGetValue("id", out var idText) && long.TryParse(idText, out var clientId))
        {
            foreach (var mount in _mounts.Values)
            {
                if (mount.KickClient(clientId))
                {
                    await SendResponseAsync(stream, 200, "OK", "text/plain", "Client disconnected\r\n", ct, allowCors: false).ConfigureAwait(false);
                    return;
                }
            }
        }
        await TrySendTextAsync(stream, 404, "Not Found", "Client ID not found\r\n", ct).ConfigureAwait(false);
    }

    private async Task SendAdminUnauthorizedAsync(NetworkStream stream, CancellationToken ct)
    {
        await SendResponseAsync(stream, 401, "Unauthorized", "text/plain", "401 Unauthorized: Admin credentials required\r\n", ct,
            allowCors: false, extraHeaders: new[] { "WWW-Authenticate: Basic realm=\"RTSAS Admin\"" }).ConfigureAwait(false);
    }

    private static async Task TrySendTextAsync(NetworkStream stream, int statusCode, string reason, string body, CancellationToken ct)
    {
        try
        {
            await SendResponseAsync(stream, statusCode, reason, "text/plain", body, ct, allowCors: true).ConfigureAwait(false);
        }
        catch
        {
            // The peer may already be gone; nothing else to clean up here.
        }
    }

    private static async Task SendResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct,
        bool allowCors,
        IEnumerable<string>? extraHeaders = null)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}; charset=utf-8\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        if (allowCors)
        {
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
        }
        sb.Append("Connection: close\r\n");
        if (extraHeaders != null)
        {
            foreach (var header in extraHeaders)
                sb.Append(header).Append("\r\n");
        }
        sb.Append("\r\n");
        var headerBytes = Encoding.Latin1.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Error"
    };

    private void RaiseSourceConnected(string mount, string ip)
    {
        try { OnSourceConnected?.Invoke(mount, ip); } catch { }
    }

    private void RaiseDisconnected(string mount)
    {
        try { OnSourceDisconnected?.Invoke(mount); } catch { }
    }

    private void RaiseClientConnected(string mount, string ip)
    {
        try { OnClientConnected?.Invoke(mount, ip); } catch { }
    }

    private void RaiseClientDisconnected(string mount, string ip)
    {
        try { OnClientDisconnected?.Invoke(mount, ip); } catch { }
    }

    private void RaiseServerError(string message)
    {
        try { OnServerError?.Invoke(message); } catch { }
    }

    public void Dispose() => Stop();
}

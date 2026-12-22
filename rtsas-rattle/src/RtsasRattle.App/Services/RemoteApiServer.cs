using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RtsasRattle.Models;
using RtsasRattle.Services.Streaming;

namespace RtsasRattle.Services;

/// <summary>
/// LAN/WAN remote control API. It uses a small TcpListener-based HTTP server
/// instead of HttpListener so binding to all interfaces does not require a
/// Windows URL ACL or administrator rights. Endpoints, RBAC, sessions and
/// response shapes mirror the original RTSAS remote API.
/// </summary>
public sealed class RemoteApiServer : IDisposable
{
    private sealed record Session(RemoteUser User, DateTime ExpiryUtc);
    private sealed class LoginState
    {
        public int Failures;
        public DateTime WindowStartUtc;
    }

    private readonly AppServices _host;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, LoginState> _loginStates = new();
    private readonly object _loginLock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public RemoteApiServer(AppServices host) => _host = host;

    public int Port { get; private set; }
    public bool IsRunning { get; private set; }
    public int ActiveSessionCount
    {
        get
        {
            var now = DateTime.UtcNow;
            return _sessions.Values.Count(s => s.ExpiryUtc > now);
        }
    }

    public void Start(int port)
    {
        if (IsRunning)
            return;
        if (port < 1 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535");
        var listener = new TcpListener(IPAddress.Any, port);
        var cts = new CancellationTokenSource();
        try
        {
            listener.Start(256);
        }
        catch (Exception ex)
        {
            listener.Stop();
            cts.Dispose();
            throw new InvalidOperationException($"Remote API could not listen on port {port}: {ex.Message}", ex);
        }
        _listener = listener;
        _cts = cts;
        Port = port;
        IsRunning = true;
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        _host.Audit.Log(AuditCategory.System, "Remote API", "Service Started", $"Remote Control API server listening on port {port}");
    }

    public void Stop()
    {
        if (!IsRunning)
            return;
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _acceptTask?.Wait(1500); } catch { }
        try { _cts?.Dispose(); } catch { }
        _listener = null;
        _cts = null;
        _acceptTask = null;
        _sessions.Clear();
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
            catch (SocketException)
            {
                if (ct.IsCancellationRequested || !IsRunning) break;
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            catch { break; }
            _ = HandleConnectionSafeAsync(client, ct);
        }
    }

    private async Task HandleConnectionSafeAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            await HandleConnectionAsync(client, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _host.Audit.Log(AuditCategory.System, "Remote API", "Request Error", ex.Message);
        }
        finally
        {
            try { client.Dispose(); } catch { }
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        HttpRequestData? request;
        try
        {
            request = await HttpRequestReader.ReadAsync(stream, ct, TimeSpan.FromSeconds(10), 65536, 100).ConfigureAwait(false);
        }
        catch (HttpHeaderException ex)
        {
            await TrySendErrorAsync(stream, ex.StatusCode, ex.Message, ct).ConfigureAwait(false);
            return;
        }
        if (request == null)
            return;

        if (request.Method == "OPTIONS")
        {
            await SendRawAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>(), ct).ConfigureAwait(false);
            return;
        }

        var socketIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        try
        {
            await RouteAsync(request, stream, socketIp, ct).ConfigureAwait(false);
        }
        catch (HttpHeaderException ex)
        {
            await TrySendErrorAsync(stream, ex.StatusCode, ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _host.Audit.Log(AuditCategory.System, "Remote API", "Request Error", ex.Message);
            await TrySendErrorAsync(stream, 500, "Internal server error.", ct).ConfigureAwait(false);
        }
    }

    private async Task RouteAsync(HttpRequestData request, NetworkStream stream, string socketIp, CancellationToken ct)
    {
        var path = request.RawPath;
        if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
            path = path[4..];
        path = path.TrimEnd('/');
        if (path.Length == 0)
            path = "/";

        if (path.Equals("/auth/login", StringComparison.OrdinalIgnoreCase) && request.Method == "POST")
        {
            await HandleLoginAsync(request, stream, socketIp, ct).ConfigureAwait(false);
            return;
        }

        var session = Authenticate(request);
        if (session == null)
        {
            await SendJsonAsync(stream, 401, new { error = "Unauthorized: Invalid or expired authentication token." }, ct).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/streams", StringComparison.OrdinalIgnoreCase) && request.Method == "GET")
        {
            if (!Allowed(session, "view-status"))
            {
                await SendJsonAsync(stream, 403, new { error = "Forbidden: You do not have permission to view stream status." }, ct).ConfigureAwait(false);
                return;
            }
            var statusCache = _host.GetStatusSnapshot();
            var list = _host.GetChannelsSnapshot().Select(ch =>
            {
                var status = statusCache.GetValueOrDefault(ch.Id);
                return new
                {
                    id = ch.Id,
                    name = ch.Name,
                    mountPath = ch.MountPath,
                    host = ch.Host,
                    port = ch.Port,
                    serverType = ch.ServerType.ToString(),
                    enabled = ch.Enabled,
                    isOnline = status?.IsOnline ?? false,
                    concurrentListeners = status?.ConcurrentListeners ?? 0,
                    peakListeners = status?.PeakListeners ?? 0,
                    bitRateKbps = status?.BitRateKbps ?? 0,
                    audioFormat = status?.AudioFormat ?? string.Empty,
                    streamTitle = status?.StreamTitle ?? string.Empty,
                    latencyMs = status?.LatencyMs ?? 0,
                    lastChecked = status?.LastChecked
                };
            }).ToList();
            await SendJsonAsync(stream, 200, new { streams = list }, ct).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/streams/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/history", StringComparison.OrdinalIgnoreCase) &&
            request.Method == "GET")
        {
            if (!Allowed(session, "view-logs"))
            {
                await SendJsonAsync(stream, 403, new { error = "Forbidden: You do not have permission to view 24h history logs." }, ct).ConfigureAwait(false);
                return;
            }
            var parts = path.Split('/');
            if (parts.Length >= 4 && Guid.TryParse(parts[2], out var channelId))
            {
                var history = _host.History.Get24HourHistory(channelId);
                var metrics = _host.History.GetMetricsSummary(channelId);
                await SendJsonAsync(stream, 200, new { metrics, history }, ct).ConfigureAwait(false);
                return;
            }
        }

        if (path.StartsWith("/streams/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/listeners", StringComparison.OrdinalIgnoreCase) &&
            request.Method == "GET")
        {
            if (!Allowed(session, "view-listener-ips"))
            {
                await SendJsonAsync(stream, 403, new { error = "Access Denied: Your user role does not have permission to view connected client IPs." }, ct).ConfigureAwait(false);
                return;
            }
            var parts = path.Split('/');
            if (parts.Length >= 4 && Guid.TryParse(parts[2], out var channelId))
            {
                var (channel, listeners, error) = await _host.GetListenersForRemoteAsync(channelId).ConfigureAwait(false);
                if (channel == null)
                {
                    await SendJsonAsync(stream, 404, new { error = error ?? "Channel not found." }, ct).ConfigureAwait(false);
                    return;
                }
                await SendJsonAsync(stream, 200, new { channelName = channel.Name, mountPath = channel.MountPath, listeners }, ct).ConfigureAwait(false);
                return;
            }
        }

        if (path.Equals("/streams/refresh", StringComparison.OrdinalIgnoreCase) && request.Method == "POST")
        {
            if (!Allowed(session, "refresh-streams"))
            {
                await SendJsonAsync(stream, 403, new { error = "Forbidden: Cannot refresh streams." }, ct).ConfigureAwait(false);
                return;
            }
            _ = _host.RefreshStreamsAsync();
            _host.Audit.Log(AuditCategory.System, session.User.Username, "Remote Refresh", "Triggered live refresh from Remote Control client.");
            await SendJsonAsync(stream, 200, new { success = true, message = "Refresh triggered." }, ct).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/streams/manage", StringComparison.OrdinalIgnoreCase) && request.Method == "POST")
        {
            if (!Allowed(session, "manage-channels"))
            {
                await SendJsonAsync(stream, 403, new { error = "Forbidden: SuperAdmin privileges required to manage channels remotely." }, ct).ConfigureAwait(false);
                return;
            }
            await HandleManageAsync(request, stream, session, ct).ConfigureAwait(false);
            return;
        }

        if (path.Equals("/audit", StringComparison.OrdinalIgnoreCase) && request.Method == "GET")
        {
            if (!Allowed(session, "view-audit-logs"))
            {
                await SendJsonAsync(stream, 403, new { error = "Forbidden: Cannot view audit logs." }, ct).ConfigureAwait(false);
                return;
            }
            await SendJsonAsync(stream, 200, new { logs = _host.Audit.GetEntries() }, ct).ConfigureAwait(false);
            return;
        }

        await SendJsonAsync(stream, 404, new { error = "Endpoint not found." }, ct).ConfigureAwait(false);
    }

    private async Task HandleLoginAsync(HttpRequestData request, NetworkStream stream, string socketIp, CancellationToken ct)
    {
        if (IsRateLimited(socketIp))
        {
            await SendJsonAsync(stream, 429, new { error = "Too many login attempts. Try again in a minute." }, ct).ConfigureAwait(false);
            return;
        }
        var body = await HttpRequestReader.ReadBodyAsync(stream, request, 262144, ct).ConfigureAwait(false);
        string username;
        string password;
        try
        {
            using var doc = JsonDocument.Parse(body);
            username = doc.RootElement.TryGetProperty("username", out var u) ? u.GetString() ?? string.Empty : string.Empty;
            password = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() ?? string.Empty : string.Empty;
        }
        catch
        {
            await SendJsonAsync(stream, 400, new { error = "Malformed login request." }, ct).ConfigureAwait(false);
            return;
        }

        RemoteUser? user;
        lock (_host.SyncRoot)
        {
            user = _host.Settings.RemoteUsers.FirstOrDefault(u =>
                u.IsActive && string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase))?.Clone();
        }
        if (user == null || !SecurityHelper.VerifyPassword(password, user.PasswordHash))
        {
            RegisterLoginFailure(socketIp);
            _host.Audit.Log(AuditCategory.AuthChange, username, "Remote Login Failed", $"Failed remote login from {socketIp}");
            await SendJsonAsync(stream, 401, new { error = "Invalid username or password." }, ct).ConfigureAwait(false);
            return;
        }

        ClearLoginFailures(socketIp);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _sessions[token] = new Session(user, DateTime.UtcNow.AddHours(12));
        PruneSessions();
        _host.Audit.Log(AuditCategory.AuthChange, user.Username, "Remote Login", $"Remote login from {socketIp} as {user.RoleName}");
        await SendJsonAsync(stream, 200, new
        {
            token,
            username = user.Username,
            role = user.RoleName,
            permissions = user.Permissions
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleManageAsync(HttpRequestData request, NetworkStream stream, Session session, CancellationToken ct)
    {
        var body = await HttpRequestReader.ReadBodyAsync(stream, request, 262144, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var actionProp) ? actionProp.GetString() ?? string.Empty : string.Empty;
            if (action == "add" && root.TryGetProperty("channel", out var channelProp))
            {
                var channel = JsonSerializer.Deserialize<StreamChannel>(channelProp.GetRawText(), JsonOpts);
                if (channel == null)
                {
                    await SendJsonAsync(stream, 400, new { error = "Channel payload is invalid." }, ct).ConfigureAwait(false);
                    return;
                }
                try
                {
                    var validation = _host.Rattle.ValidateChannel(channel.Name, channel.Host, channel.Port, channel.MountPath, channel.ServerType);
                    channel.Name = validation.Name;
                    channel.Host = validation.Host;
                    channel.MountPath = validation.Mount;
                }
                catch (RattleRuleException ex)
                {
                    await SendJsonAsync(stream, 400, new { error = ex.Message }, ct).ConfigureAwait(false);
                    return;
                }
                var (success, added, error) = await _host.AddChannelFromRemoteAsync(channel).ConfigureAwait(false);
                if (!success)
                {
                    await SendJsonAsync(stream, 400, new { error = error ?? "Could not add channel." }, ct).ConfigureAwait(false);
                    return;
                }
                await SendJsonAsync(stream, 200, new { success = true, channel = added }, ct).ConfigureAwait(false);
                return;
            }
            if (action == "delete" && root.TryGetProperty("id", out var idProp) && Guid.TryParse(idProp.GetString(), out var channelId))
            {
                var (success, error) = await _host.DeleteChannelFromRemoteAsync(channelId).ConfigureAwait(false);
                if (!success)
                {
                    await SendJsonAsync(stream, 404, new { error = error ?? "Channel not found." }, ct).ConfigureAwait(false);
                    return;
                }
                await SendJsonAsync(stream, 200, new { success = true }, ct).ConfigureAwait(false);
                return;
            }
            await SendJsonAsync(stream, 400, new { error = "Unsupported channel management action." }, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await SendJsonAsync(stream, 400, new { error = "Malformed channel management request." }, ct).ConfigureAwait(false);
        }
    }

    private Session? Authenticate(HttpRequestData request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var auth) ||
            !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = auth[7..].Trim();
        if (!_sessions.TryGetValue(token, out var session))
            return null;
        if (session.ExpiryUtc <= DateTime.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return null;
        }
        return session;
    }

    private bool Allowed(Session session, string permission)
    {
        var mask = session.User.Permissions.ToMask();
        try { return _host.Rattle.IsAllowed(permission, mask); }
        catch { return RattleReference.IsAllowed(permission, mask); }
    }

    private void PruneSessions()
    {
        var now = DateTime.UtcNow;
        foreach (var pair in _sessions)
        {
            if (pair.Value.ExpiryUtc <= now)
                _sessions.TryRemove(pair.Key, out _);
        }
    }

    private bool IsRateLimited(string key)
    {
        lock (_loginLock)
        {
            if (!_loginStates.TryGetValue(key, out var state))
                return false;
            if ((DateTime.UtcNow - state.WindowStartUtc).TotalSeconds >= 60)
            {
                _loginStates.TryRemove(key, out _);
                return false;
            }
            return state.Failures >= 5;
        }
    }

    private void RegisterLoginFailure(string key)
    {
        lock (_loginLock)
        {
            if (!_loginStates.TryGetValue(key, out var state) || (DateTime.UtcNow - state.WindowStartUtc).TotalSeconds >= 60)
            {
                _loginStates[key] = new LoginState { Failures = 1, WindowStartUtc = DateTime.UtcNow };
                return;
            }
            state.Failures++;
        }
    }

    private void ClearLoginFailures(string key)
    {
        lock (_loginLock)
            _loginStates.TryRemove(key, out _);
    }

    private static async Task TrySendErrorAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        try { await SendJsonAsync(stream, status, new { error = message }, ct).ConfigureAwait(false); } catch { }
    }

    private static async Task SendJsonAsync(NetworkStream stream, int status, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        await SendRawAsync(stream, status, ReasonPhrase(status), "application/json", Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
    }

    private static async Task SendRawAsync(NetworkStream stream, int status, string reason, string contentType, byte[] body, CancellationToken ct)
    {
        var headers = new StringBuilder();
        headers.Append($"HTTP/1.1 {status} {reason}\r\n");
        headers.Append($"Content-Type: {contentType}; charset=utf-8\r\n");
        headers.Append($"Content-Length: {body.Length}\r\n");
        headers.Append("Access-Control-Allow-Origin: *\r\n");
        headers.Append("Access-Control-Allow-Headers: Content-Type, Authorization\r\n");
        headers.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        headers.Append("Cache-Control: no-store\r\n");
        headers.Append("X-Content-Type-Options: nosniff\r\n");
        headers.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.Latin1.GetBytes(headers.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        _ => "Error"
    };

    public void Dispose() => Stop();
}

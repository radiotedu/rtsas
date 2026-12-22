using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed class RemoteApiClient : IDisposable
{
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string BaseUrl { get; private set; } = string.Empty;
    public RemoteUserSession? CurrentSession { get; private set; }

    public RemoteApiClient()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    public async Task<(bool Success, string ErrorMessage, RemoteUserSession? Session)> LoginAsync(
        string host, int port, string username, string password, CancellationToken ct = default)
    {
        var cleanHost = host.Trim();
        if (cleanHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            cleanHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            BaseUrl = cleanHost.TrimEnd('/') + "/api";
        }
        else
        {
            if (cleanHost.Contains(':') && !cleanHost.StartsWith('['))
                cleanHost = "[" + cleanHost + "]";
            BaseUrl = $"http://{cleanHost}:{port}/api";
        }

        try
        {
            var payload = JsonSerializer.Serialize(new { username, password });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"{BaseUrl}/auth/login", content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    return (false, "Incorrect username or password. Check the remote credentials for this RTSAS server (HTTP 401 Unauthorized).", null);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    return (false, "Access denied: this account is disabled or not allowed to use remote control (HTTP 403 Forbidden).", null);
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return (false, "Remote API endpoint not found. Check the host, port and that the remote API is enabled (HTTP 404 Not Found).", null);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return (false, "Too many login attempts. Wait a minute and try again (HTTP 429).", null);
                var error = TryReadError(body);
                return (false, error != null ? $"Login failed (HTTP {(int)response.StatusCode}): {error}" : $"Login failed (HTTP {(int)response.StatusCode} {response.ReasonPhrase}).", null);
            }

            RemoteUserSession? session;
            try
            {
                session = JsonSerializer.Deserialize<RemoteUserSession>(body, JsonOpts);
            }
            catch
            {
                return (false, "The server returned an invalid login response.", null);
            }
            if (session == null || string.IsNullOrEmpty(session.Token))
                return (false, "The server returned an empty login response.", null);
            CurrentSession = session;
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            return (true, string.Empty, session);
        }
        catch (HttpRequestException ex)
        {
            return (false, $"Cannot reach the server at '{host}:{port}'. Check the address, server status and Windows Firewall.\n({ex.Message})", null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, $"Connection timed out: no response from '{host}:{port}'. Check the network or port forwarding.", null);
        }
        catch (Exception ex)
        {
            return (false, $"Connection error: {ex.Message}", null);
        }
    }

    public async Task<(bool Success, string Error, List<RemoteStreamItem> Streams)> GetStreamsAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/streams", ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (false, ErrorText(response, body), new List<RemoteStreamItem>());
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("streams", out var streamsProp))
                return (true, string.Empty, JsonSerializer.Deserialize<List<RemoteStreamItem>>(streamsProp.GetRawText(), JsonOpts) ?? new List<RemoteStreamItem>());
            return (true, string.Empty, new List<RemoteStreamItem>());
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new List<RemoteStreamItem>());
        }
    }

    public async Task<(bool Success, string Error, Remote24HourMetrics Metrics, List<RemoteSnapshotLog> History)> GetHistoryAsync(Guid channelId, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/streams/{channelId}/history", ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (false, ErrorText(response, body), new Remote24HourMetrics(), new List<RemoteSnapshotLog>());
            using var doc = JsonDocument.Parse(body);
            var metrics = doc.RootElement.TryGetProperty("metrics", out var m)
                ? JsonSerializer.Deserialize<Remote24HourMetrics>(m.GetRawText(), JsonOpts) ?? new Remote24HourMetrics()
                : new Remote24HourMetrics();
            var history = doc.RootElement.TryGetProperty("history", out var h)
                ? JsonSerializer.Deserialize<List<RemoteSnapshotLog>>(h.GetRawText(), JsonOpts) ?? new List<RemoteSnapshotLog>()
                : new List<RemoteSnapshotLog>();
            return (true, string.Empty, metrics, history);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new Remote24HourMetrics(), new List<RemoteSnapshotLog>());
        }
    }

    public async Task<(bool Allowed, string Message, List<RemoteListenerInfo> Listeners)> GetListenersAsync(Guid channelId, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/streams/{channelId}/listeners", ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return (false, TryReadError(body) ?? "Permission denied.", new List<RemoteListenerInfo>());
            if (!response.IsSuccessStatusCode)
                return (false, ErrorText(response, body), new List<RemoteListenerInfo>());
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("listeners", out var listenersProp))
                return (true, string.Empty, JsonSerializer.Deserialize<List<RemoteListenerInfo>>(listenersProp.GetRawText(), JsonOpts) ?? new List<RemoteListenerInfo>());
            return (true, string.Empty, new List<RemoteListenerInfo>());
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new List<RemoteListenerInfo>());
        }
    }

    public async Task<(bool Success, string Error)> TriggerRefreshAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.PostAsync($"{BaseUrl}/streams/refresh", null, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? (true, string.Empty) : (false, ErrorText(response, body));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Error)> AddChannelAsync(string name, string mount, string host, int port, int serverType, CancellationToken ct = default)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                action = "add",
                channel = new
                {
                    name,
                    mountPath = mount,
                    host,
                    port,
                    serverType,
                    useDefaultPassword = true,
                    enabled = true
                }
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"{BaseUrl}/streams/manage", content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? (true, string.Empty) : (false, ErrorText(response, body));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Error)> DeleteChannelAsync(Guid channelId, CancellationToken ct = default)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { action = "delete", id = channelId });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync($"{BaseUrl}/streams/manage", content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? (true, string.Empty) : (false, ErrorText(response, body));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Error, List<RemoteAuditEntry> Logs)> GetAuditAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync($"{BaseUrl}/audit", ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (false, ErrorText(response, body), new List<RemoteAuditEntry>());
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("logs", out var logsProp))
                return (true, string.Empty, JsonSerializer.Deserialize<List<RemoteAuditEntry>>(logsProp.GetRawText(), JsonOpts) ?? new List<RemoteAuditEntry>());
            return (true, string.Empty, new List<RemoteAuditEntry>());
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new List<RemoteAuditEntry>());
        }
    }

    private static string ErrorText(HttpResponseMessage response, string body)
    {
        var error = TryReadError(body);
        if (!string.IsNullOrEmpty(error))
            return $"Server error (HTTP {(int)response.StatusCode}): {error}";
        return response.StatusCode == HttpStatusCode.Unauthorized
            ? "Your session has expired. Sign in again."
            : $"Server returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}.";
    }

    private static string? TryReadError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
                return error.GetString();
        }
        catch { }
        return null;
    }

    public void Dispose() => _http.Dispose();
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace IcecastStreamMonitor.Services;

/// <summary>
/// Dispatches asynchronous outbound webhooks (e.g. to Discord, Slack, Telegram, or automation services)
/// when station broadcast events occur.
/// </summary>
public class WebhookService
{
    private static readonly HttpClient HttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static readonly JsonSerializerOptions PayloadJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Func<string> _getUrlFunc;
    private readonly Action<string>? _onError;

    public WebhookService(Func<string> getUrlFunc, Action<string>? onError = null)
    {
        _getUrlFunc = getUrlFunc;
        _onError = onError;
    }

    public static bool TryValidateWebhookUrl(string? url, out Uri? uri, out string reason)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            reason = "Webhook URL is empty.";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            reason = "Webhook URL is malformed.";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Webhook URL must use http or https.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            reason = "Webhook URL must not contain embedded credentials.";
            return false;
        }

        var host = parsed.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            reason = "Webhook URL host is missing.";
            return false;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Webhook URL cannot target local or internal hostnames.";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsPrivateOrRestrictedIp(ip))
        {
            reason = "Webhook URL cannot target private, loopback, or link-local IP addresses.";
            return false;
        }

        uri = parsed;
        reason = string.Empty;
        return true;
    }

    public static bool IsPrivateOrRestrictedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true; // 0.0.0.0/8
            if (b[0] == 10) return true; // 10.0.0.0/8
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return true; // 127.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 (Link-local / Cloud metadata)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
            if (b[0] >= 224) return true; // 224.0.0.0/4 multicast & 240.0.0.0/4 reserved
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Loopback))
                return true;

            var b = ip.GetAddressBytes();
            if ((b[0] & 0xfe) == 0xfc) return true; // fc00::/7 (ULA)
            if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) return true; // fe80::/10 (Link-local)
            if (b[0] == 0xff) return true; // ff00::/8 (Multicast)
            return false;
        }

        return true;
    }

    private void ReportError(string message)
    {
        System.Diagnostics.Debug.WriteLine($"[WebhookService] {message}");
        _onError?.Invoke(message);
    }

    /// <summary>
    /// Sends a non-blocking webhook notification payload to the configured endpoint.
    /// </summary>
    public void DispatchEvent(string eventType, object data)
    {
        var url = _getUrlFunc?.Invoke();
        if (string.IsNullOrWhiteSpace(url)) return;

        if (!TryValidateWebhookUrl(url, out var uri, out var reason) || uri == null)
        {
            ReportError($"Blocked webhook URL: {reason}");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (!IPAddress.TryParse(uri.DnsSafeHost, out _))
                {
                    var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost);
                    if (addrs.Length == 0 || addrs.Any(IsPrivateOrRestrictedIp))
                    {
                        ReportError($"Blocked webhook DNS resolution for '{uri.DnsSafeHost}'.");
                        return;
                    }
                }

                var payload = new
                {
                    @event = eventType,
                    timestamp = DateTime.UtcNow.ToString("o"),
                    server = "RTSAS",
                    data
                };

                var json = JsonSerializer.Serialize(payload, PayloadJsonOpts);
                int[] retryDelaysMs = { 250, 500 };

                for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
                {
                    try
                    {
                        using var content = new StringContent(json, Encoding.UTF8, "application/json");
                        using var response = await HttpClient.PostAsync(uri, content);
                        if ((int)response.StatusCode < 500)
                        {
                            if (!response.IsSuccessStatusCode)
                            {
                                ReportError($"Webhook HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
                            }
                            return;
                        }

                        if (attempt == retryDelaysMs.Length)
                        {
                            ReportError($"Webhook failed after retries with HTTP {(int)response.StatusCode}");
                            return;
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        if (attempt == retryDelaysMs.Length)
                        {
                            ReportError($"Webhook request failed after retries: {ex.Message}");
                            return;
                        }
                    }

                    await Task.Delay(retryDelaysMs[attempt]);
                }
            }
            catch (Exception ex)
            {
                ReportError($"Webhook dispatch error: {ex.Message}");
            }
        });
    }
}

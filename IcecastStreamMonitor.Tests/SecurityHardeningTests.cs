using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IcecastStreamMonitor.Models;
using IcecastStreamMonitor.Services;
using IcecastStreamMonitor.Services.Streaming;
using Xunit;

namespace IcecastStreamMonitor.Tests;

public class SecurityHardeningTests
{
    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/hook")]
    [InlineData("http://127.0.0.1/hook")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.1/hook")]
    [InlineData("http://172.16.0.5/hook")]
    [InlineData("http://192.168.1.1/hook")]
    [InlineData("http://localhost:8080/api")]
    [InlineData("http://[::1]/hook")]
    [InlineData("https://user:pass@example.com/hook")]
    public void WebhookService_TryValidateWebhookUrl_BlocksSsrfTargets(string url)
    {
        var ok = WebhookService.TryValidateWebhookUrl(url, out _, out var reason);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void WebhookService_TryValidateWebhookUrl_AllowsPublicHttps()
    {
        var ok = WebhookService.TryValidateWebhookUrl("https://hooks.example.com/webhook", out var uri, out var reason);
        Assert.True(ok, reason);
        Assert.NotNull(uri);
        Assert.Equal("hooks.example.com", uri!.Host);
    }

    [Fact]
    public void WebhookService_IsPrivateOrRestrictedIp_BlocksPrivateAndMappedIpv6()
    {
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("127.0.0.1")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("169.254.169.254")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("10.1.2.3")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("100.64.0.1")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("::1")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("fe80::1")));
        Assert.True(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("::ffff:169.254.169.254")));

        Assert.False(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("93.184.216.34")));
        Assert.False(WebhookService.IsPrivateOrRestrictedIp(IPAddress.Parse("8.8.8.8")));
    }

    [Fact]
    public async Task RemoteApiService_SecurityHardening_LogoutCorsPayloadLimitAndRateLimit()
    {
        int port = 18085;
        var settings = new AppSettings
        {
            RemoteServerEnabled = true,
            RemoteServerPort = port,
            MaxFailedLoginAttempts = 2,
            TrustedProxies = new List<string> { "127.0.0.1", "::1" },
            RemoteUsers = new List<RemoteUser>
            {
                new()
                {
                    Username = "secadmin",
                    PasswordHash = SecurityHelper.HashPassword("StrongPass#2026"),
                    RoleName = "SuperAdmin",
                    IsActive = true,
                    Permissions = new RemotePermissions
                    {
                        CanViewStatus = true,
                        CanViewLogs = true,
                        CanViewListenerIps = true,
                        CanRefreshStreams = true,
                        CanManageChannels = true,
                        CanViewAuditLogs = true
                    }
                }
            }
        };

        using var apiService = new RemoteApiService(
            settings,
            () => new Dictionary<Guid, StreamStatus>(),
            () => Task.CompletedTask,
            new StreamHistoryService(),
            new StreamMonitorService(),
            new AuditLogService(),
            () => { });

        apiService.Start();

        try
        {
            using var http = new HttpClient();
            var baseUrl = $"http://127.0.0.1:{port}/api";

            // 1. Login returns 256-bit CSPRNG hex token (64 lowercase hex chars)
            var loginBody = new StringContent(
                JsonSerializer.Serialize(new { username = "secadmin", password = "StrongPass#2026" }),
                Encoding.UTF8,
                "application/json");
            using var loginRes = await http.PostAsync($"{baseUrl}/auth/login", loginBody);
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);

            using var loginDoc = JsonDocument.Parse(await loginRes.Content.ReadAsStringAsync());
            var token = loginDoc.RootElement.GetProperty("token").GetString();
            Assert.NotNull(token);
            Assert.Equal(64, token!.Length);
            Assert.All(token, c => Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));

            // 2. Token authorizes GET /api/streams, and logout revokes it server-side
            using var streamsReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/streams");
            streamsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var streamsRes = await http.SendAsync(streamsReq);
            Assert.Equal(HttpStatusCode.OK, streamsRes.StatusCode);

            using var logoutReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/logout");
            logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var logoutRes = await http.SendAsync(logoutReq);
            Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);

            using var afterLogoutReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/streams");
            afterLogoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var afterLogoutRes = await http.SendAsync(afterLogoutReq);
            Assert.Equal(HttpStatusCode.Unauthorized, afterLogoutRes.StatusCode);

            // 3. Strict CORS & Security Headers
            using var evilOriginReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/streams");
            evilOriginReq.Headers.Add("Origin", "https://evil.example");
            using var evilOriginRes = await http.SendAsync(evilOriginReq);
            Assert.False(evilOriginRes.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.True(evilOriginRes.Headers.TryGetValues("X-Content-Type-Options", out var xcto));
            Assert.Contains("nosniff", xcto);

            using var localOriginReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/streams");
            localOriginReq.Headers.Add("Origin", $"http://localhost:{port}");
            using var localOriginRes = await http.SendAsync(localOriginReq);
            Assert.True(localOriginRes.Headers.TryGetValues("Access-Control-Allow-Origin", out var acao));
            Assert.Contains($"http://localhost:{port}", acao);

            // 4. Oversized login payload (>16 KiB) rejected with 413
            var hugePayload = new string('A', 20 * 1024);
            using var bigContent = new StringContent(hugePayload, Encoding.UTF8, "application/json");
            using var bigRes = await http.PostAsync($"{baseUrl}/auth/login", bigContent);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigRes.StatusCode);

            // 5. Rate limiter respects MaxFailedLoginAttempts = 2
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var failReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/login");
                failReq.Headers.Add("X-Forwarded-For", "203.0.113.77");
                failReq.Content = new StringContent(
                    JsonSerializer.Serialize(new { username = "secadmin", password = "wrong" }),
                    Encoding.UTF8,
                    "application/json");
                using var failRes = await http.SendAsync(failReq);
                Assert.Equal(HttpStatusCode.Unauthorized, failRes.StatusCode);
            }

            using var blockedReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/login");
            blockedReq.Headers.Add("X-Forwarded-For", "203.0.113.77");
            blockedReq.Content = new StringContent(
                JsonSerializer.Serialize(new { username = "secadmin", password = "wrong" }),
                Encoding.UTF8,
                "application/json");
            using var blockedRes = await http.SendAsync(blockedReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, blockedRes.StatusCode);
        }
        finally
        {
            apiService.Stop();
        }
    }

    [Fact]
    public async Task AudioStreamServer_EmbeddedWebDashboard_EscapesHtmlInMountAndTitle()
    {
        int port = 12185;
        var server = new AudioStreamServer();
        server.Start(port);

        try
        {
            var mount = server.EnsureMount("/xss<script>");
            mount.SetSourceConnected("127.0.0.1", "Test", "audio/mpeg<img src=x>", 128, "Test", "Desc");
            mount.UpdateTitle("<script>alert('xss')</script>");

            using var client = new HttpClient();
            var html = await client.GetStringAsync($"http://127.0.0.1:{port}/");

            Assert.DoesNotContain("<script>alert('xss')</script>", html);
            Assert.Contains("&lt;script&gt;alert(&#39;xss&#39;)&lt;/script&gt;", html);
            Assert.DoesNotContain("audio/mpeg<img src=x>", html);
        }
        finally
        {
            server.Stop();
        }
    }
}

using System.Net;
using System.Net.Http.Headers;
using IcecastStreamMonitor.Models;
using IcecastStreamMonitor.RemoteControl.Services;
using IcecastStreamMonitor.Services;
using Xunit;

namespace IcecastStreamMonitor.Tests;

public class CoverageAndConcurrencyTests
{
    [Fact]
    public void StreamHistoryService_PersistenceAndOnlineOnlyMetrics()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"history_persist_{Guid.NewGuid():N}.json");
        var channelId = Guid.NewGuid();
        try
        {
            var svc = new StreamHistoryService(tempFile);
            svc.RecordSnapshot(channelId, new StreamStatus { IsOnline = true, ConcurrentListeners = 10, BitRateKbps = 128, LatencyMs = 20 }, 5);
            svc.RecordSnapshot(channelId, new StreamStatus { IsOnline = true, ConcurrentListeners = 30, BitRateKbps = 128, LatencyMs = 40 }, 5);
            svc.RecordSnapshot(channelId, new StreamStatus { IsOnline = false, ConcurrentListeners = 0, BitRateKbps = 0, LatencyMs = 150 }, 5);
            svc.SaveHistory();

            var reloaded = new StreamHistoryService(tempFile);
            var history = reloaded.Get24HourHistory(channelId);
            Assert.Equal(3, history.Count);

            var metrics = reloaded.GetMetricsSummary(channelId);
            Assert.Equal(10, metrics.MinListeners);
            Assert.Equal(30, metrics.PeakListeners);
            Assert.Equal(20.0, metrics.AverageListeners);
            Assert.Equal(30.0, metrics.AverageLatencyMs);
            Assert.Equal(66.7, metrics.UptimePercentage);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AuditLogService_PersistenceEventAndClearLogs()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"audit_persist_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new AuditLogService(tempFile);
            int eventCount = 0;
            svc.OnLogAdded += _ => eventCount++;

            svc.Log(AuditCategory.ChannelManagement, "RadioTEDU", "Channel Created", "Mount /live");
            Assert.Equal(1, eventCount);

            var reloaded = new AuditLogService(tempFile);
            Assert.Contains(reloaded.GetEntries(), e => e.ChannelName == "RadioTEDU" && e.Action == "Channel Created");

            reloaded.ClearLogs();
            var afterClear = reloaded.GetEntries();
            Assert.Single(afterClear);
            Assert.Equal("Logs Cleared", afterClear[0].Action);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task RemoteApiService_RbacPermissions_EnforcesViewerRestrictionsAndLogout()
    {
        int port = 18087;
        var channelId = Guid.NewGuid();
        var settings = new AppSettings
        {
            RemoteServerEnabled = true,
            RemoteServerPort = port,
            Channels = new List<StreamChannel>
            {
                new()
                {
                    Id = channelId,
                    Name = "Viewer Test Channel",
                    Host = "127.0.0.1",
                    Port = 8000,
                    MountPath = "/live",
                    Enabled = true
                }
            },
            RemoteUsers = new List<RemoteUser>
            {
                new()
                {
                    Username = "viewer1",
                    PasswordHash = SecurityHelper.HashPassword("ViewerPass#2026"),
                    RoleName = "Standard Viewer",
                    IsActive = true,
                    Permissions = new RemotePermissions
                    {
                        CanViewStatus = true,
                        CanViewLogs = true,
                        CanViewListenerIps = false,
                        CanRefreshStreams = false,
                        CanManageChannels = false,
                        CanViewAuditLogs = false
                    }
                }
            }
        };

        var history = new StreamHistoryService();
        history.RecordSnapshot(channelId, new StreamStatus { IsOnline = true, ConcurrentListeners = 5, BitRateKbps = 128, LatencyMs = 10 }, 5);

        using var apiService = new RemoteApiService(
            settings,
            () => new Dictionary<Guid, StreamStatus> { [channelId] = new() { ChannelId = channelId, IsOnline = true, ConcurrentListeners = 5 } },
            () => Task.CompletedTask,
            history,
            new StreamMonitorService(),
            new AuditLogService(Path.Combine(Path.GetTempPath(), $"audit_rbac_{Guid.NewGuid():N}.json")),
            () => { });

        apiService.Start();

        try
        {
            var client = new RemoteApiClient();
            var (ok, err, session) = await client.LoginAsync("127.0.0.1", port, "viewer1", "ViewerPass#2026");
            Assert.True(ok, err);
            Assert.NotNull(session);
            var capturedToken = session!.Token;

            // Allowed endpoints
            var streams = await client.GetStreamsAsync();
            Assert.Single(streams);
            var (_, hist) = await client.GetHistoryAsync(channelId);
            Assert.NotNull(hist);

            // Restricted endpoints
            var (allowedListeners, _, _) = await client.GetListenersAsync(channelId);
            Assert.False(allowedListeners);
            Assert.False(await client.TriggerRefreshAsync());
            Assert.False(await client.AddChannelAsync("Blocked", "/blocked", "127.0.0.1", 8000, 1));
            Assert.False(await client.EditChannelAsync(channelId, "Blocked", "/blocked", "127.0.0.1", 8000, 1));
            Assert.False(await client.DeleteChannelAsync(channelId));

            using var rawHttp = new HttpClient();
            using var auditReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/audit");
            auditReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", capturedToken);
            using var auditRes = await rawHttp.SendAsync(auditReq);
            Assert.Equal(HttpStatusCode.Forbidden, auditRes.StatusCode);

            // Logout revokes token
            await client.LogoutAsync();
            Assert.Null(client.CurrentSession);

            using var revokedReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/streams");
            revokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", capturedToken);
            using var revokedRes = await rawHttp.SendAsync(revokedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, revokedRes.StatusCode);
        }
        finally
        {
            apiService.Stop();
        }
    }

    [Fact]
    public void WebhookService_BlockedUrl_InvokesOnErrorCallback()
    {
        string? captured = null;
        var webhook = new WebhookService(() => "http://127.0.0.1/hook", msg => captured = msg);
        webhook.DispatchEvent("test.blocked", new { ok = false });

        Assert.NotNull(captured);
        Assert.Contains("Blocked webhook URL", captured);
    }

    [Fact]
    public void RateLimiterService_OptInLocalhostLimiting_BlocksLoopback()
    {
        var limiter = new RateLimiterService(maxAttempts: 2, windowSeconds: 60, exemptLocalhost: false);
        Assert.False(limiter.IsBlocked("127.0.0.1"));

        limiter.RecordFailure("127.0.0.1");
        Assert.False(limiter.IsBlocked("127.0.0.1"));

        limiter.RecordFailure("127.0.0.1");
        Assert.True(limiter.IsBlocked("127.0.0.1"));

        limiter.RecordSuccess("127.0.0.1");
        Assert.False(limiter.IsBlocked("127.0.0.1"));
    }
}

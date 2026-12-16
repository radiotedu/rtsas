using IcecastStreamMonitor.Models;
using IcecastStreamMonitor.RemoteControl.Services;
using IcecastStreamMonitor.Services;
using Xunit;

namespace IcecastStreamMonitor.Tests;

public class FeatureParityTests
{
    [Fact]
    public async Task RemoteApiService_ManageEdit_UpdatesChannelAndLogsAudit()
    {
        int port = 18086;
        var settings = new AppSettings
        {
            RemoteServerEnabled = true,
            RemoteServerPort = port,
            RemoteUsers = new List<RemoteUser>
            {
                new()
                {
                    Username = "editadmin",
                    PasswordHash = SecurityHelper.HashPassword("EditPass#2026"),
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

        var audit = new AuditLogService(Path.Combine(Path.GetTempPath(), $"audit_edit_{Guid.NewGuid():N}.json"));
        int saveCalls = 0;

        using var apiService = new RemoteApiService(
            settings,
            () => new Dictionary<Guid, StreamStatus>(),
            () => Task.CompletedTask,
            new StreamHistoryService(),
            new StreamMonitorService(),
            audit,
            () => saveCalls++);

        apiService.Start();

        try
        {
            var client = new RemoteApiClient();
            var (ok, err, _) = await client.LoginAsync("127.0.0.1", port, "editadmin", "EditPass#2026");
            Assert.True(ok, err);

            Assert.True(await client.AddChannelAsync("Original Rock", "/rock", "127.0.0.1", 8000, 1));
            var streams = await client.GetStreamsAsync();
            Assert.Single(streams);
            var channelId = streams[0].Id;

            Assert.True(await client.EditChannelAsync(channelId, "Updated Jazz", "/jazz", "10.0.0.5", 8005, 1, enabled: false));
            var updatedStreams = await client.GetStreamsAsync();
            Assert.Single(updatedStreams);
            Assert.Equal(channelId, updatedStreams[0].Id);
            Assert.Equal("Updated Jazz", updatedStreams[0].Name);
            Assert.Equal("/jazz", updatedStreams[0].MountPath);
            Assert.Equal("10.0.0.5", updatedStreams[0].Host);
            Assert.Equal(8005, updatedStreams[0].Port);
            Assert.False(updatedStreams[0].Enabled);
            Assert.True(saveCalls >= 2);

            var entries = audit.GetEntries();
            Assert.Contains(entries, e => e.Action == "Configuration Modified" && e.ChannelName == "Updated Jazz");

            // Non-existent channel id returns false (404)
            Assert.False(await client.EditChannelAsync(Guid.NewGuid(), "Missing", "/missing", "127.0.0.1", 8000, 1));
        }
        finally
        {
            apiService.Stop();
        }
    }
}

using System.Net.Sockets;
using System.Text;
using IcecastStreamMonitor.Services;
using IcecastStreamMonitor.Services.Streaming;
using Xunit;

namespace IcecastStreamMonitor.Tests;

public class AdvancedFeaturesTests
{
    [Fact]
    public void SecurityHelper_AesGcmEncryptionAndDecryption_Success()
    {
        var secret = "UltraSecureRadioTEDUSecret2026!#$";
        var encrypted = SecurityHelper.EncryptSecret(secret);

        Assert.NotNull(encrypted);
        Assert.StartsWith("ENC:", encrypted);
        Assert.NotEqual(secret, encrypted);

        var decrypted = SecurityHelper.DecryptSecret(encrypted);
        Assert.Equal(secret, decrypted);
    }

    [Fact]
    public void SecurityHelper_LegacyAndEmptyStrings_HandledGracefully()
    {
        Assert.Equal("", SecurityHelper.EncryptSecret(""));
        Assert.Equal("", SecurityHelper.DecryptSecret(""));

        // Plain text without ENC: should pass through unchanged
        var plain = "LegacyPlainTextPassword";
        Assert.Equal(plain, SecurityHelper.DecryptSecret(plain));
    }

    [Fact]
    public void RateLimiterService_BlocksAfterThresholdExceeded_Success()
    {
        var limiter = new RateLimiterService(maxAttempts: 3, windowSeconds: 60);
        var ip = "198.51.100.42";

        Assert.False(limiter.IsBlocked(ip));

        limiter.RecordFailure(ip);
        Assert.False(limiter.IsBlocked(ip));

        limiter.RecordFailure(ip);
        Assert.False(limiter.IsBlocked(ip));

        limiter.RecordFailure(ip);
        Assert.True(limiter.IsBlocked(ip));

        // Success clears the block
        limiter.RecordSuccess(ip);
        Assert.False(limiter.IsBlocked(ip));
    }

    [Fact]
    public void RateLimiterService_LocalhostIsNeverBlocked()
    {
        var limiter = new RateLimiterService(maxAttempts: 1, windowSeconds: 60);

        for (int i = 0; i < 10; i++)
        {
            limiter.RecordFailure("127.0.0.1");
            limiter.RecordFailure("::1");
            limiter.RecordFailure("localhost");
        }

        Assert.False(limiter.IsBlocked("127.0.0.1"));
        Assert.False(limiter.IsBlocked("::1"));
        Assert.False(limiter.IsBlocked("localhost"));
    }

    [Fact]
    public void WebhookService_DispatchesWithoutCrashing()
    {
        string? targetUrl = "https://example.com/nonexistent-webhook";
        var webhook = new WebhookService(() => targetUrl);

        // Should complete asynchronously without throwing exceptions
        webhook.DispatchEvent("test.event", new { status = "active", listeners = 10 });
    }

    [Fact]
    public async Task AudioStreamServer_PrometheusMetricsEndpoint_ReturnsValidExposition()
    {
        int port = 12180;
        var server = new AudioStreamServer();
        server.Start(port);

        try
        {
            var mount = server.EnsureMount("/lofi");
            mount.UpdateTitle("Lofi Girl - Chill Beats");

            using var client = new HttpClient();
            var metrics = await client.GetStringAsync($"http://127.0.0.1:{port}/metrics");

            Assert.Contains("rtsas_server_uptime_seconds", metrics);
            Assert.Contains("rtsas_stream_online{mount=\"/lofi\"}", metrics);
            Assert.Contains("rtsas_stream_listeners{mount=\"/lofi\"}", metrics);
            Assert.Contains("rtsas_stream_bitrate_kbps{mount=\"/lofi\"}", metrics);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task AudioStreamServer_EmbeddedWebDashboard_ReturnsHtml()
    {
        int port = 12181;
        var server = new AudioStreamServer();
        server.Start(port);

        try
        {
            server.EnsureMount("/rock");

            using var client = new HttpClient();
            var html = await client.GetStringAsync($"http://127.0.0.1:{port}/");

            Assert.Contains("RTSAS Station Dashboard", html);
            Assert.Contains("/rock", html);
            Assert.Contains("RadioTEDU High-Performance Audio Streaming Engine", html);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task MountPointStream_DeadAirDetection_TriggersEvent()
    {
        var mount = new MountPointStream("/detect-deadair")
        {
            DeadAirDetectionEnabled = true,
            DeadAirTimeoutSeconds = 1 // 1 second threshold for fast testing
        };

        bool deadAirTriggered = false;
        mount.OnDeadAirDetected += (m, sec) =>
        {
            deadAirTriggered = true;
        };

        mount.SetSourceConnected("127.0.0.1", "TestBot", "audio/mpeg", 128, "DeadAirTest", "Rock");

        // Send silent chunk (all zeros) exceeding 1 second threshold (128 kbps = 16,384 bytes/sec)
        var silentBytes = new byte[20000];
        mount.WriteAudioChunk(silentBytes, 0, silentBytes.Length);

        Assert.True(deadAirTriggered);
        Assert.True(mount.IsDeadAir);

        // Send active non-zero chunk to test recovery
        bool recoveredTriggered = false;
        mount.OnDeadAirRecovered += m =>
        {
            recoveredTriggered = true;
        };

        var activeBytes = new byte[20000];
        Array.Fill<byte>(activeBytes, 0xAA);
        mount.WriteAudioChunk(activeBytes, 0, activeBytes.Length);

        Assert.True(recoveredTriggered);
        Assert.False(mount.IsDeadAir);
    }

    [Fact]
    public async Task MountPointStream_GracePeriod_KeepsClientConnectedOnSourceDrop()
    {
        int port = 12182;
        var server = new AudioStreamServer
        {
            ReconnectGracePeriodSeconds = 5
        };
        server.Start(port);

        try
        {
            var mount = server.EnsureMount("/grace-test");
            mount.ReconnectGracePeriodSeconds = 5;

            // Connect DJ
            using var djClient = new TcpClient("127.0.0.1", port);
            using var djStream = djClient.GetStream();
            var djHandshake = "SOURCE /grace-test HTTP/1.0\r\nice-password: hackme\r\nContent-Type: audio/mpeg\r\n\r\n";
            var djBytes = Encoding.Latin1.GetBytes(djHandshake);
            await djStream.WriteAsync(djBytes, 0, djBytes.Length);

            var djReader = new StreamReader(djStream, Encoding.Latin1);
            var resp = await djReader.ReadLineAsync();
            Assert.Equal("HTTP/1.0 200 OK", resp);

            // Send audio
            var chunk = new byte[2048];
            Array.Fill<byte>(chunk, 0xAA);
            await djStream.WriteAsync(chunk, 0, chunk.Length);
            await Task.Delay(100);

            // Connect listener
            using var listenerClient = new TcpClient("127.0.0.1", port);
            using var listenerStream = listenerClient.GetStream();
            var listenerReq = "GET /grace-test HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n";
            var listenerBytes = Encoding.Latin1.GetBytes(listenerReq);
            await listenerStream.WriteAsync(listenerBytes, 0, listenerBytes.Length);

            var listenerReader = new StreamReader(listenerStream, Encoding.Latin1);
            var listenerResp = await listenerReader.ReadLineAsync();
            Assert.Equal("HTTP/1.0 200 OK", listenerResp);

            await Task.Delay(100);
            Assert.Equal(1, mount.ConcurrentListeners);

            // DJ disconnects
            djClient.Close();
            await Task.Delay(200);

            // Mount should be in grace period, but listener is STILL CONNECTED!
            Assert.True(mount.IsInGracePeriod);
            Assert.Equal(1, mount.ConcurrentListeners);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public void SecurityHelper_CustomEnvironmentSecretKey_DerivesKeyAndDecrypts()
    {
        var testEnvKey = "MyCustomProductionRadioSecret2026";
        Environment.SetEnvironmentVariable("RTSAS_SECRET_KEY", testEnvKey);
        try
        {
            var plain = "StationMasterPassword123!";
            var enc = SecurityHelper.EncryptSecret(plain);
            Assert.StartsWith("ENC:GCM:", enc);

            var dec = SecurityHelper.DecryptSecret(enc);
            Assert.Equal(plain, dec);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RTSAS_SECRET_KEY", null);
        }
    }

    [Fact]
    public void SecurityHelper_CorruptedDpapiBinaryPayload_ReturnsEmptyStringInsteadOfGarbage()
    {
        // Fake DPAPI binary blob starting with 0x01, 0x00, 0x00, 0x00
        var fakeDpapiBlob = new byte[] { 0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF, 0x01 };
        var encText = "ENC:" + Convert.ToBase64String(fakeDpapiBlob);

        // When DPAPI is unavailable (or fails), it must NOT return raw binary garbage
        var result = SecurityHelper.DecryptSecret(encText);
        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void StreamingClient_BufferSaturation_TriggersClientCancellationWithoutCorruption()
    {
        var client = new StreamingClient
        {
            Id = 999
        };

        var dummyData = new byte[1024];
        int successful = 0;
        int failed = 0;
        for (int i = 0; i < 300; i++)
        {
            if (client.TryEnqueue(dummyData)) successful++;
            else failed++;
        }

        Assert.True(failed >= 3);
        Assert.True(client.Cts.IsCancellationRequested);
    }

    [Fact]
    public async Task MountPointStream_GracePeriod_ExpiresAndCleansUpClients()
    {
        var mount = new MountPointStream("/grace-expire-test")
        {
            ReconnectGracePeriodSeconds = 1 // 1 second for fast test execution
        };

        mount.SetSourceConnected("127.0.0.1", "TestDJ", "audio/mpeg", 128, "GraceExpire", "Pop");

        // Manually simulate a registered client
        var fakeSocket = new TcpClient();
        var client = mount.RegisterClient("127.0.0.1", "TestListener", false, null!);
        Assert.Equal(1, mount.ConcurrentListeners);

        // Disconnect source
        mount.SetSourceDisconnected();
        Assert.True(mount.IsInGracePeriod);

        // Wait for grace period timeout (1s) + margin
        await Task.Delay(1300);

        Assert.False(mount.IsInGracePeriod);
        Assert.Equal(0, mount.ConcurrentListeners);
    }
}

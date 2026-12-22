using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Collections.Concurrent;
using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle.Tests;

public sealed class ServicesTests
{
    private static byte[] LoadWasm()
    {
        using var stream = typeof(AppServices).Assembly.GetManifestResourceStream("RtsasRattle.Core.rtsas-rattle-core.wasm")
            ?? throw new InvalidOperationException("Rattle core resource missing");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rtsas-rattle-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void SecurityHelper_Hash_Verify_And_Dpapi_RoundTrip()
    {
        var hash = SecurityHelper.HashPassword("s3cret-Pass!");
        Assert.StartsWith("PBKDF2:", hash);
        Assert.True(SecurityHelper.VerifyPassword("s3cret-Pass!", hash));
        Assert.False(SecurityHelper.VerifyPassword("wrong", hash));
        Assert.False(SecurityHelper.VerifyPassword("x", "PBKDF2:not-base64"));
        Assert.Equal("plain", SecurityHelper.DecryptSecret("plain"));
        var encrypted = SecurityHelper.EncryptSecret("hello-secret");
        Assert.StartsWith("ENC:", encrypted);
        Assert.Equal("hello-secret", SecurityHelper.DecryptSecret(encrypted));
        Assert.Equal(string.Empty, SecurityHelper.EncryptSecret(string.Empty));
        Assert.Equal(string.Empty, SecurityHelper.DecryptSecret(string.Empty));
    }

    [Fact]
    public void Config_RoundTrip_Preserves_Channel_Identity_And_Encrypts_Secrets()
    {
        var dir = TempDir();
        try
        {
            var service = new ConfigStorageService(dir);
            var settings = ConfigStorageService.GetDefaultSettings();
            var channelId = Guid.NewGuid();
            settings.DefaultPassword = "monitorPass!";
            settings.DefaultSourcePassword = "sourcePass!";
            settings.MasterAdminPassword = "masterPass!";
            settings.MasterAdminPasswordHash = SecurityHelper.HashPassword("masterPass!");
            settings.TrustedProxies = new List<string> { "127.0.0.1", "10.0.0.1" };
            settings.MaxListenersPerMount = 123;
            settings.Channels.Add(new StreamChannel
            {
                Id = channelId,
                Name = "Rock",
                Host = "127.0.0.1",
                Port = 8000,
                MountPath = "/rock",
                UseDefaultPassword = false,
                CustomPassword = "channelSecret!"
            });
            var user = settings.RemoteUsers.First(u => u.Username == "viewer");
            user.Permissions.CanViewListenerIps = true;
            service.SaveSettings(settings);

            var raw = File.ReadAllText(Path.Combine(dir, "config.json"));
            Assert.DoesNotContain("monitorPass!", raw);
            Assert.DoesNotContain("sourcePass!", raw);
            Assert.DoesNotContain("masterPass!", raw);
            Assert.DoesNotContain("channelSecret!", raw);
            Assert.DoesNotContain("viewer123", raw);

            var reloaded = new ConfigStorageService(dir).LoadSettings();
            var channel = Assert.Single(reloaded.Channels);
            Assert.Equal(channelId, channel.Id);
            Assert.Equal("Rock", channel.Name);
            Assert.Equal("/rock", channel.MountPath);
            Assert.Equal("channelSecret!", channel.CustomPassword);
            Assert.Equal("monitorPass!", reloaded.DefaultPassword);
            Assert.Equal("sourcePass!", reloaded.DefaultSourcePassword);
            Assert.Equal("masterPass!", reloaded.MasterAdminPassword);
            Assert.Equal(123, reloaded.MaxListenersPerMount);
            Assert.Contains("10.0.0.1", reloaded.TrustedProxies);
            var viewer = reloaded.RemoteUsers.First(u => u.Username == "viewer");
            Assert.True(viewer.Permissions.CanViewListenerIps);
            Assert.True(SecurityHelper.VerifyPassword("viewer123", viewer.PasswordHash));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void TinyIceImporter_ImportsMounts_AndUsesRattleFriendlyNames()
    {
        using var rattle = new RattleDecisions(LoadWasm());
        var json = """
        {
          "port": 11154,
          "hostname": "radio.example",
          "admin_user": "radiotedu",
          "trusted_proxies": ["127.0.0.1", "::1"],
          "mounts": {
            "/cazz-flac": {},
            "/radio_high": {},
            "/live": {}
          }
        }
        """;
        var result = TinyIceConfigImporter.ImportFromTinyIceJson(json, rattle, "127.0.0.1");
        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(11154, result.Port);
        Assert.Equal(2, result.TrustedProxies.Count);
        Assert.Equal(3, result.Channels.Count);
        Assert.Contains(result.Channels, c => c.MountPath == "/cazz-flac" && c.Name == "Cazz (FLAC)");
        Assert.Contains(result.Channels, c => c.MountPath == "/radio_high" && c.Name == "Radio (High)");
        Assert.Contains(result.Channels, c => c.MountPath == "/live" && c.Name == "Live");
        Assert.All(result.Channels, c => Assert.Equal("127.0.0.1", c.Host));
        var bad = TinyIceConfigImporter.ImportFromTinyIceJson("{not json", rattle);
        Assert.NotEqual(string.Empty, bad.Error);
        Assert.Empty(bad.Channels);
    }

    [Fact]
    public void MonitorParsers_Handle_Icecast_Shoutcast_And_ListenerXml()
    {
        using var rattle = new RattleDecisions(LoadWasm());
        using var monitor = new StreamMonitorService(rattle);
        var channelId = Guid.NewGuid();

        var json = """
        {
          "icestats": {
            "source": [
              { "listenurl": "http://example/rock", "listeners": 12, "listener_peak": 20, "bitrate": 320, "server_type": "audio/mpeg", "title": "Song A", "server_description": "Rock" },
              { "listenurl": "http://example/jazz", "listeners": 2, "bitrate": 128, "server_type": "audio/aacp" }
            ]
          }
        }
        """;
        var rock = monitor.ParseIcecastJson(json, "/rock", channelId, 42);
        Assert.NotNull(rock);
        Assert.True(rock!.IsOnline);
        Assert.Equal(12, rock.ConcurrentListeners);
        Assert.Equal(20, rock.PeakListeners);
        Assert.Equal(320, rock.BitRateKbps);
        Assert.Equal("MP3", rock.AudioFormat);
        Assert.Equal("Song A", rock.StreamTitle);
        var jazz = monitor.ParseIcecastJson(json, "/jazz", channelId, 42);
        Assert.NotNull(jazz);
        Assert.Equal("AAC+", jazz!.AudioFormat);
        Assert.Null(monitor.ParseIcecastJson(json, "/missing", channelId, 42));

        var xml = """
        <icestats>
          <source mount="/live">
            <listeners>7</listeners><listener_peak>9</listener_peak><max_listeners>100</max_listeners>
            <server_type>audio/ogg; codecs=opus</server_type><audio_info>channels=2;samplerate=48000;bitrate=160;opus=1</audio_info>
            <title>Live Song</title><server_description>Studio</server_description>
          </source>
        </icestats>
        """;
        var admin = monitor.ParseIcecastAdminXml(xml, "/live", channelId, 55);
        Assert.NotNull(admin);
        Assert.Equal(7, admin!.ConcurrentListeners);
        Assert.Equal("Opus", admin.AudioFormat);
        Assert.Equal(48000, admin.SampleRateHz);
        Assert.Equal(2, admin.Channels);

        var sc2 = monitor.ParseShoutcastV2Json("""
        {"streamstatus":1,"currentlisteners":5,"peaklisteners":8,"maxlisteners":100,"bitrate":128,"samprate":44100,"songtitle":"Track","servertitle":"Station","content":"audio/mpeg"}
        """, channelId, 12);
        Assert.NotNull(sc2);
        Assert.True(sc2!.IsOnline);
        Assert.Equal(5, sc2.ConcurrentListeners);
        Assert.Equal("Track", sc2.StreamTitle);
        var sc2off = monitor.ParseShoutcastV2Json("""{"streamstatus":0}""", channelId, 12);
        Assert.NotNull(sc2off);
        Assert.False(sc2off!.IsOnline);

        var sc1 = monitor.ParseShoutcastV1Html("<html><body>3,1,5,100,128,128,Artist - Song</body></html>", channelId, 9);
        Assert.NotNull(sc1);
        Assert.True(sc1!.IsOnline);
        Assert.Equal(3, sc1.ConcurrentListeners);
        Assert.Equal(128, sc1.BitRateKbps);
        Assert.Equal("Artist - Song", sc1.StreamTitle);

        var listenersXml = """
        <icestats><source mount="/live">
          <listener><IP>203.0.113.9</IP><UserAgent>VLC/3.0</UserAgent><Connected>75</Connected><ID>4</ID></listener>
        </source></icestats>
        """;
        var listeners = monitor.ParseIcecastListenersXml(listenersXml);
        var listener = Assert.Single(listeners);
        Assert.Equal(4, listener.Id);
        Assert.Equal("203.0.113.9", listener.IpAddress);
        Assert.Equal(75, listener.ConnectedSeconds);
        Assert.Equal("Remote Client", listener.Location);
        Assert.Equal("01:15", listener.FormattedConnectedTime);
    }

    [Fact]
    public void MonitorParser_Selects_Mobile_Source_And_Uses_Its_Own_Profile()
    {
        using var rattle = new RattleDecisions(LoadWasm());
        using var monitor = new StreamMonitorService(rattle);
        var id = Guid.NewGuid();
        var json = """
        {
          "icestats": {
            "source": [
              { "audio_info": "channels=2;samplerate=44100;bitrate=320", "bitrate": 320, "listeners": 140, "listenurl": "http://127.0.0.1:8000/live", "server_type": "audio/mpeg", "title": "Live" },
              { "audio_info": "channels=2;samplerate=44100;bitrate=64", "bitrate": 64, "listeners": 87, "listenurl": "http://127.0.0.1:8000/mobile.aac", "server_type": "audio/aacp", "title": "Mobile" }
            ]
          }
        }
        """;
        var mobile = monitor.ParseIcecastJson(json, "/mobile.aac", id, 10);
        Assert.NotNull(mobile);
        Assert.Equal(87, mobile!.ConcurrentListeners);
        Assert.Equal("AAC+", mobile.AudioFormat);
        Assert.Equal(64, mobile.BitRateKbps);
        Assert.Equal("Mobile", mobile.StreamTitle);
        var live = monitor.ParseIcecastJson(json, "/live", id, 10);
        Assert.NotNull(live);
        Assert.Equal(140, live!.ConcurrentListeners);
        Assert.Equal("MP3", live.AudioFormat);
        Assert.Equal(320, live.BitRateKbps);
    }

    [Fact]
    public void StreamHistory_Records_Prunes_And_Summarizes()
    {
        var dir = TempDir();
        try
        {
            var history = new StreamHistoryService(dir);
            var id = Guid.NewGuid();
            history.RecordSnapshot(id, new StreamStatus { ChannelId = id, IsOnline = true, ConcurrentListeners = 10, BitRateKbps = 320, LatencyMs = 50 }, 5);
            history.RecordSnapshot(id, new StreamStatus { ChannelId = id, IsOnline = true, ConcurrentListeners = 20, BitRateKbps = 320, LatencyMs = 70 }, 5);
            history.RecordSnapshot(id, new StreamStatus { ChannelId = id, IsOnline = false, ConcurrentListeners = 0, LatencyMs = 30 }, 5);
            var metrics = history.GetMetricsSummary(id);
            Assert.Equal(20, metrics.PeakListeners);
            Assert.Equal(15, metrics.AverageListeners);
            Assert.Equal(10, metrics.MinListeners);
            Assert.Equal(3, metrics.TotalSnapshots);
            Assert.Equal(66.7, metrics.UptimePercentage);
            Assert.True(metrics.TotalMegaBytesTransferred > 0);
            history.SaveHistory();
            var reloaded = new StreamHistoryService(dir);
            Assert.Equal(3, reloaded.Get24HourHistory(id).Count);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteApi_EndToEnd_Login_List_Add_Delete()
    {
        var dir = TempDir();
        AppServices? services = null;
        try
        {
            services = new AppServices(dir);
            var apiPort = FreePort();
            lock (services.SyncRoot)
            {
                services.Settings.StreamingServerEnabled = false;
                services.Settings.RemoteServerEnabled = true;
                services.Settings.RemoteServerPort = apiPort;
                services.Config.SaveSettings(services.Settings);
            }
            services.StartRuntime();
            using var client = new RemoteApiClient();
            var (success, error, session) = await client.LoginAsync("127.0.0.1", apiPort, "admin", "hackme");
            Assert.True(success, error);
            Assert.NotNull(session);
            Assert.Equal("SuperAdmin", session!.Role);

            var streams = await client.GetStreamsAsync();
            Assert.True(streams.Success, streams.Error);
            Assert.Empty(streams.Streams);

            var add = await client.AddChannelAsync("API Channel", "/api-test", "127.0.0.1", 8000, 0);
            Assert.True(add.Success, add.Error);
            var afterAdd = await client.GetStreamsAsync();
            Assert.True(afterAdd.Success, afterAdd.Error);
            var channel = Assert.Single(afterAdd.Streams, s => s.MountPath == "/api-test");
            Assert.Equal("API Channel", channel.Name);

            var delete = await client.DeleteChannelAsync(channel.Id);
            Assert.True(delete.Success, delete.Error);
            var afterDelete = await client.GetStreamsAsync();
            Assert.True(afterDelete.Success, afterDelete.Error);
            Assert.DoesNotContain(afterDelete.Streams, s => s.MountPath == "/api-test");

            var wrong = new RemoteApiClient();
            var bad = await wrong.LoginAsync("127.0.0.1", apiPort, "admin", "wrong-password");
            Assert.False(bad.Success);
            Assert.Contains("Incorrect username or password", bad.ErrorMessage);
            wrong.Dispose();
        }
        finally
        {
            try { services?.Dispose(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DemoFeed_Starts_And_AllDemoChannels_BecomeOnline()
    {
        var dir = TempDir();
        AppServices? services = null;
        try
        {
            services = new AppServices(dir);
            lock (services.SyncRoot)
            {
                services.Settings.StreamingServerEnabled = false;
                services.Settings.RemoteServerEnabled = false;
            }
            services.StartRuntime();
            var (ok, error) = await services.StartDemoAsync();
            Assert.True(ok, error);
            await services.RefreshStreamsAsync();
            var channels = services.GetChannelsSnapshot();
            var statuses = services.GetStatusSnapshot();
            Assert.True(channels.Count >= 5);
            var failed = new List<StreamChannel>();
            foreach (var channel in channels)
            {
                statuses.TryGetValue(channel.Id, out var channelStatus);
                if (channelStatus?.IsOnline != true)
                    failed.Add(channel);
            }
            if (failed.Count > 0)
            {
                var lines = new List<string>();
                foreach (var channel in channels)
                {
                    var s = statuses[channel.Id];
                    lines.Add($"{channel.Name}: online={s.IsOnline} msg={s.StatusMessage} fmt={s.AudioFormat} br={s.BitRateKbps} title={s.StreamTitle}");
                }
                foreach (var channel in failed)
                {
                    var individual = await services.Monitor.CheckStreamAsync(channel, "hackme", TimeSpan.FromSeconds(4));
                    lines.Add($"INDIVIDUAL {channel.Name}: online={individual.IsOnline} msg={individual.StatusMessage} fmt={individual.AudioFormat} br={individual.BitRateKbps} title={individual.StreamTitle}");
                }
                lines.Add($"CoreInUse={services.Rattle.CoreInUse} CoreError={services.Rattle.CoreError} DemoErrors={string.Join(" | ", services.DemoServerErrors)}");
                Assert.Fail(string.Join("\n", lines));
            }
            var expected = new Dictionary<string, (string format, int bitrate, string title)>
            {
                ["/live"] = ("MP3", 320, "Bohemian"),
                ["/mobile.aac"] = ("AAC+", 64, "Get Lucky"),
                ["/studio.flac"] = ("FLAC", 1411, "Sultans"),
                ["/shoutcast-v2"] = ("MP3", 192, "Every Breath"),
                ["/shoutcast-v1"] = ("MP3", 128, "Heroes")
            };
            foreach (var channel in channels)
            {
                var status = statuses[channel.Id];
                var exp = expected[channel.MountPath];
                Assert.True(exp.format == status.AudioFormat, $"{channel.Name} ({channel.MountPath}) expected format {exp.format}, got {status.AudioFormat}; listeners={status.ConcurrentListeners}; title={status.StreamTitle}");
                Assert.True(exp.bitrate == status.BitRateKbps, $"{channel.Name} ({channel.MountPath}) expected bitrate {exp.bitrate}, got {status.BitRateKbps}; listeners={status.ConcurrentListeners}; title={status.StreamTitle}");
                Assert.True(status.StreamTitle.Contains(exp.title, StringComparison.OrdinalIgnoreCase), $"{channel.Name} ({channel.MountPath}) expected title containing {exp.title}, got {status.StreamTitle}");
            }
            services.StopDemo();
            Assert.False(services.IsDemoRunning);
        }
        finally
        {
            try { services?.Dispose(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task MockStreamServer_IcecastJson_IsValid_AndReliable()
    {
        using var rattle = new RattleDecisions(LoadWasm());
        using var server = new MockStreamServer(FreePort());
        server.Start();
        using var monitor = new StreamMonitorService(rattle);
        using var http = new HttpClient();
        for (var i = 0; i < 20; i++)
        {
            var json = await http.GetStringAsync($"http://127.0.0.1:{server.Port}/status-json.xsl");
            using var doc = JsonDocument.Parse(json);
            var status = monitor.ParseIcecastJson(json, "/live", Guid.NewGuid(), 0);
            Assert.NotNull(status);
            Assert.Equal("MP3", status!.AudioFormat);
            Assert.Equal(320, status.BitRateKbps);
            Assert.Contains("Bohemian", status.StreamTitle);
        }
        var channel = new StreamChannel
        {
            Name = "Live", Host = "127.0.0.1", Port = server.Port, MountPath = "/live",
            ServerType = ServerType.Icecast, Enabled = true, UseDefaultPassword = true
        };
        var live = await monitor.CheckStreamAsync(channel, "hackme", TimeSpan.FromSeconds(4));
        Assert.True(live.IsOnline, live.StatusMessage);
        Assert.Contains("Bohemian", live.StreamTitle);
        Assert.True(server.Errors.IsEmpty, string.Join(" | ", server.Errors));
    }

    [Fact]
    public async Task MockStreamServer_CheckAllStreams_Concurrently_IsReliable()
    {
        using var rattle = new RattleDecisions(LoadWasm());
        using var server = new MockStreamServer(FreePort());
        server.Start();
        using var monitor = new StreamMonitorService(rattle);
        var trace = new ConcurrentQueue<string>();
        monitor.Trace = message => trace.Enqueue(message);
        var channels = new List<StreamChannel>
        {
            new() { Name = "Live", Host = "127.0.0.1", Port = server.Port, MountPath = "/live", ServerType = ServerType.Icecast, Enabled = true, UseDefaultPassword = true },
            new() { Name = "Mobile", Host = "127.0.0.1", Port = server.Port, MountPath = "/mobile.aac", ServerType = ServerType.Icecast, Enabled = true, UseDefaultPassword = true },
            new() { Name = "Studio", Host = "127.0.0.1", Port = server.Port, MountPath = "/studio.flac", ServerType = ServerType.Icecast, Enabled = true, UseDefaultPassword = true },
            new() { Name = "V2", Host = "127.0.0.1", Port = server.Port, MountPath = "/shoutcast-v2", ServerType = ServerType.ShoutcastV2, Enabled = true, UseDefaultPassword = true },
            new() { Name = "V1", Host = "127.0.0.1", Port = server.Port, MountPath = "/shoutcast-v1", ServerType = ServerType.ShoutcastV1, Enabled = true, UseDefaultPassword = true }
        };
        for (var round = 0; round < 8; round++)
        {
            var results = await monitor.CheckAllStreamsAsync(channels, "hackme", TimeSpan.FromSeconds(4));
            foreach (var channel in channels)
            {
                var status = results[channel.Id];
                Assert.True(status.IsOnline, $"Round {round} {channel.Name}: {status.StatusMessage}\nTRACE:\n{string.Join("\n", trace)}");
            }
        }
        Assert.True(server.Errors.IsEmpty, string.Join(" | ", server.Errors));
    }

    [Fact]
    public void UpdateService_ComparesVersions_And_DiagnosticsHelpers()
    {
        Assert.True(UpdateService.IsNewerVersion("1.0.0", "1.1.0"));
        Assert.False(UpdateService.IsNewerVersion("1.1.0", "1.0.0"));
        Assert.False(UpdateService.IsNewerVersion("1.0.0", "1.0.0"));
        Assert.False(UpdateService.IsNewerVersion("1.0.0", "not-a-version"));
        Assert.Equal("abc", Ui.Truncate("abcdef", 4)[..^1]);
        Assert.EndsWith("…", Ui.Truncate("abcdef", 4));
        Assert.Equal("1.0 KB", Ui.FormatBytes(1024));
        Assert.Equal("1.0 MB", Ui.FormatBytes(1024 * 1024));
    }
}

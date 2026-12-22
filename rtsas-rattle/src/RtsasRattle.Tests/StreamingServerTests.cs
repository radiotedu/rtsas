using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RtsasRattle.Models;
using RtsasRattle.Services;
using RtsasRattle.Services.Streaming;

namespace RtsasRattle.Tests;

public sealed class StreamingServerTests
{
    private static byte[] LoadWasm()
    {
        using var stream = typeof(AppServices).Assembly.GetManifestResourceStream("RtsasRattle.Core.rtsas-rattle-core.wasm")
            ?? throw new InvalidOperationException("Rattle core resource missing");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static RattleDecisions NewRattle() => new(LoadWasm());

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000, string? because = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return;
            await Task.Delay(25);
        }
        Assert.Fail("Condition was not met in time" + (because == null ? "" : ": " + because));
    }

    private static async Task<string> ReadHeadersRawAsync(NetworkStream stream, int timeoutMs = 4000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var bytes = new List<byte>(256);
        var one = new byte[1];
        try
        {
            while (bytes.Count < 65536)
            {
                var read = await stream.ReadAsync(one.AsMemory(), cts.Token);
                if (read <= 0)
                    break;
                bytes.Add(one[0]);
                var count = bytes.Count;
                if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n' &&
                    bytes[count - 2] == '\r' && bytes[count - 1] == '\n')
                    break;
                if (count >= 2 && bytes[count - 2] == '\n' && bytes[count - 1] == '\n')
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        return Encoding.Latin1.GetString(bytes.ToArray());
    }

    private sealed class SourceConnection : IDisposable
    {
        public TcpClient Client { get; init; } = null!;
        public NetworkStream Stream { get; init; } = null!;
        public string Response { get; init; } = string.Empty;
        public void Dispose()
        {
            try { Client.Close(); } catch { }
            try { Client.Dispose(); } catch { }
        }
    }

    private sealed class ListenerConnection : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _captureLock = new();
        private Task? _readTask;
        private long _bytesRead;

        public TcpClient Client { get; init; } = null!;
        public NetworkStream Stream { get; init; } = null!;
        public string HeaderText { get; init; } = string.Empty;
        public MemoryStream? Capture { get; init; }
        public long BytesRead => Interlocked.Read(ref _bytesRead);
        public int StatusCode
        {
            get
            {
                var first = HeaderText.Split('\n')[0].Trim();
                var parts = first.Split(' ');
                return parts.Length >= 2 && int.TryParse(parts[1], out var code) ? code : 0;
            }
        }

        public void StartReading()
        {
            _readTask = Task.Run(async () =>
            {
                var buffer = new byte[8192];
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        var read = await Stream.ReadAsync(buffer.AsMemory(), _cts.Token);
                        if (read <= 0)
                            break;
                        Interlocked.Add(ref _bytesRead, read);
                        if (Capture != null)
                        {
                            lock (_captureLock)
                                Capture.Write(buffer, 0, read);
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            });
        }

        public string CapturedLatin1()
        {
            if (Capture == null) return string.Empty;
            lock (_captureLock)
                return Encoding.Latin1.GetString(Capture.ToArray());
        }

        public async Task WaitForBytesAsync(long minimum, int timeoutMs = 4000)
        {
            await WaitUntilAsync(() => BytesRead >= minimum, timeoutMs, $"expected {minimum} bytes, got {BytesRead}");
        }

        public async Task WaitForCaptureTextAsync(string needle, int timeoutMs = 4000)
        {
            await WaitUntilAsync(() => CapturedLatin1().Contains(needle, StringComparison.Ordinal), timeoutMs, needle);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { Client.Close(); } catch { }
            try { _readTask?.Wait(1000); } catch { }
            try { Client.Dispose(); } catch { }
            _cts.Dispose();
        }
    }

    private static async Task<SourceConnection> ConnectSourceAsync(
        int port,
        string path,
        string password,
        string contentType = "audio/mpeg",
        string name = "RadioTEDU Live Studio",
        string? authorizationHeader = null,
        byte[]? initialAudio = null)
    {
        var client = new TcpClient();
        client.NoDelay = true;
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var sb = new StringBuilder();
        sb.Append($"SOURCE {path} HTTP/1.0\r\n");
        if (authorizationHeader != null)
            sb.Append($"Authorization: {authorizationHeader}\r\n");
        else
            sb.Append($"ice-password: {password}\r\n");
        sb.Append($"ice-name: {name}\r\n");
        sb.Append("ice-genre: Electro Chill\r\n");
        sb.Append("ice-bitrate: 320\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append("User-Agent: TestSource/1.0\r\n\r\n");
        var headerBytes = Encoding.Latin1.GetBytes(sb.ToString());
        if (initialAudio is { Length: > 0 })
        {
            // Send the first audio frame in the same TCP write as the handshake.
            // The host must preserve bytes read past the header terminator.
            var combined = new byte[headerBytes.Length + initialAudio.Length];
            Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
            Buffer.BlockCopy(initialAudio, 0, combined, headerBytes.Length, initialAudio.Length);
            await stream.WriteAsync(combined);
        }
        else
        {
            await stream.WriteAsync(headerBytes);
        }
        var response = await ReadHeadersRawAsync(stream);
        return new SourceConnection { Client = client, Stream = stream, Response = response };
    }

    private static async Task<ListenerConnection> ConnectListenerAsync(
        int port,
        string path,
        string userAgent = "VLC/3.0.18 LibVLC",
        string? forwardedFor = null,
        bool startReading = true,
        bool capture = false,
        int receiveBufferSize = 0)
    {
        var client = new TcpClient();
        if (receiveBufferSize > 0)
            client.ReceiveBufferSize = receiveBufferSize;
        client.NoDelay = true;
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var sb = new StringBuilder();
        sb.Append($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: {userAgent}\r\nIcy-MetaData: 1\r\n");
        if (forwardedFor != null)
            sb.Append($"X-Forwarded-For: {forwardedFor}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.Latin1.GetBytes(sb.ToString()));
        var headerText = await ReadHeadersRawAsync(stream);
        var listener = new ListenerConnection
        {
            Client = client,
            Stream = stream,
            HeaderText = headerText,
            Capture = capture ? new MemoryStream() : null
        };
        if (startReading)
            listener.StartReading();
        return listener;
    }

    private static byte[] AudioChunk(int size, byte fill)
    {
        var data = new byte[size];
        Array.Fill(data, fill);
        return data;
    }

    private static (Socket local, Socket peer) CreateConnectedPair()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var local = listener.AcceptSocket();
        listener.Stop();
        return (local, peer);
    }

    private sealed class StallingNetworkStream : NetworkStream
    {
        private readonly Socket _peer;
        public StallingNetworkStream() : this(CreateConnectedPair()) { }
        private StallingNetworkStream((Socket local, Socket peer) pair) : base(pair.local, ownsSocket: true) => _peer = pair.peer;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Delay(Timeout.Infinite, cancellationToken));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { _peer.Dispose(); } catch { }
        }
    }

    private sealed class CollectingNetworkStream : NetworkStream
    {
        private readonly MemoryStream _data = new();
        private readonly object _lock = new();
        private readonly Socket _peer;
        public CollectingNetworkStream() : this(CreateConnectedPair()) { }
        private CollectingNetworkStream((Socket local, Socket peer) pair) : base(pair.local, ownsSocket: true) => _peer = pair.peer;
        public long TotalBytes { get { lock (_lock) return _data.Length; } }
        public byte[] GetBytes() { lock (_lock) return _data.ToArray(); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_lock) _data.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            lock (_lock) _data.Write(buffer, offset, count);
            return Task.CompletedTask;
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { _peer.Dispose(); } catch { }
        }
    }

    [Fact]
    public async Task FullLifecycle_Stats_Metadata_AdminAuth_And_LocalMonitor()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = "hackme", AdminPassword = "adminpass" };
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/live", "hackme");
            using var source = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(4096, 0xAA));
            Assert.StartsWith("HTTP/1.0 200", source.Response);
            await WaitUntilAsync(() => mount.IsOnline, because: "source online");
            Assert.Equal(320, mount.BitRateKbps);
            Assert.Equal("RadioTEDU Live Studio", mount.StreamName);

            using var listener = await ConnectListenerAsync(port, "/live", "VLC/3.0.18 LibVLC", "203.0.113.88", capture: true);
            Assert.Equal(200, listener.StatusCode);
            await WaitUntilAsync(() => mount.ConcurrentListeners == 1, because: "listener registered");
            var listeners = mount.GetConnectedListeners();
            Assert.Single(listeners);
            Assert.Equal("203.0.113.88", listeners[0].IpAddress);
            Assert.Contains("VLC", listeners[0].UserAgent);
            Assert.Equal("Remote Client", listeners[0].Location);
            await listener.WaitForBytesAsync(100);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var statsJson = await http.GetStringAsync($"http://127.0.0.1:{port}/status-json.xsl");
            using (var doc = JsonDocument.Parse(statsJson))
            {
                var sourceProp = doc.RootElement.GetProperty("icestats").GetProperty("source");
                Assert.Equal(1, sourceProp.GetProperty("listeners").GetInt32());
                Assert.Equal("RadioTEDU Live Studio", sourceProp.GetProperty("server_name").GetString());
                Assert.Equal(320, sourceProp.GetProperty("bitrate").GetInt32());
            }

            var unauthorized = await http.GetAsync($"http://127.0.0.1:{port}/admin/listclients?mount=/live");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            var unauthorizedMetadata = await http.GetAsync($"http://127.0.0.1:{port}/admin/metadata?mount=/live&mode=updinfo&song=x");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedMetadata.StatusCode);

            var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:adminpass")));
            using (var metadataRequest = new HttpRequestMessage(HttpMethod.Get,
                       $"http://127.0.0.1:{port}/admin/metadata?mount=/live&mode=updinfo&song={Uri.EscapeDataString("Daft Punk - One More Time")}"))
            {
                metadataRequest.Headers.Authorization = auth;
                using var metadataResponse = await http.SendAsync(metadataRequest);
                Assert.True(metadataResponse.IsSuccessStatusCode);
            }
            Assert.Equal("Daft Punk - One More Time", mount.StreamTitle);

            using (var listRequest = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/admin/listclients?mount=/live"))
            {
                listRequest.Headers.Authorization = auth;
                using var listResponse = await http.SendAsync(listRequest);
                Assert.True(listResponse.IsSuccessStatusCode);
                var listJson = await listResponse.Content.ReadAsStringAsync();
                Assert.Contains("203.0.113.88", listJson);
            }

            using var monitor = new StreamMonitorService(rattle) { LocalServer = server };
            var status = await monitor.CheckStreamAsync(new StreamChannel
            {
                Id = Guid.NewGuid(),
                Host = "127.0.0.1",
                Port = port,
                MountPath = "/live",
                ServerType = ServerType.Icecast
            }, "hackme", TimeSpan.FromSeconds(2));
            Assert.True(status.IsOnline);
            Assert.Equal(1, status.ConcurrentListeners);
            Assert.Equal(320, status.BitRateKbps);
            Assert.Equal("Daft Punk - One More Time", status.StreamTitle);

            source.Dispose();
            await WaitUntilAsync(() => !mount.IsOnline, because: "source offline");
            await WaitUntilAsync(() => mount.ConcurrentListeners == 0, because: "listeners disconnected");
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task IcyMetadata_IsInjected_At_Interval_And_Ogg_Is_Not_Mutated()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = "hackme", AdminPassword = "adminpass" };
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/live", "hackme");
            using var source = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(4096, 0x11));
            await WaitUntilAsync(() => mount.IsOnline);
            using var listener = await ConnectListenerAsync(port, "/live", "VLC/3.0", capture: true);
            await WaitUntilAsync(() => mount.ConcurrentListeners == 1);
            mount.UpdateTitle("Daft Punk - One More Time");
            await source.Stream.WriteAsync(AudioChunk(8192, 0x22));
            await listener.WaitForCaptureTextAsync("StreamTitle='Daft Punk - One More Time';");
            var captured = listener.CapturedLatin1();
            Assert.Contains("StreamTitle='Daft Punk - One More Time';", captured);

            // Ogg must be passed through without ICY metadata framing.
            var oggMount = server.EnsureMount("/rock.ogg", "hackme");
            var oggPage = new byte[]
            {
                0x4F, 0x67, 0x67, 0x53, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x01, 0x02, 0x03, 0x04, 0x00, 0x00, 0x00, 0x00, 0xAA, 0xBB, 0xCC, 0xDD,
                0x01, 0x05, 0x01, 0x76, 0x6F, 0x72, 0x62
            };
            using var oggSource = await ConnectSourceAsync(port, "/rock.ogg", "hackme", "audio/ogg", "RadioTEDU Rock", initialAudio: oggPage);
            Assert.StartsWith("HTTP/1.0 200", oggSource.Response);
            await WaitUntilAsync(() => oggMount.IsOnline);
            using var oggListener = await ConnectListenerAsync(port, "/rock", "VLC/3.0", capture: true);
            Assert.Equal(200, oggListener.StatusCode);
            Assert.Contains("Content-Type: audio/ogg", oggListener.HeaderText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("icy-metaint", oggListener.HeaderText, StringComparison.OrdinalIgnoreCase);
            await oggSource.Stream.WriteAsync(oggPage);
            await oggListener.WaitForBytesAsync(10);
            await Task.Delay(150);
            Assert.DoesNotContain("StreamTitle=", oggListener.CapturedLatin1(), StringComparison.Ordinal);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task SlowListener_IsDropped_Without_Blocking_Source_Or_Fast_Listener()
    {
        using var rattle = NewRattle();
        var mount = new MountPointStream("/live", rattle);
        var session = mount.BeginSource("127.0.0.1", "TestSource", "audio/mpeg", 320, "Station", "Genre", "Description", string.Empty, out _);
        var fastStream = new CollectingNetworkStream();
        var slowStream = new StallingNetworkStream();
        var fastClient = mount.RegisterClient("127.0.0.1", "FastPlayer/1", false, fastStream);
        var slowClient = mount.RegisterClient("127.0.0.1", "StalledPlayer/1", false, slowStream);
        Assert.NotNull(fastClient);
        Assert.NotNull(slowClient);
        Assert.Equal(2, mount.ConcurrentListeners);

        var chunk = AudioChunk(16384, 0x44);
        for (var i = 0; i < 80; i++)
        {
            Assert.True(mount.PublishAudio(session, chunk));
            await Task.Delay(2);
        }
        await WaitUntilAsync(() => mount.ConcurrentListeners == 1, 4000, "slow listener dropped");
        var remaining = mount.GetConnectedListeners();
        Assert.Single(remaining);
        Assert.Contains("FastPlayer", remaining[0].UserAgent);
        await WaitUntilAsync(() => fastStream.TotalBytes >= 80L * 16384L, 4000, "fast listener received all audio");
        Assert.True(mount.PublishAudio(session, chunk));
        Assert.True(mount.IsOnline);
        await WaitUntilAsync(() => fastStream.TotalBytes == 81L * 16384L, 4000, "fast listener received final chunk");
        Assert.Equal(80L * 16384L + 16384L, fastStream.TotalBytes);
    }

    [Fact]
    public async Task ListenerLimit_Rejects_Extra_Listener_With_503()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = "hackme", AdminPassword = "adminpass", MaxListenersPerMount = 1 };
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/live", "hackme");
            using var source = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(1024, 0x55));
            await WaitUntilAsync(() => mount.IsOnline);
            using var first = await ConnectListenerAsync(port, "/live", "FirstPlayer/1");
            await WaitUntilAsync(() => mount.ConcurrentListeners == 1);
            using var second = await ConnectListenerAsync(port, "/live", "SecondPlayer/1");
            Assert.Equal(503, second.StatusCode);
            Assert.Equal(1, mount.ConcurrentListeners);
            Assert.True(mount.IsOnline);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task SourceReplacement_OldSourceClose_Does_Not_Take_New_Source_Offline()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = "hackme", AdminPassword = "adminpass" };
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/live", "hackme");
            using var source1 = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(4096, 0x61));
            await WaitUntilAsync(() => mount.IsOnline);
            using var source2 = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(4096, 0x62));
            Assert.StartsWith("HTTP/1.0 200", source2.Response);
            await Task.Delay(100);
            source1.Dispose();
            await Task.Delay(200);
            Assert.True(mount.IsOnline);
            using var listener = await ConnectListenerAsync(port, "/live", "VLC/3.0", capture: true);
            await WaitUntilAsync(() => mount.ConcurrentListeners == 1);
            await source2.Stream.WriteAsync(AudioChunk(4096, 0x63));
            await listener.WaitForBytesAsync(100);
            Assert.True(mount.IsOnline);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task ConcurrentListenerChurn_Does_Not_Crash_Or_Leak()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = "hackme", AdminPassword = "adminpass" };
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        server.OnServerError += message => errors.Enqueue(message);
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/live", "hackme");
            using var source = await ConnectSourceAsync(port, "/live", "hackme", initialAudio: AudioChunk(8192, 0x71));
            await WaitUntilAsync(() => mount.IsOnline);
            var tasks = Enumerable.Range(0, 40).Select(async i =>
            {
                await Task.Delay(i % 7);
                using var listener = await ConnectListenerAsync(port, "/live", $"ChurnPlayer/{i}");
                Assert.True(listener.StatusCode is 200 or 404, $"status={listener.StatusCode}, headers={listener.HeaderText}");
                await Task.Delay(10);
            }).ToArray();
            await Task.WhenAll(tasks);
            // A live stream keeps producing audio; the next write detects closed listeners.
            await source.Stream.WriteAsync(AudioChunk(4096, 0x72));
            await WaitUntilAsync(() => mount.ConcurrentListeners == 0, 4000, "listener count back to zero");
            Assert.True(mount.IsOnline);
            Assert.Empty(errors);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task SlowAndOversizedHeaders_Are_Rejected_Without_Taking_Server_Down()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        using var server = new AudioStreamServer(rattle)
        {
            DefaultSourcePassword = "hackme",
            AdminPassword = "adminpass",
            HeaderTimeout = TimeSpan.FromMilliseconds(300)
        };
        server.Start(port);
        try
        {
            using (var slow = new TcpClient())
            {
                await slow.ConnectAsync(IPAddress.Loopback, port);
                var stream = slow.GetStream();
                await stream.WriteAsync(Encoding.Latin1.GetBytes("GET /live HTTP/1.1\r\nHost: 127.0.0.1\r\n"));
                await Task.Delay(700);
                var response = await ReadHeadersRawAsync(stream, 2000);
                Assert.True(response.Length == 0 || response.StartsWith("HTTP/1.1 408", StringComparison.Ordinal));
            }

            using (var big = new TcpClient())
            {
                await big.ConnectAsync(IPAddress.Loopback, port);
                var stream = big.GetStream();
                var request = "GET /live HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Big: " + new string('a', 40000) + "\r\n\r\n";
                await stream.WriteAsync(Encoding.Latin1.GetBytes(request));
                var response = await ReadHeadersRawAsync(stream, 3000);
                // Rejecting an oversized request with unread bytes can reset the socket
                // after the first response bytes; what matters is that the server rejects
                // it and stays healthy.
                Assert.True(response.Length < 10 || response.StartsWith("HTTP/1.1 431", StringComparison.Ordinal));
            }

            Assert.True(server.IsRunning);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task SpecialPasswords_And_XmlEscaping_Are_Handled()
    {
        using var rattle = NewRattle();
        var port = FreePort();
        const string sourcePassword = "<Radio<Stream>Pass#99>";
        const string adminPassword = "<Master<Admin>Key!>";
        using var server = new AudioStreamServer(rattle) { DefaultSourcePassword = sourcePassword, AdminPassword = adminPassword };
        server.Start(port);
        try
        {
            var mount = server.EnsureMount("/rock", sourcePassword);
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"source:{sourcePassword}"));
            using var source = await ConnectSourceAsync(port, "/rock", sourcePassword, "audio/mpeg", "RadioTEDU Rock <Station>", "Basic " + basic);
            Assert.StartsWith("HTTP/1.0 200", source.Response);
            await WaitUntilAsync(() => mount.IsOnline);
            using var http = new HttpClient();
            var xml = await http.GetStringAsync($"http://127.0.0.1:{port}/admin/stats.xml");
            Assert.Contains("&lt;Station&gt;", xml);
            using var unauthorized = await http.GetAsync($"http://127.0.0.1:{port}/admin/listclients?mount=/rock");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/admin/listclients?mount=/rock");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{adminPassword}")));
            using var response = await http.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode);
        }
        finally
        {
            server.Stop();
        }
    }
}

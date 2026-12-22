using System.Net.Sockets;
using System.Text;
using RtsasRattle.Models;

namespace RtsasRattle.Services.Streaming;

public sealed class SourceSession
{
    public long Id { get; init; }
    public CancellationTokenSource Cts { get; } = new();
}

public sealed class StreamingClient
{
    private long _bytesSent;

    public long Id { get; init; }
    public string IpAddress { get; init; } = "127.0.0.1";
    public string UserAgent { get; init; } = "Generic Audio Player";
    public DateTime ConnectedSinceUtc { get; init; } = DateTime.UtcNow;
    public bool SupportsIcyMetadata { get; init; }
    public NetworkStream NetworkStream { get; init; } = null!;
    public BoundedByteQueue Queue { get; init; } = null!;
    public CancellationTokenSource Cts { get; } = new();
    public int BytesUntilNextMetadata { get; set; } = IcyMetadataInjector.DefaultMetaInterval;
    public long LastMetadataVersion { get; set; }
    public Task? WriterTask { get; set; }
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public void AddBytes(long count) => Interlocked.Add(ref _bytesSent, count);
}

/// <summary>
/// One live mount. The source ingest loop only copies into the shared ring and
/// enqueues immutable chunks into each listener's bounded queue. Every listener
/// has its own writer task, so a slow, stuck or disconnecting listener can
/// never block the encoder, the burst buffer or any sibling listener.
/// </summary>
public sealed class MountPointStream
{
    public const int BurstBufferSize = 262144;
    public const long MaxQueuedBytesPerListener = 512 * 1024;

    private readonly object _sync = new();
    private readonly RattleDecisions _rattle;
    private readonly Dictionary<long, StreamingClient> _clients = new();
    private readonly byte[] _burstBuffer = new byte[BurstBufferSize];
    private readonly MemoryStream _oggCaptureStream = new();
    private int _burstBufferWritePos;
    private int _burstBufferCount;
    private byte[]? _oggHeaderPages;
    private bool _oggHeadersCaptured;
    private bool _isOnline;
    private bool _isOggStream;
    private string _streamTitle = "RadioTEDU Live Broadcast";
    private string _streamName = "RadioTEDU Station";
    private string _streamDescription = "High Quality Live Audio Stream";
    private string _streamGenre = "Various";
    private string _contentType;
    private int _bitRateKbps = 320;
    private int _sampleRateHz = 44100;
    private int _channels = 2;
    private DateTime? _sourceConnectedAtUtc;
    private string _sourceUserAgent = string.Empty;
    private string _sourceIpAddress = string.Empty;
    private int _peakListeners;
    private long _totalBytesTransferred;
    private long _clientCounter;
    private long _sourceCounter;
    private SourceSession? _activeSource;
    private byte[] _currentMetadataFrame;
    private long _metadataVersion;

    public MountPointStream(string mountPath, RattleDecisions rattle)
    {
        _rattle = rattle;
        MountPath = mountPath.StartsWith('/') ? mountPath : "/" + mountPath;
        _contentType = RattleReference.DetectContentType(MountPath);
        _isOggStream = _contentType.Contains("ogg", StringComparison.OrdinalIgnoreCase) ||
                       _contentType.Contains("opus", StringComparison.OrdinalIgnoreCase) ||
                       MountPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase) ||
                       MountPath.EndsWith(".opus", StringComparison.OrdinalIgnoreCase);
        _currentMetadataFrame = _rattle.CreateIcyFrame(_streamTitle);
    }

    public string MountPath { get; }
    public string Password { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public bool IsOnline { get { lock (_sync) return _isOnline; } }
    public int ConcurrentListeners { get { lock (_sync) return _clients.Count; } }
    public int PeakListeners { get { lock (_sync) return _peakListeners; } }
    public string StreamTitle { get { lock (_sync) return _streamTitle; } }
    public string StreamName { get { lock (_sync) return _streamName; } }
    public string StreamGenre { get { lock (_sync) return _streamGenre; } }
    public string StreamDescription { get { lock (_sync) return _streamDescription; } }
    public string ContentType { get { lock (_sync) return _contentType; } }
    public int BitRateKbps { get { lock (_sync) return _bitRateKbps; } }
    public int SampleRateHz { get { lock (_sync) return _sampleRateHz; } }
    public int Channels { get { lock (_sync) return _channels; } }
    public DateTime? SourceConnectedAt => _sourceConnectedAtUtc;
    public long TotalBytesTransferred { get { lock (_sync) return _totalBytesTransferred; } }
    public bool IsOggStream { get { lock (_sync) return _isOggStream; } }
    public string SourceUserAgent { get { lock (_sync) return _sourceUserAgent; } }
    public string SourceIpAddress { get { lock (_sync) return _sourceIpAddress; } }

    public SourceSession BeginSource(
        string sourceIp,
        string userAgent,
        string contentType,
        int bitrate,
        string name,
        string genre,
        string description,
        string audioInfo,
        out SourceSession? replaced)
    {
        var profile = _rattle.ContentProfile(MountPath, contentType ?? string.Empty);
        var cleanName = _rattle.SanitizeHeader(name ?? string.Empty, 200);
        var cleanGenre = _rattle.SanitizeHeader(genre ?? string.Empty, 120);
        var cleanDescription = _rattle.SanitizeHeader(description ?? string.Empty, 400);
        var parsedInfo = _rattle.ParseAudioInfo(audioInfo ?? string.Empty);

        List<StreamingClient> oldClients;
        SourceSession session;
        SourceSession? old;
        lock (_sync)
        {
            _sourceCounter++;
            session = new SourceSession { Id = _sourceCounter };
            old = _activeSource;
            _activeSource = session;
            _isOnline = true;
            _sourceConnectedAtUtc = DateTime.UtcNow;
            _sourceIpAddress = sourceIp;
            _sourceUserAgent = _rattle.SanitizeHeader(userAgent ?? string.Empty, 400);
            _contentType = profile.ContentType;
            _isOggStream = profile.IsOgg;
            if (bitrate > 0) _bitRateKbps = bitrate;
            if (parsedInfo.bitrate > 0 && _bitRateKbps <= 0) _bitRateKbps = parsedInfo.bitrate;
            if (parsedInfo.samplerate > 0) _sampleRateHz = parsedInfo.samplerate;
            if (parsedInfo.channels > 0) _channels = parsedInfo.channels;
            if (cleanName.Length > 0) _streamName = cleanName;
            if (cleanGenre.Length > 0) _streamGenre = cleanGenre;
            if (cleanDescription.Length > 0) _streamDescription = cleanDescription;

            _burstBufferWritePos = 0;
            _burstBufferCount = 0;
            _oggHeaderPages = null;
            _oggHeadersCaptured = false;
            _oggCaptureStream.SetLength(0);
            _currentMetadataFrame = _rattle.CreateIcyFrame(_streamTitle);
            _metadataVersion++;
            oldClients = _clients.Values.ToList();
            _clients.Clear();
        }

        replaced = old;
        if (old != null)
        {
            try { old.Cts.Cancel(); } catch { }
        }
        DisconnectClients(oldClients);
        return session;
    }

    public bool EndSource(SourceSession session)
    {
        List<StreamingClient> clients;
        lock (_sync)
        {
            if (!ReferenceEquals(_activeSource, session))
                return false;
            _activeSource = null;
            _isOnline = false;
            _sourceConnectedAtUtc = null;
            clients = _clients.Values.ToList();
            _clients.Clear();
        }
        try { session.Cts.Cancel(); } catch { }
        DisconnectClients(clients);
        return true;
    }

    public void StopAll()
    {
        SourceSession? source;
        List<StreamingClient> clients;
        lock (_sync)
        {
            source = _activeSource;
            _activeSource = null;
            _isOnline = false;
            _sourceConnectedAtUtc = null;
            clients = _clients.Values.ToList();
            _clients.Clear();
        }
        if (source != null)
        {
            try { source.Cts.Cancel(); } catch { }
        }
        DisconnectClients(clients);
    }

    public void SetSourceDisconnected() => StopAll();

    public bool PublishAudio(SourceSession session, byte[] chunk)
    {
        if (chunk.Length == 0)
            return true;
        List<StreamingClient>? slow = null;
        lock (_sync)
        {
            if (!ReferenceEquals(_activeSource, session))
                return false;

            _totalBytesTransferred += chunk.Length;
            for (var i = 0; i < chunk.Length; i++)
            {
                _burstBuffer[_burstBufferWritePos] = chunk[i];
                _burstBufferWritePos = (_burstBufferWritePos + 1) % _burstBuffer.Length;
                if (_burstBufferCount < _burstBuffer.Length)
                    _burstBufferCount++;
            }

            if (_isOggStream && !_oggHeadersCaptured)
            {
                _oggCaptureStream.Write(chunk, 0, chunk.Length);
                var captured = _oggCaptureStream.ToArray();
                var headerLength = IcyMetadataInjector.TryParseOggHeaderLength(captured);
                if (headerLength > 0)
                {
                    _oggHeaderPages = new byte[headerLength];
                    Array.Copy(captured, 0, _oggHeaderPages, 0, headerLength);
                    _oggHeadersCaptured = true;
                }
                else if (_oggCaptureStream.Length > 65536)
                {
                    _oggHeaderPages = captured;
                    _oggHeadersCaptured = true;
                }
            }

            foreach (var client in _clients.Values)
            {
                if (!client.Queue.TryEnqueue(chunk))
                {
                    slow ??= new List<StreamingClient>();
                    slow.Add(client);
                }
            }
        }

        if (slow != null)
        {
            foreach (var client in slow)
                DisconnectClient(client.Id);
        }
        return true;
    }

    public void UpdateTitle(string newTitle)
    {
        var clean = _rattle.SanitizeHeader(newTitle ?? string.Empty, 512);
        if (clean.Length == 0)
            return;
        lock (_sync)
        {
            _streamTitle = clean;
            _currentMetadataFrame = _rattle.CreateIcyFrame(clean);
            _metadataVersion++;
        }
    }

    public StreamingClient? RegisterClient(string ipAddress, string userAgent, bool supportsIcy, NetworkStream stream)
    {
        StreamingClient? client;
        lock (_sync)
        {
            if (!_isOnline)
                return null;
            var id = Interlocked.Increment(ref _clientCounter);
            var initial = BuildInitialBytesLocked();
            var queue = new BoundedByteQueue(MaxQueuedBytesPerListener);
            if (initial.Length > 0 && !queue.TryEnqueue(initial))
                return null;
            client = new StreamingClient
            {
                Id = id,
                IpAddress = string.IsNullOrWhiteSpace(ipAddress) ? "127.0.0.1" : ipAddress,
                UserAgent = string.IsNullOrWhiteSpace(userAgent) ? "Generic Audio Player" : _rattle.SanitizeHeader(userAgent, 400),
                ConnectedSinceUtc = DateTime.UtcNow,
                SupportsIcyMetadata = supportsIcy && !_isOggStream,
                NetworkStream = stream,
                Queue = queue,
                LastMetadataVersion = _metadataVersion - 1
            };
            _clients[id] = client;
            if (_clients.Count > _peakListeners)
                _peakListeners = _clients.Count;
        }

        client.WriterTask = Task.Run(() => WriterLoopAsync(client));
        return client;
    }

    private byte[] BuildInitialBytesLocked()
    {
        using var output = new MemoryStream();
        if (_oggHeaderPages is { Length: > 0 })
            output.Write(_oggHeaderPages, 0, _oggHeaderPages.Length);
        if (_burstBufferCount <= 0)
            return output.ToArray();

        var raw = new byte[_burstBufferCount];
        var start = (_burstBufferWritePos - _burstBufferCount + _burstBuffer.Length) % _burstBuffer.Length;
        for (var i = 0; i < raw.Length; i++)
            raw[i] = _burstBuffer[(start + i) % _burstBuffer.Length];

        var syncOffset = 0;
        if (_isOggStream)
        {
            var limit = Math.Min(raw.Length - 4, 4096);
            for (var s = 0; s < limit; s++)
            {
                if (raw[s] == 0x4F && raw[s + 1] == 0x67 && raw[s + 2] == 0x67 && raw[s + 3] == 0x53)
                {
                    syncOffset = s;
                    break;
                }
            }
        }
        else
        {
            var lower = _contentType.ToLowerInvariant();
            if (raw.Length > 512 && (lower.Contains("mpeg") || lower.Contains("mp3") || lower.Contains("aac")))
            {
                var limit = Math.Min(raw.Length - 4, 2048);
                for (var s = 0; s < limit; s++)
                {
                    if (raw[s] == 0xFF && (raw[s + 1] & 0xE0) == 0xE0)
                    {
                        syncOffset = s;
                        break;
                    }
                }
            }
        }

        if (syncOffset < raw.Length)
            output.Write(raw, syncOffset, raw.Length - syncOffset);
        return output.ToArray();
    }

    private async Task WriterLoopAsync(StreamingClient client)
    {
        try
        {
            var token = client.Cts.Token;
            while (!token.IsCancellationRequested)
            {
                var chunk = await client.Queue.TakeAsync(token).ConfigureAwait(false);
                if (chunk == null)
                    break;
                await WriteChunkAsync(client, chunk, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch (Exception) { }
        finally
        {
            DisconnectClient(client.Id);
        }
    }

    private async Task WriteChunkAsync(StreamingClient client, byte[] chunk, CancellationToken token)
    {
        var stream = client.NetworkStream;
        if (!client.SupportsIcyMetadata)
        {
            await stream.WriteAsync(chunk.AsMemory(), token).ConfigureAwait(false);
            client.AddBytes(chunk.Length);
            return;
        }

        var offset = 0;
        while (offset < chunk.Length)
        {
            if (client.BytesUntilNextMetadata == 0)
            {
                byte[]? frame = null;
                long version = 0;
                lock (_sync)
                {
                    if (client.LastMetadataVersion != _metadataVersion)
                    {
                        frame = _currentMetadataFrame;
                        version = _metadataVersion;
                    }
                }
                if (frame != null)
                {
                    await stream.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
                    client.AddBytes(frame.Length);
                    client.LastMetadataVersion = version;
                }
                client.BytesUntilNextMetadata = IcyMetadataInjector.DefaultMetaInterval;
            }

            var toSend = Math.Min(chunk.Length - offset, client.BytesUntilNextMetadata);
            await stream.WriteAsync(chunk.AsMemory(offset, toSend), token).ConfigureAwait(false);
            client.AddBytes(toSend);
            offset += toSend;
            client.BytesUntilNextMetadata -= toSend;
        }
    }

    private void DisconnectClients(IEnumerable<StreamingClient> clients)
    {
        foreach (var client in clients)
        {
            try
            {
                client.Cts.Cancel();
                client.Queue.Complete();
            }
            catch { }
        }
    }

    private void DisconnectClient(long id)
    {
        StreamingClient? client;
        lock (_sync)
        {
            if (!_clients.Remove(id, out client))
                return;
        }
        try
        {
            client.Cts.Cancel();
            client.Queue.Complete();
        }
        catch { }
    }

    public bool KickClient(long id)
    {
        StreamingClient? client;
        lock (_sync)
        {
            if (!_clients.Remove(id, out client))
                return false;
        }
        try
        {
            client.Cts.Cancel();
            client.Queue.Complete();
        }
        catch { }
        return true;
    }

    public void RemoveClient(long id) => KickClient(id);

    public List<ListenerInfo> GetConnectedListeners()
    {
        List<StreamingClient> snapshot;
        lock (_sync)
            snapshot = _clients.Values.ToList();
        var now = DateTime.UtcNow;
        return snapshot.Select(c =>
        {
            string location;
            try { location = _rattle.IpLocation(c.IpAddress); }
            catch { location = RattleReference.IpLocation(c.IpAddress); }
            return new ListenerInfo
            {
                Id = c.Id,
                IpAddress = c.IpAddress,
                UserAgent = c.UserAgent,
                ConnectedSeconds = (int)Math.Max(0, (now - c.ConnectedSinceUtc).TotalSeconds),
                BytesSent = c.BytesSent,
                Location = location
            };
        }).OrderBy(l => l.Id).ToList();
    }

    public StreamStatus GetStatusSnapshot(Guid channelId)
    {
        bool online;
        int listeners, peak, bitrate, samplerate, channels;
        string title, description, contentType;
        DateTime? connectedAt;
        lock (_sync)
        {
            online = _isOnline;
            listeners = _clients.Count;
            peak = _peakListeners;
            bitrate = _bitRateKbps;
            samplerate = _sampleRateHz;
            channels = _channels;
            title = _streamTitle;
            description = _streamDescription;
            contentType = _contentType;
            connectedAt = _sourceConnectedAtUtc;
        }
        string format;
        try { format = _rattle.FormatFromMime(contentType); }
        catch { format = RattleReference.FormatFromMime(contentType); }
        return new StreamStatus
        {
            ChannelId = channelId,
            IsOnline = online,
            ConcurrentListeners = listeners,
            PeakListeners = peak,
            BitRateKbps = bitrate,
            SampleRateHz = samplerate,
            Channels = channels,
            AudioFormat = format,
            RawContentType = contentType,
            StreamTitle = title,
            ServerDescription = description,
            LatencyMs = 0,
            LastChecked = DateTime.Now,
            StatusMessage = online ? "Online (Live Ingest)" : "Offline (Awaiting DJ Source)"
        };
    }
}

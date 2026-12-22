using System.Reflection;
using RtsasRattle.Models;
using RtsasRattle.Services.Streaming;

namespace RtsasRattle.Services;

/// <summary>
/// Owns runtime services, settings and the thread-safe status cache. All
/// background work publishes immutable snapshots/events; only the UI thread
/// touches controls. Remote API mutations are marshalled to the UI context.
/// </summary>
public sealed class AppServices : IDisposable
{
    private readonly object _syncRoot = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Dictionary<Guid, StreamStatus> _statusCache = new();
    private readonly bool _ownsRattle;
    private bool _runtimeStarted;
    private bool _disposed;
    private bool _isRefreshing;
    private DateTime _lastHistorySave = DateTime.MinValue;
    private DateTime _lastRefreshAt;
    private long _lastRefreshDurationMs;
    private string? _lastRefreshError;
    private int _refreshCount;
    private MockStreamServer? _demoServer;

    public string DataDirectory { get; }
    public ConfigStorageService Config { get; }
    public AppSettings Settings { get; private set; }
    public RattleDecisions Rattle { get; }
    public AuditLogService Audit { get; }
    public StreamHistoryService History { get; }
    public StreamMonitorService Monitor { get; }
    public AudioStreamServer Streaming { get; }
    public RemoteApiServer RemoteApi { get; }
    public object SyncRoot => _syncRoot;
    public SynchronizationContext? UiContext { get; private set; }
    public List<string> StartupErrors { get; } = new();
    public bool IsRefreshing => _isRefreshing;
    public Guid? SelectedChannelId { get; set; }
    public DateTime LastRefreshAt { get { lock (_syncRoot) return _lastRefreshAt; } }
    public long LastRefreshDurationMs { get { lock (_syncRoot) return _lastRefreshDurationMs; } }
    public string? LastRefreshError { get { lock (_syncRoot) return _lastRefreshError; } }
    public int RefreshCount => Volatile.Read(ref _refreshCount);
    public bool IsDemoRunning => _demoServer?.IsRunning ?? false;
    public IReadOnlyCollection<string> DemoServerErrors => _demoServer?.Errors.ToArray() ?? Array.Empty<string>();

    public event Action<Dictionary<Guid, StreamStatus>>? StatusesUpdated;
    public event Action<AuditLogEntry>? AuditAdded;
    public event Action? RuntimeStateChanged;
    public event Action? RefreshingChanged;
    public event Action? CoreStatusChanged;
    public event Action<string>? Notice;
    public event Action<string, string>? StreamOffline;

    public AppServices(string? dataDirectory = null)
    {
        Config = new ConfigStorageService(dataDirectory);
        DataDirectory = Config.DataDirectory;
        Settings = Config.LoadSettings();
        Audit = new AuditLogService(DataDirectory);
        History = new StreamHistoryService(DataDirectory);
        var wasm = LoadEmbeddedWasm();
        Rattle = new RattleDecisions(wasm, message =>
            Audit.Log(AuditCategory.System, "", "Rattle Core", message));
        _ownsRattle = true;
        Monitor = new StreamMonitorService(Rattle);
        Streaming = new AudioStreamServer(Rattle);
        Monitor.LocalServer = Streaming;
        RemoteApi = new RemoteApiServer(this);

        foreach (var warning in Config.LastLoadWarnings)
            Audit.Log(AuditCategory.System, "", "Configuration", warning);

        Audit.OnLogAdded += entry =>
        {
            try { AuditAdded?.Invoke(entry); } catch { }
        };
        Streaming.OnSourceConnected += (mount, ip) =>
            Audit.Log(AuditCategory.StreamAlert, mount, "DJ Source Connected", $"Live broadcast feed started from {ip} on mount {mount}");
        Streaming.OnSourceDisconnected += mount =>
            Audit.Log(AuditCategory.StreamAlert, mount, "DJ Source Disconnected", $"Live broadcast feed disconnected on mount {mount}");
        Streaming.OnServerError += message =>
            Audit.Log(AuditCategory.System, "", "Streaming Server", message);
        Rattle.StatusChanged += () =>
        {
            Audit.Log(AuditCategory.System, "", "Rattle Core",
                Rattle.CoreInUse ? $"Rattle core active ({Rattle.CoreVersion})" : $"Rattle core unavailable: {Rattle.CoreError}");
            try { CoreStatusChanged?.Invoke(); } catch { }
        };
    }

    private static byte[]? LoadEmbeddedWasm()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("RtsasRattle.Core.rtsas-rattle-core.wasm");
            if (stream == null)
                return null;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public void AttachUi(SynchronizationContext context) => UiContext = context;

    public Task<T> OnUiAsync<T>(Func<T> action)
    {
        if (UiContext == null || SynchronizationContext.Current == UiContext)
            return Task.FromResult(action());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiContext.Post(_ =>
        {
            try { tcs.TrySetResult(action()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, null);
        return tcs.Task;
    }

    public void StartRuntime()
    {
        if (_runtimeStarted)
            return;
        _runtimeStarted = true;
        ApplyRuntimeSettings(restartServers: true, firstStart: true);
    }

    public void ApplyRuntimeSettings(bool restartServers, bool firstStart = false)
    {
        string defaultPassword, defaultSourcePassword, adminPassword, hostname, protocol, adminUser;
        string[] trustedProxies;
        int streamingPort, remotePort, maxListeners;
        bool streamingEnabled, remoteEnabled;
        List<StreamChannel> channels;
        lock (_syncRoot)
        {
            defaultPassword = Settings.DefaultPassword;
            defaultSourcePassword = Settings.DefaultSourcePassword;
            adminPassword = Settings.MasterAdminPassword;
            hostname = Settings.PublicDomain;
            protocol = Settings.PublicProtocol;
            adminUser = "radiotedu";
            trustedProxies = Settings.TrustedProxies.ToArray();
            streamingPort = Settings.StreamingServerPort;
            remotePort = Settings.RemoteServerPort;
            maxListeners = Settings.MaxListenersPerMount;
            streamingEnabled = Settings.StreamingServerEnabled;
            remoteEnabled = Settings.RemoteServerEnabled;
            channels = Settings.Channels.Select(c => c.Clone(false)).ToList();
        }

        Streaming.DefaultSourcePassword = defaultSourcePassword;
        Streaming.AdminPassword = adminPassword;
        Streaming.Hostname = hostname;
        Streaming.PublicProtocol = protocol;
        Streaming.AdminUser = adminUser;
        Streaming.MaxListenersPerMount = maxListeners;
        Streaming.SetTrustedProxies(trustedProxies);

        var desiredMounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            try
            {
                var normalized = Rattle.NormalizeMount(channel.MountPath);
                desiredMounts.Add(normalized);
                Streaming.EnsureMount(normalized,
                    channel.UseDefaultPassword ? defaultSourcePassword : channel.CustomPassword,
                    channel.Enabled);
            }
            catch (Exception ex)
            {
                Audit.Log(AuditCategory.System, channel.Name, "Mount Error", $"Channel mount '{channel.MountPath}' could not be registered: {ex.Message}");
            }
        }
        foreach (var mount in Streaming.GetAllMounts())
        {
            if (!desiredMounts.Contains(mount.MountPath))
                Streaming.RemoveMount(mount.MountPath);
        }

        if (streamingEnabled)
        {
            if (!Streaming.IsRunning)
            {
                try
                {
                    Streaming.Start(streamingPort);
                    StartupErrors.RemoveAll(e => e.StartsWith("Streaming server:", StringComparison.Ordinal));
                    Audit.Log(AuditCategory.System, "", "Streaming Server", $"Streaming server listening on port {streamingPort}");
                }
                catch (Exception ex)
                {
                    var message = $"Streaming server: {ex.Message}";
                    if (!StartupErrors.Contains(message)) StartupErrors.Add(message);
                    Audit.Log(AuditCategory.System, "", "Server Error", $"Could not start streaming server on port {streamingPort}: {ex.Message}");
                }
            }
            else if (restartServers && Streaming.Port != streamingPort)
            {
                try
                {
                    Streaming.Stop();
                    Streaming.Start(streamingPort);
                    Audit.Log(AuditCategory.System, "", "Streaming Server", $"Streaming server restarted on port {streamingPort}");
                }
                catch (Exception ex)
                {
                    var message = $"Streaming server: {ex.Message}";
                    if (!StartupErrors.Contains(message)) StartupErrors.Add(message);
                    Audit.Log(AuditCategory.System, "", "Server Error", $"Could not restart streaming server on port {streamingPort}: {ex.Message}");
                }
            }
        }
        else if (Streaming.IsRunning)
        {
            Streaming.Stop();
            Audit.Log(AuditCategory.System, "", "Streaming Server", "Streaming server stopped");
        }

        if (remoteEnabled)
        {
            if (!RemoteApi.IsRunning)
            {
                try
                {
                    RemoteApi.Start(remotePort);
                    StartupErrors.RemoveAll(e => e.StartsWith("Remote API:", StringComparison.Ordinal));
                }
                catch (Exception ex)
                {
                    var message = $"Remote API: {ex.Message}";
                    if (!StartupErrors.Contains(message)) StartupErrors.Add(message);
                    Audit.Log(AuditCategory.System, "", "Server Error", $"Could not start Remote API on port {remotePort}: {ex.Message}");
                }
            }
            else if (restartServers && RemoteApi.Port != remotePort)
            {
                try
                {
                    RemoteApi.Stop();
                    RemoteApi.Start(remotePort);
                }
                catch (Exception ex)
                {
                    var message = $"Remote API: {ex.Message}";
                    if (!StartupErrors.Contains(message)) StartupErrors.Add(message);
                    Audit.Log(AuditCategory.System, "", "Server Error", $"Could not restart Remote API on port {remotePort}: {ex.Message}");
                }
            }
        }
        else if (RemoteApi.IsRunning)
        {
            RemoteApi.Stop();
        }

        try { RuntimeStateChanged?.Invoke(); } catch { }
    }

    public void PersistAndApply(bool restartServers = false)
    {
        lock (_syncRoot)
            Config.SaveSettings(Settings);
        ApplyRuntimeSettings(restartServers);
    }

    public Dictionary<Guid, StreamStatus> GetStatusSnapshot()
    {
        lock (_syncRoot)
            return new Dictionary<Guid, StreamStatus>(_statusCache);
    }

    public List<StreamChannel> GetChannelsSnapshot()
    {
        lock (_syncRoot)
            return Settings.Channels.Select(c => c.Clone(false)).ToList();
    }

    public List<RemoteUser> GetRemoteUsersSnapshot()
    {
        lock (_syncRoot)
            return Settings.RemoteUsers.Select(u => u.Clone()).ToList();
    }

    public string GetPublicStreamUrl(string mountPath, bool includeExtension = true)
    {
        string protocol, domain;
        lock (_syncRoot)
        {
            protocol = string.IsNullOrWhiteSpace(Settings.PublicProtocol) ? "https" : Settings.PublicProtocol;
            domain = string.IsNullOrWhiteSpace(Settings.PublicDomain) ? "stream.radiotedu.com" : Settings.PublicDomain;
        }
        var cleanMount = mountPath.StartsWith('/') ? mountPath : "/" + mountPath;
        return $"{protocol}://{domain}{cleanMount}";
    }

    public async Task RefreshStreamsAsync(bool manual = false)
    {
        if (_disposed)
            return;
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        if (_disposed)
        {
            _refreshGate.Release();
            return;
        }

        List<StreamChannel> channels;
        string defaultPassword;
        int timeoutSeconds, intervalSeconds;
        lock (_syncRoot)
        {
            channels = Settings.Channels.Select(c => c.Clone(false)).ToList();
            defaultPassword = Settings.DefaultPassword;
            timeoutSeconds = Math.Clamp(Settings.RequestTimeoutSeconds, 1, 30);
            intervalSeconds = Math.Clamp(Settings.PollingIntervalSeconds, 1, 300);
        }

        _isRefreshing = true;
        _lastRefreshError = null;
        try { RefreshingChanged?.Invoke(); } catch { }
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var results = await Monitor.CheckAllStreamsAsync(channels, defaultPassword, TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false);
            var offlineAlerts = new List<(string name, string mount, string message)>();
            var restoredAlerts = new List<(string name, string mount, StreamStatus status)>();
            lock (_syncRoot)
            {
                foreach (var channel in channels)
                {
                    if (!results.TryGetValue(channel.Id, out var status))
                        continue;
                    if (_statusCache.TryGetValue(channel.Id, out var previous))
                    {
                        if (previous.IsOnline && !status.IsOnline)
                            offlineAlerts.Add((channel.Name, channel.MountPath, status.StatusMessage));
                        else if (!previous.IsOnline && status.IsOnline)
                            restoredAlerts.Add((channel.Name, channel.MountPath, status));
                    }
                    _statusCache[channel.Id] = status;
                    History.RecordSnapshot(channel.Id, status, intervalSeconds, channel.Name);
                }
                _lastRefreshAt = DateTime.Now;
                _lastRefreshDurationMs = stopwatch.ElapsedMilliseconds;
            }

            foreach (var (name, mount, message) in offlineAlerts)
            {
                Audit.LogStreamAlert(name, mount, $"Went OFFLINE ({message})");
                try { StreamOffline?.Invoke(name, message); } catch { }
            }
            foreach (var (name, mount, status) in restoredAlerts)
            {
                Audit.Log(AuditCategory.StreamAlert, name, "Stream Restored",
                    $"Back ONLINE ({status.AudioFormat} @ {status.BitRateKbps}k, {status.ConcurrentListeners} listeners)");
            }

            if ((DateTime.UtcNow - _lastHistorySave).TotalSeconds >= 30)
            {
                History.SaveHistory();
                _lastHistorySave = DateTime.UtcNow;
            }
            Interlocked.Increment(ref _refreshCount);
        }
        catch (Exception ex)
        {
            _lastRefreshError = ex.Message;
            Audit.Log(AuditCategory.System, "", "Refresh Error", ex.Message);
        }
        finally
        {
            _isRefreshing = false;
            try { RefreshingChanged?.Invoke(); } catch { }
            try { StatusesUpdated?.Invoke(GetStatusSnapshot()); } catch { }
            _refreshGate.Release();
        }
    }

    public async Task<(bool Success, StreamChannel? Channel, string? Error)> AddChannelFromRemoteAsync(StreamChannel newChannel)
    {
        var result = await OnUiAsync(() =>
        {
            lock (_syncRoot)
            {
                if (Settings.Channels.Any(c => c.MountPath.Equals(newChannel.MountPath, StringComparison.OrdinalIgnoreCase)))
                    return (false, (StreamChannel?)null, "A channel with this mount path already exists.");
                newChannel.Id = Guid.NewGuid();
                newChannel.CreatedAt = DateTime.UtcNow;
                Settings.Channels.Add(newChannel);
                try
                {
                    Config.SaveSettings(Settings);
                }
                catch (Exception ex)
                {
                    Settings.Channels.Remove(newChannel);
                    return (false, (StreamChannel?)null, ex.Message);
                }
            }
            ApplyRuntimeSettings(restartServers: false);
            Audit.LogChannelAdded(newChannel);
            _ = RefreshStreamsAsync();
            return (true, newChannel, (string?)null);
        }).ConfigureAwait(false);
        return result;
    }

    public async Task<(bool Success, string? Error)> DeleteChannelFromRemoteAsync(Guid channelId)
    {
        var result = await OnUiAsync(() =>
        {
            StreamChannel? existing;
            lock (_syncRoot)
            {
                existing = Settings.Channels.FirstOrDefault(c => c.Id == channelId);
                if (existing == null)
                    return (false, "Channel not found.");
                Settings.Channels.Remove(existing);
                try
                {
                    Config.SaveSettings(Settings);
                }
                catch (Exception ex)
                {
                    Settings.Channels.Add(existing);
                    return (false, ex.Message);
                }
            }
            ApplyRuntimeSettings(restartServers: false);
            Audit.LogChannelDeleted(existing);
            _ = RefreshStreamsAsync();
            return (true, (string?)null);
        }).ConfigureAwait(false);
        return result;
    }

    public async Task<(bool Success, string Error)> StartDemoAsync()
    {
        if (IsDemoRunning)
            return (true, string.Empty);
        var server = new MockStreamServer(8000);
        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        _demoServer = server;
        var added = 0;
        lock (_syncRoot)
        {
            void AddDemo(string name, string mount, ServerType type)
            {
                if (Settings.Channels.Any(c => c.MountPath.Equals(mount, StringComparison.OrdinalIgnoreCase)))
                    return;
                Settings.Channels.Add(new StreamChannel
                {
                    Name = name,
                    Host = "127.0.0.1",
                    Port = 8000,
                    MountPath = mount,
                    ServerType = type,
                    UseDefaultPassword = true,
                    Enabled = true,
                    CreatedAt = DateTime.UtcNow
                });
                added++;
            }
            AddDemo("Demo Main · MP3 320", "/live", ServerType.Icecast);
            AddDemo("Demo Mobile · AAC+ 64", "/mobile.aac", ServerType.Icecast);
            AddDemo("Demo Studio · FLAC", "/studio.flac", ServerType.Icecast);
            AddDemo("Demo SHOUTcast v2", "/shoutcast-v2", ServerType.ShoutcastV2);
            AddDemo("Demo SHOUTcast v1", "/shoutcast-v1", ServerType.ShoutcastV1);
            try
            {
                Config.SaveSettings(Settings);
            }
            catch (Exception ex)
            {
                server.Stop();
                _demoServer = null;
                return (false, "Could not save demo channels: " + ex.Message);
            }
        }
        ApplyRuntimeSettings(restartServers: false);
        Audit.Log(AuditCategory.System, "Demo Feed", "Started", $"Local demo feed started on 127.0.0.1:8000 ({added} new demo channel(s)).");
        await RefreshStreamsAsync();
        return (true, string.Empty);
    }

    public void StopDemo()
    {
        if (_demoServer == null)
            return;
        _demoServer.Stop();
        _demoServer = null;
        Audit.Log(AuditCategory.System, "Demo Feed", "Stopped", "Local demo feed on 127.0.0.1:8000 was stopped.");
    }

    public async Task<(StreamChannel? Channel, List<ListenerInfo> Listeners, string? Error)> GetListenersForRemoteAsync(Guid channelId)
    {
        StreamChannel? channel;
        string defaultPassword;
        lock (_syncRoot)
        {
            channel = Settings.Channels.FirstOrDefault(c => c.Id == channelId)?.Clone(false);
            defaultPassword = Settings.DefaultPassword;
        }
        if (channel == null)
            return (null, new List<ListenerInfo>(), "Channel not found.");
        try
        {
            var listeners = await Monitor.GetListenersAsync(channel, defaultPassword, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return (channel, listeners, null);
        }
        catch (Exception ex)
        {
            return (channel, new List<ListenerInfo>(), ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _demoServer?.Stop(); _demoServer = null; } catch { }
        try { RemoteApi.Dispose(); } catch { }
        try { Streaming.Dispose(); } catch { }
        try { History.SaveHistory(); } catch { }
        try { Monitor.Dispose(); } catch { }
        if (_ownsRattle)
        {
            try { Rattle.Dispose(); } catch { }
        }
    }
}

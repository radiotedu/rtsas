namespace RtsasRattle.Models;

public enum ServerType
{
    Auto = 0,
    Icecast = 1,
    ShoutcastV1 = 2,
    ShoutcastV2 = 3,
    DirectStream = 4
}

public sealed class StreamChannel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8000;
    public string MountPath { get; set; } = "/stream";
    public ServerType ServerType { get; set; } = ServerType.Auto;
    public bool UseDefaultPassword { get; set; } = true;
    public string CustomPassword { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public string FormattedUrl
    {
        get
        {
            var host = string.IsNullOrWhiteSpace(Host) ? "localhost" : Host.Trim();
            var path = MountPath.StartsWith('/') ? MountPath : "/" + MountPath;
            return $"http://{host}:{Port}{path}";
        }
    }

    public StreamChannel Clone(bool newIdentity = true)
    {
        return new StreamChannel
        {
            Id = newIdentity ? Guid.NewGuid() : Id,
            Name = Name,
            Host = Host,
            Port = Port,
            MountPath = MountPath,
            ServerType = ServerType,
            UseDefaultPassword = UseDefaultPassword,
            CustomPassword = CustomPassword,
            Enabled = Enabled,
            CreatedAt = newIdentity ? DateTime.UtcNow : CreatedAt
        };
    }
}

public sealed class AppSettings
{
    public string DefaultPassword { get; set; } = "hackme";
    public string MasterAdminPasswordHash { get; set; } = string.Empty;
    public string MasterAdminPassword { get; set; } = "hackme";
    public int PollingIntervalSeconds { get; set; } = 5;
    public int RequestTimeoutSeconds { get; set; } = 4;
    public bool AutoRefreshEnabled { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = false;
    public bool NotifyOnStreamOffline { get; set; } = true;
    public bool RemoteServerEnabled { get; set; } = true;
    public int RemoteServerPort { get; set; } = 8080;
    public bool StreamingServerEnabled { get; set; } = true;
    public int StreamingServerPort { get; set; } = 11154;
    public string DefaultSourcePassword { get; set; } = "hackme";
    public List<string> TrustedProxies { get; set; } = new() { "127.0.0.1", "::1", "localhost" };
    public List<RemoteUser> RemoteUsers { get; set; } = new();
    public List<StreamChannel> Channels { get; set; } = new();
    public string PublicDomain { get; set; } = "stream.radiotedu.com";
    public string PublicProtocol { get; set; } = "https";
    public bool DarkModeEnabled { get; set; } = true;
    public int MaxListenersPerMount { get; set; } = 2000;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public int WindowLeft { get; set; } = -1;
    public int WindowTop { get; set; } = -1;
    public bool IsMaximized { get; set; } = false;
}

public sealed class StreamStatus
{
    public Guid ChannelId { get; set; }
    public bool IsOnline { get; set; }
    public int ConcurrentListeners { get; set; }
    public int PeakListeners { get; set; }
    public int MaxListeners { get; set; }
    public string AudioFormat { get; set; } = "Unknown";
    public int BitRateKbps { get; set; }
    public int SampleRateHz { get; set; }
    public int Channels { get; set; }
    public string StreamTitle { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public long LatencyMs { get; set; }
    public DateTime LastChecked { get; set; } = DateTime.MinValue;
    public string StatusMessage { get; set; } = "Not checked";
    public string RawContentType { get; set; } = string.Empty;

    public static StreamStatus Offline(Guid channelId, string message, long latencyMs = 0)
    {
        return new StreamStatus
        {
            ChannelId = channelId,
            IsOnline = false,
            ConcurrentListeners = 0,
            AudioFormat = "-",
            BitRateKbps = 0,
            LatencyMs = latencyMs,
            LastChecked = DateTime.Now,
            StatusMessage = message
        };
    }
}

public sealed class ListenerInfo
{
    public long Id { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public int ConnectedSeconds { get; set; }
    public long BytesSent { get; set; }
    public string Location { get; set; } = "Unknown";

    public string FormattedConnectedTime
    {
        get
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, ConnectedSeconds));
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public string CleanUserAgent =>
        string.IsNullOrWhiteSpace(UserAgent) ? "Unknown Player" : UserAgent.Trim();
}

public sealed class StreamSnapshotLog
{
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public Guid ChannelId { get; set; }
    public bool IsOnline { get; set; }
    public int Listeners { get; set; }
    public int BitRateKbps { get; set; }
    public long LatencyMs { get; set; }
    public double MegaBytesTransferred { get; set; }
    public string SongTitle { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
}

public sealed class Stream24HourMetrics
{
    public int PeakListeners { get; set; }
    public double AverageListeners { get; set; }
    public int MinListeners { get; set; }
    public double TotalMegaBytesTransferred { get; set; }
    public double UptimePercentage { get; set; }
    public double AverageLatencyMs { get; set; }
    public int TotalSnapshots { get; set; }
}

public enum AuditCategory
{
    ConfigChange,
    AuthChange,
    ChannelManagement,
    StreamAlert,
    System
}

public sealed class AuditLogEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public AuditCategory Category { get; set; } = AuditCategory.ConfigChange;
    public string ChannelName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;

    public string FormattedTimestamp => Timestamp.ToString("yyyy-MM-dd HH:mm:ss");

    public string CategoryDisplayName => Category switch
    {
        AuditCategory.ConfigChange => "CONFIG",
        AuditCategory.AuthChange => "AUTH",
        AuditCategory.ChannelManagement => "CHANNEL",
        AuditCategory.StreamAlert => "ALERT",
        AuditCategory.System => "SYSTEM",
        _ => "INFO"
    };

    public override string ToString()
    {
        var target = string.IsNullOrWhiteSpace(ChannelName) ? "" : $" [{ChannelName}]";
        return $"[{FormattedTimestamp}] [{CategoryDisplayName}]{target} {Action}: {Details}";
    }
}

public sealed class RemotePermissions
{
    public bool CanViewStatus { get; set; } = true;
    public bool CanViewLogs { get; set; } = true;
    public bool CanViewListenerIps { get; set; } = false;
    public bool CanRefreshStreams { get; set; } = true;
    public bool CanManageChannels { get; set; } = false;
    public bool CanViewAuditLogs { get; set; } = false;

    public int ToMask()
    {
        var mask = 0;
        if (CanViewStatus) mask |= 1;
        if (CanViewLogs) mask |= 2;
        if (CanViewListenerIps) mask |= 4;
        if (CanRefreshStreams) mask |= 8;
        if (CanManageChannels) mask |= 16;
        if (CanViewAuditLogs) mask |= 32;
        return mask;
    }

    public static RemotePermissions FromMask(int mask) => new()
    {
        CanViewStatus = (mask & 1) != 0,
        CanViewLogs = (mask & 2) != 0,
        CanViewListenerIps = (mask & 4) != 0,
        CanRefreshStreams = (mask & 8) != 0,
        CanManageChannels = (mask & 16) != 0,
        CanViewAuditLogs = (mask & 32) != 0
    };

    public RemotePermissions Clone() => FromMask(ToMask());
}

public sealed class RemoteUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string PlainPassword { get; set; } = string.Empty;
    public string RoleName { get; set; } = "Standard Viewer";
    public bool IsActive { get; set; } = true;
    public RemotePermissions Permissions { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public RemoteUser Clone() => new()
    {
        Id = Id,
        Username = Username,
        PasswordHash = PasswordHash,
        PlainPassword = PlainPassword,
        RoleName = RoleName,
        IsActive = IsActive,
        Permissions = Permissions.Clone(),
        CreatedAt = CreatedAt
    };
}

public sealed class UpdateInfo
{
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;
    public bool IsUpdateAvailable { get; set; }
    public string ReleaseNotes { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public DateTime? PublishedAt { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
}

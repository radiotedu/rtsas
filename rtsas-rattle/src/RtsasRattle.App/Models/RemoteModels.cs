namespace RtsasRattle.Models;

public sealed class RemoteUserSession
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = "Standard Viewer";
    public RemotePermissions Permissions { get; set; } = new();
}

public sealed class RemoteStreamItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string MountPath { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string ServerType { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool IsOnline { get; set; }
    public int ConcurrentListeners { get; set; }
    public int PeakListeners { get; set; }
    public int BitRateKbps { get; set; }
    public string AudioFormat { get; set; } = string.Empty;
    public string StreamTitle { get; set; } = string.Empty;
    public long LatencyMs { get; set; }
    public DateTime? LastChecked { get; set; }
}

public sealed class RemoteSnapshotLog
{
    public DateTime Timestamp { get; set; }
    public Guid ChannelId { get; set; }
    public bool IsOnline { get; set; }
    public int Listeners { get; set; }
    public int BitRateKbps { get; set; }
    public long LatencyMs { get; set; }
    public double MegaBytesTransferred { get; set; }
    public string SongTitle { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
}

public sealed class Remote24HourMetrics
{
    public int PeakListeners { get; set; }
    public double AverageListeners { get; set; }
    public int MinListeners { get; set; }
    public double TotalMegaBytesTransferred { get; set; }
    public double UptimePercentage { get; set; }
    public double AverageLatencyMs { get; set; }
    public int TotalSnapshots { get; set; }
}

public sealed class RemoteListenerInfo
{
    public long Id { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public int ConnectedSeconds { get; set; }
    public long BytesSent { get; set; }
    public string Location { get; set; } = "Remote Client";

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

public sealed class RemoteAuditEntry
{
    public DateTime Timestamp { get; set; }
    public int Category { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;

    public string FormattedTimestamp => Timestamp.ToString("yyyy-MM-dd HH:mm:ss");
    public string CategoryDisplayName => Category switch
    {
        0 => "CONFIG",
        1 => "AUTH",
        2 => "CHANNEL",
        3 => "ALERT",
        4 => "SYSTEM",
        _ => "INFO"
    };
}

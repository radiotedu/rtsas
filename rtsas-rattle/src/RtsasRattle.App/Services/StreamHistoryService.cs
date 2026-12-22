using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed class StreamHistoryService
{
    private readonly Dictionary<Guid, List<StreamSnapshotLog>> _history = new();
    private readonly string _storagePath;
    private readonly object _lock = new();

    public StreamHistoryService(string? dataDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RTSAS-Rattle")
            : dataDirectory;
        Directory.CreateDirectory(directory);
        _storagePath = Path.Combine(directory, "history_24h.json");
        LoadHistory();
    }

    public void RecordSnapshot(Guid channelId, StreamStatus status, int intervalSeconds, string channelName = "")
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(channelId, out var list))
            {
                list = new List<StreamSnapshotLog>();
                _history[channelId] = list;
            }

            double mbSlice = 0;
            if (status.IsOnline && status.BitRateKbps > 0 && status.ConcurrentListeners > 0)
            {
                var bytesPerSec = status.BitRateKbps * 1000.0 / 8.0 * status.ConcurrentListeners;
                mbSlice = bytesPerSec * intervalSeconds / (1024.0 * 1024.0);
            }

            list.Add(new StreamSnapshotLog
            {
                Timestamp = DateTime.Now,
                ChannelId = channelId,
                IsOnline = status.IsOnline,
                Listeners = status.ConcurrentListeners,
                BitRateKbps = status.BitRateKbps,
                LatencyMs = status.LatencyMs,
                MegaBytesTransferred = mbSlice,
                SongTitle = status.StreamTitle,
                StatusMessage = status.StatusMessage
            });
            PruneOldLogs(list);
        }
    }

    public List<StreamSnapshotLog> Get24HourHistory(Guid channelId, string? fallbackName = null, StreamStatus? currentStatus = null)
    {
        lock (_lock)
        {
            return _history.TryGetValue(channelId, out var list)
                ? list.OrderBy(s => s.Timestamp).Select(Clone).ToList()
                : new List<StreamSnapshotLog>();
        }
    }

    public Stream24HourMetrics GetMetricsSummary(Guid channelId)
    {
        var logs = Get24HourHistory(channelId);
        if (logs.Count == 0)
        {
            return new Stream24HourMetrics
            {
                PeakListeners = 0,
                MinListeners = 0,
                AverageListeners = 0,
                TotalMegaBytesTransferred = 0,
                UptimePercentage = 0,
                AverageLatencyMs = 0,
                TotalSnapshots = 0
            };
        }

        var onlineLogs = logs.Where(l => l.IsOnline).ToList();
        return new Stream24HourMetrics
        {
            PeakListeners = logs.Max(l => l.Listeners),
            MinListeners = onlineLogs.Count > 0 ? onlineLogs.Min(l => l.Listeners) : 0,
            AverageListeners = onlineLogs.Count > 0 ? Math.Round(onlineLogs.Average(l => l.Listeners), 1) : 0,
            TotalMegaBytesTransferred = Math.Round(logs.Sum(l => l.MegaBytesTransferred), 2),
            UptimePercentage = Math.Round((double)onlineLogs.Count / logs.Count * 100.0, 1),
            AverageLatencyMs = onlineLogs.Count > 0 ? Math.Round(onlineLogs.Average(l => l.LatencyMs), 1) : 0,
            TotalSnapshots = logs.Count
        };
    }

    private static void PruneOldLogs(List<StreamSnapshotLog> list)
    {
        var cutoff = DateTime.Now.AddHours(-24);
        list.RemoveAll(l => l.Timestamp < cutoff);
    }

    public void SaveHistory()
    {
        try
        {
            lock (_lock)
            {
                var dict = new Dictionary<string, List<StreamSnapshotLog>>();
                foreach (var (key, value) in _history)
                    dict[key.ToString()] = value;
                var json = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
                var temp = _storagePath + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, _storagePath, overwrite: true);
            }
        }
        catch
        {
            // History persistence is best effort and must never stop the app.
        }
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(_storagePath))
                return;
            var json = File.ReadAllText(_storagePath);
            var dict = JsonSerializer.Deserialize<Dictionary<string, List<StreamSnapshotLog>>>(json);
            if (dict == null)
                return;
            foreach (var (key, value) in dict)
            {
                if (!Guid.TryParse(key, out var guid) || value == null)
                    continue;
                PruneOldLogs(value);
                _history[guid] = value;
            }
        }
        catch
        {
            // Corrupt history is ignored; live monitoring rebuilds it.
        }
    }

    private static StreamSnapshotLog Clone(StreamSnapshotLog s) => new()
    {
        Timestamp = s.Timestamp,
        ChannelId = s.ChannelId,
        IsOnline = s.IsOnline,
        Listeners = s.Listeners,
        BitRateKbps = s.BitRateKbps,
        LatencyMs = s.LatencyMs,
        MegaBytesTransferred = s.MegaBytesTransferred,
        SongTitle = s.SongTitle,
        StatusMessage = s.StatusMessage
    };
}

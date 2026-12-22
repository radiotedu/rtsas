using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

public sealed class AuditLogService
{
    private readonly List<AuditLogEntry> _entries = new();
    private readonly string _storagePath;
    private readonly object _lock = new();

    public event Action<AuditLogEntry>? OnLogAdded;

    public AuditLogService(string? dataDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RTSAS-Rattle")
            : dataDirectory;
        Directory.CreateDirectory(directory);
        _storagePath = Path.Combine(directory, "audit_logs.json");
        LoadLogs();
        if (_entries.Count == 0)
            Log(AuditCategory.System, "", "System Initialized", "RTSAS Rattle Edition started.");
    }

    public void Log(AuditCategory category, string channelName, string action, string details)
    {
        var entry = new AuditLogEntry
        {
            Timestamp = DateTime.Now,
            Category = category,
            ChannelName = channelName,
            Action = action,
            Details = details
        };

        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > 2000)
                _entries.RemoveRange(0, _entries.Count - 2000);
            SaveLogsLocked();
        }

        try { OnLogAdded?.Invoke(entry); } catch { /* audit listeners must never crash the caller */ }
    }

    public void LogChannelAdded(StreamChannel ch)
    {
        var auth = ch.UseDefaultPassword ? "Default Password" : "Custom Password";
        Log(AuditCategory.ChannelManagement, ch.Name, "Channel Created",
            $"Added new channel '{ch.Name}' (Mount: {ch.MountPath}, Server: {ch.Host}:{ch.Port}, Type: {ch.ServerType}, Auth: {auth})");
    }

    public void LogChannelModified(StreamChannel oldCh, StreamChannel newCh)
    {
        var changes = new List<string>();
        if (oldCh.Name != newCh.Name) changes.Add($"Label: '{oldCh.Name}' -> '{newCh.Name}'");
        if (oldCh.MountPath != newCh.MountPath) changes.Add($"Mount Path: '{oldCh.MountPath}' -> '{newCh.MountPath}'");
        if (oldCh.Host != newCh.Host || oldCh.Port != newCh.Port)
            changes.Add($"Server: '{oldCh.Host}:{oldCh.Port}' -> '{newCh.Host}:{newCh.Port}'");
        if (oldCh.ServerType != newCh.ServerType) changes.Add($"Type: {oldCh.ServerType} -> {newCh.ServerType}");
        if (oldCh.UseDefaultPassword != newCh.UseDefaultPassword ||
            (!newCh.UseDefaultPassword && oldCh.CustomPassword != newCh.CustomPassword))
        {
            var oldAuth = oldCh.UseDefaultPassword ? "Default" : "Custom Password";
            var newAuth = newCh.UseDefaultPassword ? "Default" : "Custom Password (Updated)";
            changes.Add($"Authentication: {oldAuth} -> {newAuth}");
        }
        if (oldCh.Enabled != newCh.Enabled)
            changes.Add($"Monitoring: {(oldCh.Enabled ? "Enabled" : "Disabled")} -> {(newCh.Enabled ? "Enabled" : "Disabled")}");
        if (changes.Count > 0)
            Log(AuditCategory.ConfigChange, newCh.Name, "Configuration Modified", string.Join("; ", changes));
    }

    public void LogChannelDeleted(StreamChannel ch) =>
        Log(AuditCategory.ChannelManagement, ch.Name, "Channel Deleted", $"Removed channel '{ch.Name}' ({ch.MountPath})");

    public void LogChannelToggled(StreamChannel ch, bool newState) =>
        Log(AuditCategory.ConfigChange, ch.Name, "Monitoring Toggled", $"Channel monitoring set to {(newState ? "ACTIVE" : "PAUSED")}");

    public void LogGlobalSettingsChanged(AppSettings oldSettings, AppSettings newSettings)
    {
        var changes = new List<string>();
        if (oldSettings.DefaultPassword != newSettings.DefaultPassword) changes.Add("Global default password updated");
        if (oldSettings.DefaultSourcePassword != newSettings.DefaultSourcePassword) changes.Add("Default source password updated");
        if (oldSettings.MasterAdminPassword != newSettings.MasterAdminPassword) changes.Add("Master admin password updated");
        if (oldSettings.PollingIntervalSeconds != newSettings.PollingIntervalSeconds)
            changes.Add($"Refresh interval: {oldSettings.PollingIntervalSeconds}s -> {newSettings.PollingIntervalSeconds}s");
        if (oldSettings.RequestTimeoutSeconds != newSettings.RequestTimeoutSeconds)
            changes.Add($"Timeout: {oldSettings.RequestTimeoutSeconds}s -> {newSettings.RequestTimeoutSeconds}s");
        if (oldSettings.StreamingServerEnabled != newSettings.StreamingServerEnabled ||
            oldSettings.StreamingServerPort != newSettings.StreamingServerPort)
            changes.Add($"Streaming server: {(oldSettings.StreamingServerEnabled ? oldSettings.StreamingServerPort.ToString() : "disabled")} -> {(newSettings.StreamingServerEnabled ? newSettings.StreamingServerPort.ToString() : "disabled")}");
        if (oldSettings.RemoteServerEnabled != newSettings.RemoteServerEnabled ||
            oldSettings.RemoteServerPort != newSettings.RemoteServerPort)
            changes.Add($"Remote API: {(oldSettings.RemoteServerEnabled ? oldSettings.RemoteServerPort.ToString() : "disabled")} -> {(newSettings.RemoteServerEnabled ? newSettings.RemoteServerPort.ToString() : "disabled")}");
        if (oldSettings.MaxListenersPerMount != newSettings.MaxListenersPerMount)
            changes.Add($"Max listeners per mount: {oldSettings.MaxListenersPerMount} -> {newSettings.MaxListenersPerMount}");
        if (oldSettings.TrustedProxies.Count != newSettings.TrustedProxies.Count ||
            !oldSettings.TrustedProxies.SequenceEqual(newSettings.TrustedProxies, StringComparer.OrdinalIgnoreCase))
            changes.Add("Trusted proxy list updated");
        if (changes.Count > 0)
            Log(AuditCategory.ConfigChange, "Global", "Settings Updated", string.Join("; ", changes));
    }

    public void LogStreamAlert(string channelName, string mountPath, string alertMessage) =>
        Log(AuditCategory.StreamAlert, channelName, "STREAM ALERT", $"Mount '{mountPath}': {alertMessage}");

    public List<AuditLogEntry> GetEntries()
    {
        lock (_lock)
            return _entries.OrderByDescending(e => e.Timestamp).ToList();
    }

    public void ClearLogs()
    {
        lock (_lock)
        {
            _entries.Clear();
            SaveLogsLocked();
        }
        Log(AuditCategory.System, "", "Logs Cleared", "Audit log console history was cleared by user.");
    }

    private void SaveLogsLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true });
            var temp = _storagePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _storagePath, overwrite: true);
        }
        catch
        {
            // Logging must not take down the broadcast path.
        }
    }

    private void LoadLogs()
    {
        try
        {
            if (!File.Exists(_storagePath))
                return;
            var json = File.ReadAllText(_storagePath);
            var list = JsonSerializer.Deserialize<List<AuditLogEntry>>(json);
            if (list != null)
                _entries.AddRange(list);
        }
        catch
        {
            // Corrupt audit history is ignored rather than preventing startup.
        }
    }
}

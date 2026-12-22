using System.Text.Json;
using RtsasRattle.Models;

namespace RtsasRattle.Services;

/// <summary>
/// Loads and saves the Rattle edition's configuration in its own data folder.
/// Channel identities are preserved across saves (the upstream app regenerated
/// them, which broke history and status-cache continuity after a restart).
/// </summary>
public sealed class ConfigStorageService
{
    private readonly string _configFilePath;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public ConfigStorageService(string? dataDirectory = null)
    {
        var directory = string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RTSAS-Rattle")
            : dataDirectory;
        Directory.CreateDirectory(directory);
        DataDirectory = directory;
        _configFilePath = Path.Combine(directory, "config.json");
    }

    public string DataDirectory { get; }
    public string ConfigFilePath => _configFilePath;
    public List<string> LastLoadWarnings { get; } = new();

    public AppSettings LoadSettings()
    {
        LastLoadWarnings.Clear();
        if (!File.Exists(_configFilePath))
            return GetDefaultSettings();

        AppSettings? settings = null;
        try
        {
            var json = File.ReadAllText(_configFilePath);
            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            LastLoadWarnings.Add($"Configuration could not be read: {ex.Message}");
            TryBackupCorruptConfig();
        }

        if (settings == null)
        {
            var defaults = GetDefaultSettings();
            return defaults;
        }

        settings.Channels ??= new List<StreamChannel>();
        settings.RemoteUsers ??= new List<RemoteUser>();
        settings.TrustedProxies ??= new List<string>();

        settings.DefaultPassword = TryDecrypt(settings.DefaultPassword, "default password", settings.DefaultPassword);
        settings.MasterAdminPassword = TryDecrypt(settings.MasterAdminPassword, "master admin password", string.Empty);
        settings.DefaultSourcePassword = TryDecrypt(settings.DefaultSourcePassword, "default source password", string.Empty);

        if (string.IsNullOrEmpty(settings.DefaultSourcePassword))
            settings.DefaultSourcePassword = settings.DefaultPassword;

        if (string.IsNullOrEmpty(settings.MasterAdminPasswordHash))
        {
            if (!string.IsNullOrEmpty(settings.MasterAdminPassword))
            {
                settings.MasterAdminPasswordHash = SecurityHelper.HashPassword(settings.MasterAdminPassword);
            }
            else
            {
                // A corrupt/foreign config must not silently fall back to the known default password.
                settings.MasterAdminPasswordHash = SecurityHelper.HashPassword(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
                LastLoadWarnings.Add("Master admin password was unreadable. Existing remote users remain usable; reset the admin password from a legacy copy if needed.");
            }
        }

        foreach (var channel in settings.Channels)
        {
            if (channel.Id == Guid.Empty)
                channel.Id = Guid.NewGuid();
            if (!string.IsNullOrEmpty(channel.CustomPassword))
                channel.CustomPassword = TryDecrypt(channel.CustomPassword, $"password for channel '{channel.Name}'", string.Empty);
        }

        foreach (var user in settings.RemoteUsers)
        {
            if (!string.IsNullOrEmpty(user.PlainPassword))
                user.PlainPassword = TryDecrypt(user.PlainPassword, $"password for remote user '{user.Username}'", string.Empty);
            if (string.IsNullOrEmpty(user.PasswordHash) && !string.IsNullOrEmpty(user.PlainPassword))
                user.PasswordHash = SecurityHelper.HashPassword(user.PlainPassword);
            if (string.IsNullOrEmpty(user.PasswordHash))
            {
                user.IsActive = false;
                LastLoadWarnings.Add($"Remote user '{user.Username}' has no usable password and was disabled.");
            }
            user.Permissions ??= new RemotePermissions();
        }

        if (settings.RemoteUsers.Count == 0)
            EnsureDefaultRemoteUsers(settings);

        settings.MaxListenersPerMount = Math.Clamp(settings.MaxListenersPerMount, 0, 1_000_000);
        settings.PollingIntervalSeconds = Math.Clamp(settings.PollingIntervalSeconds, 1, 300);
        settings.RequestTimeoutSeconds = Math.Clamp(settings.RequestTimeoutSeconds, 1, 30);
        settings.StreamingServerPort = Math.Clamp(settings.StreamingServerPort, 1, 65535);
        settings.RemoteServerPort = Math.Clamp(settings.RemoteServerPort, 1, 65535);
        settings.PublicProtocol = string.IsNullOrWhiteSpace(settings.PublicProtocol) ? "https" : settings.PublicProtocol.Trim().ToLowerInvariant();
        settings.PublicDomain = string.IsNullOrWhiteSpace(settings.PublicDomain) ? "stream.radiotedu.com" : settings.PublicDomain.Trim();
        return settings;
    }

    public void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(DataDirectory);

        var clone = new AppSettings
        {
            DefaultPassword = SecurityHelper.EncryptSecret(settings.DefaultPassword),
            MasterAdminPassword = SecurityHelper.EncryptSecret(settings.MasterAdminPassword),
            MasterAdminPasswordHash = !string.IsNullOrEmpty(settings.MasterAdminPasswordHash)
                ? settings.MasterAdminPasswordHash
                : SecurityHelper.HashPassword(settings.MasterAdminPassword),
            DefaultSourcePassword = SecurityHelper.EncryptSecret(settings.DefaultSourcePassword),
            PollingIntervalSeconds = settings.PollingIntervalSeconds,
            RequestTimeoutSeconds = settings.RequestTimeoutSeconds,
            AutoRefreshEnabled = settings.AutoRefreshEnabled,
            MinimizeToTray = settings.MinimizeToTray,
            CloseToTray = settings.CloseToTray,
            NotifyOnStreamOffline = settings.NotifyOnStreamOffline,
            RemoteServerEnabled = settings.RemoteServerEnabled,
            RemoteServerPort = settings.RemoteServerPort,
            StreamingServerEnabled = settings.StreamingServerEnabled,
            StreamingServerPort = settings.StreamingServerPort,
            TrustedProxies = new List<string>(settings.TrustedProxies),
            PublicDomain = settings.PublicDomain,
            PublicProtocol = settings.PublicProtocol,
            DarkModeEnabled = settings.DarkModeEnabled,
            MaxListenersPerMount = settings.MaxListenersPerMount,
            WindowWidth = settings.WindowWidth,
            WindowHeight = settings.WindowHeight,
            WindowLeft = settings.WindowLeft,
            WindowTop = settings.WindowTop,
            IsMaximized = settings.IsMaximized,
            Channels = settings.Channels.Select(c => new StreamChannel
            {
                Id = c.Id,
                Name = c.Name,
                Host = c.Host,
                Port = c.Port,
                MountPath = c.MountPath,
                ServerType = c.ServerType,
                UseDefaultPassword = c.UseDefaultPassword,
                CustomPassword = SecurityHelper.EncryptSecret(c.CustomPassword),
                Enabled = c.Enabled,
                CreatedAt = c.CreatedAt
            }).ToList(),
            RemoteUsers = settings.RemoteUsers.Select(u => new RemoteUser
            {
                Id = u.Id,
                Username = u.Username,
                PasswordHash = !string.IsNullOrEmpty(u.PasswordHash)
                    ? u.PasswordHash
                    : SecurityHelper.HashPassword(u.PlainPassword),
                PlainPassword = SecurityHelper.EncryptSecret(u.PlainPassword),
                RoleName = u.RoleName,
                IsActive = u.IsActive,
                Permissions = u.Permissions.Clone(),
                CreatedAt = u.CreatedAt
            }).ToList()
        };

        var json = JsonSerializer.Serialize(clone, JsonOptions);
        var tempPath = _configFilePath + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _configFilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public bool TryLoadLegacy(out AppSettings? settings, out string error)
    {
        settings = null;
        error = string.Empty;
        var legacyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IcecastStreamMonitor");
        var legacyPath = Path.Combine(legacyDir, "config.json");
        if (!File.Exists(legacyPath))
        {
            error = "No legacy RTSAS configuration was found in the current user's AppData folder.";
            return false;
        }
        try
        {
            var json = File.ReadAllText(legacyPath);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (parsed == null)
            {
                error = "The legacy configuration was empty or invalid.";
                return false;
            }
            parsed.Channels ??= new List<StreamChannel>();
            parsed.RemoteUsers ??= new List<RemoteUser>();
            parsed.TrustedProxies ??= new List<string>();
            parsed.DefaultPassword = SecurityHelper.DecryptSecret(parsed.DefaultPassword);
            parsed.MasterAdminPassword = SecurityHelper.DecryptSecret(parsed.MasterAdminPassword);
            parsed.DefaultSourcePassword = SecurityHelper.DecryptSecret(parsed.DefaultSourcePassword);
            foreach (var channel in parsed.Channels)
            {
                if (!string.IsNullOrEmpty(channel.CustomPassword))
                    channel.CustomPassword = SecurityHelper.DecryptSecret(channel.CustomPassword);
            }
            foreach (var user in parsed.RemoteUsers)
            {
                if (!string.IsNullOrEmpty(user.PlainPassword))
                    user.PlainPassword = SecurityHelper.DecryptSecret(user.PlainPassword);
            }
            settings = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Legacy configuration could not be read: {ex.Message}";
            return false;
        }
    }

    private string TryDecrypt(string value, string description, string fallback)
    {
        try
        {
            return SecurityHelper.DecryptSecret(value);
        }
        catch (Exception ex)
        {
            LastLoadWarnings.Add($"Could not decrypt the {description}: {ex.Message}");
            return fallback;
        }
    }

    private void TryBackupCorruptConfig()
    {
        try
        {
            if (!File.Exists(_configFilePath))
                return;
            var backup = Path.Combine(DataDirectory, $"config.corrupt.{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(_configFilePath, backup, overwrite: false);
            LastLoadWarnings.Add($"A copy of the unreadable configuration was saved as {Path.GetFileName(backup)}.");
        }
        catch
        {
            // Best effort only.
        }
    }

    public static void EnsureDefaultRemoteUsers(AppSettings settings)
    {
        if (settings.RemoteUsers.Count > 0)
            return;

        var adminPassword = !string.IsNullOrEmpty(settings.MasterAdminPassword)
            ? settings.MasterAdminPassword
            : (!string.IsNullOrEmpty(settings.DefaultPassword) ? settings.DefaultPassword : "hackme");
        var adminUser = new RemoteUser
        {
            Username = "admin",
            PlainPassword = adminPassword,
            PasswordHash = SecurityHelper.HashPassword(adminPassword),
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
        };

        var viewerUser = new RemoteUser
        {
            Username = "viewer",
            PlainPassword = "viewer123",
            PasswordHash = SecurityHelper.HashPassword("viewer123"),
            RoleName = "Standard Viewer",
            IsActive = true,
            Permissions = new RemotePermissions
            {
                CanViewStatus = true,
                CanViewLogs = true,
                CanViewListenerIps = false,
                CanRefreshStreams = true,
                CanManageChannels = false,
                CanViewAuditLogs = false
            }
        };

        settings.RemoteUsers.Add(adminUser);
        settings.RemoteUsers.Add(viewerUser);
    }

    public static AppSettings GetDefaultSettings()
    {
        var defaultPass = "hackme";
        var settings = new AppSettings
        {
            DefaultPassword = defaultPass,
            MasterAdminPassword = defaultPass,
            MasterAdminPasswordHash = SecurityHelper.HashPassword(defaultPass),
            DefaultSourcePassword = defaultPass,
            PollingIntervalSeconds = 5,
            RequestTimeoutSeconds = 4,
            AutoRefreshEnabled = true,
            RemoteServerEnabled = true,
            RemoteServerPort = 8080,
            StreamingServerEnabled = true,
            StreamingServerPort = 11154,
            MaxListenersPerMount = 2000,
            Channels = new List<StreamChannel>()
        };
        EnsureDefaultRemoteUsers(settings);
        return settings;
    }
}

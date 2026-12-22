using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

internal static class ChannelActions
{
    public static bool RequireAdmin(IWin32Window owner, AppServices services, string title, string prompt)
    {
        using var dialog = new AdminAuthDialog(services.Settings.MasterAdminPasswordHash, title, prompt);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    private static void ShowError(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "RTSAS Rattle Edition", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private static string UniqueMount(AppServices services, string baseMount, Guid? excludingId = null)
    {
        string root;
        try { root = services.Rattle.NormalizeMount(baseMount); }
        catch { root = baseMount.StartsWith('/') ? baseMount : "/" + baseMount; }
        lock (services.SyncRoot)
        {
            var used = services.Settings.Channels
                .Where(c => excludingId == null || c.Id != excludingId.Value)
                .Select(c => c.MountPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!used.Contains(root))
                return root;
            for (var i = 2; i < 10000; i++)
            {
                var candidate = root + "-" + i;
                if (!used.Contains(candidate))
                    return candidate;
            }
        }
        return root + "-" + Guid.NewGuid().ToString("N")[..6];
    }

    public static void AddChannel(IWin32Window owner, AppServices services)
    {
        if (!RequireAdmin(owner, services, "Add channel", "Enter the Master Admin Password to add a new channel or mount."))
            return;
        var channel = new StreamChannel
        {
            Host = "127.0.0.1",
            Port = 8000,
            MountPath = UniqueMount(services, "/live"),
            Name = "New Stream",
            ServerType = ServerType.Auto,
            UseDefaultPassword = true,
            Enabled = true
        };
        using var dialog = new ChannelEditDialog(channel, services.Settings.DefaultPassword, services.Monitor, services.Rattle);
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;
        lock (services.SyncRoot)
        {
            if (services.Settings.Channels.Any(c => c.MountPath.Equals(dialog.Channel.MountPath, StringComparison.OrdinalIgnoreCase)))
            {
                ShowError(owner, "A channel with this mount path already exists.");
                return;
            }
            services.Settings.Channels.Add(dialog.Channel);
            try
            {
                services.Config.SaveSettings(services.Settings);
            }
            catch (Exception ex)
            {
                services.Settings.Channels.Remove(dialog.Channel);
                ShowError(owner, "Could not save the channel: " + ex.Message);
                return;
            }
        }
        services.SelectedChannelId = dialog.Channel.Id;
        services.ApplyRuntimeSettings(false);
        services.Audit.LogChannelAdded(dialog.Channel);
        _ = services.RefreshStreamsAsync();
    }

    public static void EditChannel(IWin32Window owner, AppServices services, Guid channelId)
    {
        StreamChannel? existing;
        lock (services.SyncRoot)
            existing = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId)?.Clone(false);
        if (existing == null)
        {
            ShowError(owner, "Please select a channel first.");
            return;
        }
        if (!RequireAdmin(owner, services, "Edit channel", $"Enter the Master Admin Password to edit '{existing.Name}'."))
            return;
        var old = existing.Clone(false);
        using var dialog = new ChannelEditDialog(existing, services.Settings.DefaultPassword, services.Monitor, services.Rattle);
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;

        lock (services.SyncRoot)
        {
            var target = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId);
            if (target == null)
                return;
            if (services.Settings.Channels.Any(c => c.Id != channelId && c.MountPath.Equals(dialog.Channel.MountPath, StringComparison.OrdinalIgnoreCase)))
            {
                ShowError(owner, "Another channel already uses this mount path.");
                return;
            }
            target.Name = dialog.Channel.Name;
            target.Host = dialog.Channel.Host;
            target.Port = dialog.Channel.Port;
            target.MountPath = dialog.Channel.MountPath;
            target.ServerType = dialog.Channel.ServerType;
            target.UseDefaultPassword = dialog.Channel.UseDefaultPassword;
            target.CustomPassword = dialog.Channel.CustomPassword;
            target.Enabled = dialog.Channel.Enabled;
            try
            {
                services.Config.SaveSettings(services.Settings);
            }
            catch (Exception ex)
            {
                target.Name = old.Name;
                target.Host = old.Host;
                target.Port = old.Port;
                target.MountPath = old.MountPath;
                target.ServerType = old.ServerType;
                target.UseDefaultPassword = old.UseDefaultPassword;
                target.CustomPassword = old.CustomPassword;
                target.Enabled = old.Enabled;
                ShowError(owner, "Could not save the channel: " + ex.Message);
                return;
            }
            services.SelectedChannelId = channelId;
            services.ApplyRuntimeSettings(false);
            services.Audit.LogChannelModified(old, target);
        }
        _ = services.RefreshStreamsAsync();
    }

    public static void DuplicateChannel(IWin32Window owner, AppServices services, Guid channelId)
    {
        StreamChannel? existing;
        lock (services.SyncRoot)
            existing = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId)?.Clone(false);
        if (existing == null)
        {
            ShowError(owner, "Please select a channel first.");
            return;
        }
        var clone = existing.Clone(true);
        clone.Name = existing.Name + " (Copy)";
        clone.MountPath = UniqueMount(services, existing.MountPath + "-copy");
        lock (services.SyncRoot)
        {
            services.Settings.Channels.Add(clone);
            try { services.Config.SaveSettings(services.Settings); }
            catch (Exception ex)
            {
                services.Settings.Channels.Remove(clone);
                ShowError(owner, "Could not save the duplicated channel: " + ex.Message);
                return;
            }
        }
        services.SelectedChannelId = clone.Id;
        services.ApplyRuntimeSettings(false);
        services.Audit.LogChannelAdded(clone);
        _ = services.RefreshStreamsAsync();
    }

    public static void ToggleChannel(AppServices services, Guid channelId)
    {
        StreamChannel? channel;
        lock (services.SyncRoot)
        {
            channel = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId);
            if (channel == null)
                return;
            channel.Enabled = !channel.Enabled;
            try { services.Config.SaveSettings(services.Settings); }
            catch (Exception ex)
            {
                channel.Enabled = !channel.Enabled;
                services.Audit.Log(AuditCategory.System, "", "Settings Error", ex.Message);
                return;
            }
        }
        services.ApplyRuntimeSettings(false);
        services.Audit.LogChannelToggled(channel, channel.Enabled);
        _ = services.RefreshStreamsAsync();
    }

    public static void DeleteChannel(IWin32Window owner, AppServices services, Guid channelId)
    {
        StreamChannel? existing;
        lock (services.SyncRoot)
            existing = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId)?.Clone(false);
        if (existing == null)
        {
            ShowError(owner, "Please select a channel first.");
            return;
        }
        if (!RequireAdmin(owner, services, "Delete channel", $"Enter the Master Admin Password to delete '{existing.Name}'."))
            return;
        if (!Confirm(owner, $"Delete channel '{existing.Name}' ({existing.MountPath})?\n\nListeners on this mount will be disconnected.", "Confirm delete"))
            return;
        lock (services.SyncRoot)
        {
            var target = services.Settings.Channels.FirstOrDefault(c => c.Id == channelId);
            if (target == null)
                return;
            services.Settings.Channels.Remove(target);
            try { services.Config.SaveSettings(services.Settings); }
            catch (Exception ex)
            {
                services.Settings.Channels.Add(target);
                ShowError(owner, "Could not delete the channel: " + ex.Message);
                return;
            }
        }
        if (services.SelectedChannelId == channelId)
            services.SelectedChannelId = null;
        services.ApplyRuntimeSettings(false);
        services.Audit.LogChannelDeleted(existing);
        _ = services.RefreshStreamsAsync();
    }

    public static void ImportTinyIce(IWin32Window owner, AppServices services)
    {
        if (!RequireAdmin(owner, services, "Import TinyIce configuration", "Enter the Master Admin Password to import mounts from TinyIce."))
            return;
        using var dialog = new OpenFileDialog
        {
            Title = "Select TinyIce config.json",
            Filter = "JSON configuration (*.json)|*.json|All files (*.*)|*.*",
            FileName = "config.json"
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return;
        TinyIceImportResult result;
        try
        {
            result = TinyIceConfigImporter.ImportFromTinyIceJson(File.ReadAllText(dialog.FileName), services.Rattle);
        }
        catch (Exception ex)
        {
            ShowError(owner, "Could not read the TinyIce configuration: " + ex.Message);
            return;
        }
        if (result.Error.Length > 0)
        {
            ShowError(owner, result.Error);
            return;
        }
        if (result.Channels.Count == 0)
        {
            ShowError(owner, "No mounts were found in the selected TinyIce configuration.");
            return;
        }
        if (!Confirm(owner,
                $"Found {result.Channels.Count} mount(s) in TinyIce (port {result.Port}).\n\nImport the new mounts and trusted proxy entries into this RTSAS Rattle instance?",
                "Confirm TinyIce import"))
            return;

        var added = new List<StreamChannel>();
        lock (services.SyncRoot)
        {
            var existing = services.Settings.Channels.Select(c => c.MountPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in result.Channels)
            {
                if (existing.Contains(channel.MountPath))
                    continue;
                services.Settings.Channels.Add(channel);
                existing.Add(channel.MountPath);
                added.Add(channel);
            }
            foreach (var proxy in result.TrustedProxies)
            {
                if (!services.Settings.TrustedProxies.Contains(proxy, StringComparer.OrdinalIgnoreCase))
                    services.Settings.TrustedProxies.Add(proxy);
            }
            try { services.Config.SaveSettings(services.Settings); }
            catch (Exception ex)
            {
                foreach (var channel in added)
                    services.Settings.Channels.Remove(channel);
                ShowError(owner, "Could not save imported channels: " + ex.Message);
                return;
            }
        }
        services.ApplyRuntimeSettings(false);
        services.Audit.Log(AuditCategory.ChannelManagement, "TinyIce Import", "Bulk Channels Imported",
            $"Imported {added.Count} new channel(s) from TinyIce config '{Path.GetFileName(dialog.FileName)}'");
        _ = services.RefreshStreamsAsync();
        MessageBox.Show(owner, $"Imported {added.Count} new channel(s).", "TinyIce import", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public static void ImportLegacyRtsas(IWin32Window owner, AppServices services)
    {
        if (!RequireAdmin(owner, services, "Import legacy RTSAS configuration", "Enter the Master Admin Password to import channels from the original RTSAS configuration."))
            return;
        if (!services.Config.TryLoadLegacy(out var legacy, out var error) || legacy == null)
        {
            ShowError(owner, error);
            return;
        }
        if (legacy.Channels.Count == 0)
        {
            ShowError(owner, "The legacy RTSAS configuration contains no channels.");
            return;
        }
        if (!Confirm(owner,
                $"The legacy RTSAS configuration contains {legacy.Channels.Count} channel(s).\n\nImport channels that do not already exist, along with the legacy trusted proxy list? Passwords will be decrypted with the current Windows user's DPAPI key.",
                "Confirm legacy import"))
            return;

        var added = new List<StreamChannel>();
        lock (services.SyncRoot)
        {
            var existing = services.Settings.Channels.Select(c => c.MountPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in legacy.Channels)
            {
                var copy = channel.Clone(false);
                copy.Id = Guid.NewGuid();
                if (existing.Contains(copy.MountPath))
                    continue;
                services.Settings.Channels.Add(copy);
                existing.Add(copy.MountPath);
                added.Add(copy);
            }
            foreach (var proxy in legacy.TrustedProxies)
            {
                if (!services.Settings.TrustedProxies.Contains(proxy, StringComparer.OrdinalIgnoreCase))
                    services.Settings.TrustedProxies.Add(proxy);
            }
            try { services.Config.SaveSettings(services.Settings); }
            catch (Exception ex)
            {
                foreach (var channel in added)
                    services.Settings.Channels.Remove(channel);
                ShowError(owner, "Could not save imported channels: " + ex.Message);
                return;
            }
        }
        services.ApplyRuntimeSettings(false);
        services.Audit.Log(AuditCategory.ChannelManagement, "Legacy RTSAS Import", "Legacy Channels Imported",
            $"Imported {added.Count} channel(s) from the original RTSAS configuration");
        _ = services.RefreshStreamsAsync();
        MessageBox.Show(owner, $"Imported {added.Count} new channel(s) from the legacy RTSAS configuration.", "Legacy import", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static bool Confirm(IWin32Window owner, string text, string title) =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
}

using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class SettingsPage : AppPage
{
    private readonly TextBox _masterPasswordBox;
    private readonly TextBox _defaultPasswordBox;
    private readonly TextBox _defaultSourcePasswordBox;
    private readonly CheckBox _showPasswordsCheck;
    private readonly CheckBox _autoRefreshCheck;
    private readonly NumericUpDown _pollingBox;
    private readonly NumericUpDown _timeoutBox;
    private readonly CheckBox _notifyOfflineCheck;
    private readonly CheckBox _streamingEnabledCheck;
    private readonly NumericUpDown _streamingPortBox;
    private readonly NumericUpDown _maxListenersBox;
    private readonly TextBox _trustedProxiesBox;
    private readonly TextBox _publicDomainBox;
    private readonly ThemedComboBox _protocolBox;
    private readonly CheckBox _remoteEnabledCheck;
    private readonly NumericUpDown _remotePortBox;
    private readonly CheckBox _minimizeTrayCheck;
    private readonly CheckBox _closeTrayCheck;
    private readonly Label _statusLabel;
    private readonly Panel _scroll;

    public SettingsPage(AppServices services) : base(services)
    {
        _scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.P.Background };
        var card = new RoundedPanel
        {
            Dock = DockStyle.Top,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 10, 18, 18),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0)
        };
        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            BackColor = Theme.P.Card,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 236));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var row = 0;

        void Section(string title)
        {
            var label = Ui.SectionTitle(title);
            label.Margin = new Padding(0, 16, 0, 8);
            form.Controls.Add(label, 0, row);
            form.SetColumnSpan(label, 2);
            row++;
        }

        void Row(string labelText, Control control, string? hint = null)
        {
            var label = Ui.FieldLabel(labelText);
            label.Margin = new Padding(0, 10, 12, 0);
            label.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            form.Controls.Add(label, 0, row);
            control.Margin = new Padding(0, 4, 0, 4);
            form.Controls.Add(control, 1, row);
            row++;
            if (hint != null)
            {
                var hintLabel = Ui.Muted(hint, 8f);
                hintLabel.AutoSize = true;
                hintLabel.MaximumSize = new Size(600, 0);
                hintLabel.Margin = new Padding(0, 0, 0, 4);
                form.Controls.Add(hintLabel, 1, row);
                row++;
            }
        }

        static TextBox Text(bool password = false, bool multiline = false)
        {
            var box = new TextBox
            {
                Dock = DockStyle.Fill,
                UseSystemPasswordChar = password,
                Multiline = multiline,
                Height = multiline ? 64 : 27
            };
            Ui.StyleTextBox(box);
            return box;
        }

        static NumericUpDown Number(int min, int max)
        {
            return new NumericUpDown
            {
                Width = 130,
                Minimum = min,
                Maximum = max,
                BackColor = Theme.P.Input,
                ForeColor = Theme.P.Text,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Theme.Font(9.5f),
                Anchor = AnchorStyles.Left
            };
        }

        Section("Security");
        _masterPasswordBox = Text(password: true);
        Row("Master admin password", _masterPasswordBox, "Used to unlock channel edits, settings and remote user management. Changing it also updates the built-in remote admin account.");
        _defaultPasswordBox = Text(password: true);
        Row("Default monitoring password", _defaultPasswordBox, "Used by the monitor when a channel is set to use the default password.");
        _defaultSourcePasswordBox = Text(password: true);
        Row("Default source password", _defaultSourcePasswordBox, "Used by the embedded streaming server for DJ ingest when a mount has no custom password.");
        _showPasswordsCheck = new CheckBox { Text = "Show passwords while editing", AutoSize = true };
        Ui.StyleCheckBox(_showPasswordsCheck);
        _showPasswordsCheck.CheckedChanged += (_, _) => UpdatePasswordVisibility();
        Row("Passwords", _showPasswordsCheck, "Secrets are encrypted at rest with Windows DPAPI for the current user.");

        Section("Monitoring");
        _autoRefreshCheck = new CheckBox { Text = "Enable automatic monitoring", AutoSize = true };
        Ui.StyleCheckBox(_autoRefreshCheck);
        Row("Auto-refresh", _autoRefreshCheck);
        _pollingBox = Number(1, 300);
        Row("Refresh interval (seconds)", _pollingBox, "How often enabled channels are checked. 5 seconds is the default.");
        _timeoutBox = Number(1, 30);
        Row("Request timeout (seconds)", _timeoutBox, "Timeout budget for probing one channel.");
        _notifyOfflineCheck = new CheckBox { Text = "Show a tray notification when a stream goes offline", AutoSize = true };
        Ui.StyleCheckBox(_notifyOfflineCheck);
        Row("Offline alerts", _notifyOfflineCheck);

        Section("Streaming server (DJ ingest and listener playback)");
        _streamingEnabledCheck = new CheckBox { Text = "Enable the embedded streaming server", AutoSize = true };
        Ui.StyleCheckBox(_streamingEnabledCheck);
        Row("Streaming server", _streamingEnabledCheck);
        _streamingPortBox = Number(1, 65535);
        Row("Streaming port", _streamingPortBox, "Icecast/SHOUTcast-compatible ingest, listener and stats port. Default: 11154.");
        _maxListenersBox = Number(0, 1_000_000);
        Row("Max listeners per mount", _maxListenersBox, "0 = unlimited. Slow listeners are disconnected individually when their bounded queue overflows.");
        _trustedProxiesBox = Text(multiline: true);
        Row("Trusted proxies", _trustedProxiesBox, "One per line or comma-separated. X-Forwarded-For / X-Real-IP are honored only when the socket comes from one of these addresses.");
        _publicDomainBox = Text();
        Row("Public domain", _publicDomainBox, "Used for listen URLs shown in status-json.xsl and copied public links.");
        _protocolBox = new ThemedComboBox { Width = 150, Anchor = AnchorStyles.Left };
        _protocolBox.Items.AddRange(new object[] { "https", "http" });
        Row("Public protocol", _protocolBox);

        Section("Remote API");
        _remoteEnabledCheck = new CheckBox { Text = "Enable the remote control API", AutoSize = true };
        Ui.StyleCheckBox(_remoteEnabledCheck);
        Row("Remote API", _remoteEnabledCheck, "Remote users, roles and permissions are managed on the Remote API page.");
        _remotePortBox = Number(1, 65535);
        Row("Remote API port", _remotePortBox, "Listens on all interfaces. Default: 8080. Allow it through Windows Firewall if remote clients cannot connect.");

        Section("Application behavior");
        _minimizeTrayCheck = new CheckBox { Text = "Minimize to the system tray", AutoSize = true };
        Ui.StyleCheckBox(_minimizeTrayCheck);
        Row("Minimize to tray", _minimizeTrayCheck);
        _closeTrayCheck = new CheckBox { Text = "Keep running in the system tray when the window is closed", AutoSize = true };
        Ui.StyleCheckBox(_closeTrayCheck);
        Row("Close to tray", _closeTrayCheck);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = Theme.P.Card, Margin = new Padding(0, 14, 0, 0) };
        var save = Ui.PrimaryButton("Save & apply", 132, 36);
        save.Margin = new Padding(0, 0, 8, 0);
        save.Click += (_, _) => SaveSettings();
        var revert = Ui.SecondaryButton("Revert", 92, 36);
        revert.SurfaceColor = Theme.P.Card;
        revert.Click += (_, _) =>
        {
            LoadFromSettings();
            _statusLabel.Text = "Changes reverted.";
            _statusLabel.ForeColor = Theme.P.Muted;
        };
        buttons.Controls.Add(save);
        buttons.Controls.Add(revert);
        Row("", buttons);

        _statusLabel = Ui.Muted("Changes require the Master Admin Password.", 8.5f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 24;
        _statusLabel.Margin = new Padding(0, 10, 0, 0);
        form.Controls.Add(_statusLabel, 0, row);
        form.SetColumnSpan(_statusLabel, 2);
        row++;

        card.Controls.Add(form);
        _scroll.Controls.Add(card);
        Controls.Add(_scroll);
        LoadFromSettings();
    }

    private void UpdatePasswordVisibility()
    {
        var hidden = !_showPasswordsCheck.Checked;
        _masterPasswordBox.UseSystemPasswordChar = hidden;
        _defaultPasswordBox.UseSystemPasswordChar = hidden;
        _defaultSourcePasswordBox.UseSystemPasswordChar = hidden;
    }

    private static AppSettings CloneSettings(AppSettings s)
    {
        return new AppSettings
        {
            DefaultPassword = s.DefaultPassword,
            MasterAdminPasswordHash = s.MasterAdminPasswordHash,
            MasterAdminPassword = s.MasterAdminPassword,
            PollingIntervalSeconds = s.PollingIntervalSeconds,
            RequestTimeoutSeconds = s.RequestTimeoutSeconds,
            AutoRefreshEnabled = s.AutoRefreshEnabled,
            MinimizeToTray = s.MinimizeToTray,
            CloseToTray = s.CloseToTray,
            NotifyOnStreamOffline = s.NotifyOnStreamOffline,
            RemoteServerEnabled = s.RemoteServerEnabled,
            RemoteServerPort = s.RemoteServerPort,
            StreamingServerEnabled = s.StreamingServerEnabled,
            StreamingServerPort = s.StreamingServerPort,
            DefaultSourcePassword = s.DefaultSourcePassword,
            TrustedProxies = new List<string>(s.TrustedProxies),
            RemoteUsers = s.RemoteUsers.Select(u => u.Clone()).ToList(),
            Channels = s.Channels.Select(c => c.Clone(false)).ToList(),
            PublicDomain = s.PublicDomain,
            PublicProtocol = s.PublicProtocol,
            DarkModeEnabled = s.DarkModeEnabled,
            MaxListenersPerMount = s.MaxListenersPerMount,
            WindowWidth = s.WindowWidth,
            WindowHeight = s.WindowHeight,
            WindowLeft = s.WindowLeft,
            WindowTop = s.WindowTop,
            IsMaximized = s.IsMaximized
        };
    }

    private static void CopySettings(AppSettings target, AppSettings source)
    {
        target.DefaultPassword = source.DefaultPassword;
        target.MasterAdminPasswordHash = source.MasterAdminPasswordHash;
        target.MasterAdminPassword = source.MasterAdminPassword;
        target.PollingIntervalSeconds = source.PollingIntervalSeconds;
        target.RequestTimeoutSeconds = source.RequestTimeoutSeconds;
        target.AutoRefreshEnabled = source.AutoRefreshEnabled;
        target.MinimizeToTray = source.MinimizeToTray;
        target.CloseToTray = source.CloseToTray;
        target.NotifyOnStreamOffline = source.NotifyOnStreamOffline;
        target.RemoteServerEnabled = source.RemoteServerEnabled;
        target.RemoteServerPort = source.RemoteServerPort;
        target.StreamingServerEnabled = source.StreamingServerEnabled;
        target.StreamingServerPort = source.StreamingServerPort;
        target.DefaultSourcePassword = source.DefaultSourcePassword;
        target.TrustedProxies = new List<string>(source.TrustedProxies);
        target.RemoteUsers = source.RemoteUsers.Select(u => u.Clone()).ToList();
        target.Channels = source.Channels.Select(c => c.Clone(false)).ToList();
        target.PublicDomain = source.PublicDomain;
        target.PublicProtocol = source.PublicProtocol;
        target.DarkModeEnabled = source.DarkModeEnabled;
        target.MaxListenersPerMount = source.MaxListenersPerMount;
        target.WindowWidth = source.WindowWidth;
        target.WindowHeight = source.WindowHeight;
        target.WindowLeft = source.WindowLeft;
        target.WindowTop = source.WindowTop;
        target.IsMaximized = source.IsMaximized;
    }

    public override void RefreshFromServices()
    {
        LoadFromSettings();
    }

    private void LoadFromSettings()
    {
        if (IsDisposed) return;
        lock (Services.SyncRoot)
        {
            var s = Services.Settings;
            _masterPasswordBox.Text = s.MasterAdminPassword;
            _defaultPasswordBox.Text = s.DefaultPassword;
            _defaultSourcePasswordBox.Text = s.DefaultSourcePassword;
            _showPasswordsCheck.Checked = false;
            UpdatePasswordVisibility();
            _autoRefreshCheck.Checked = s.AutoRefreshEnabled;
            _pollingBox.Value = Math.Clamp(s.PollingIntervalSeconds, 1, 300);
            _timeoutBox.Value = Math.Clamp(s.RequestTimeoutSeconds, 1, 30);
            _notifyOfflineCheck.Checked = s.NotifyOnStreamOffline;
            _streamingEnabledCheck.Checked = s.StreamingServerEnabled;
            _streamingPortBox.Value = Math.Clamp(s.StreamingServerPort, 1, 65535);
            _maxListenersBox.Value = Math.Clamp(s.MaxListenersPerMount, 0, 1_000_000);
            _trustedProxiesBox.Text = string.Join(Environment.NewLine, s.TrustedProxies);
            _publicDomainBox.Text = s.PublicDomain;
            _protocolBox.SelectedItem = s.PublicProtocol.Equals("http", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
            _remoteEnabledCheck.Checked = s.RemoteServerEnabled;
            _remotePortBox.Value = Math.Clamp(s.RemoteServerPort, 1, 65535);
            _minimizeTrayCheck.Checked = s.MinimizeToTray;
            _closeTrayCheck.Checked = s.CloseToTray;
        }
    }

    private void SaveSettings()
    {
        if (!ChannelActions.RequireAdmin(FindForm(), Services, "Global settings", "Enter the Master Admin Password to change global settings."))
            return;

        var newMaster = _masterPasswordBox.Text;
        if (string.IsNullOrWhiteSpace(newMaster))
        {
            Error(FindForm(), "The Master Admin Password cannot be empty.");
            return;
        }
        var newDefault = _defaultPasswordBox.Text;
        var newSource = string.IsNullOrEmpty(_defaultSourcePasswordBox.Text) ? newDefault : _defaultSourcePasswordBox.Text;
        var proxies = _trustedProxiesBox.Text
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        AppSettings oldSnapshot;
        lock (Services.SyncRoot)
            oldSnapshot = CloneSettings(Services.Settings);

        lock (Services.SyncRoot)
        {
            var s = Services.Settings;
            var masterChanged = s.MasterAdminPassword != newMaster;
            s.MasterAdminPassword = newMaster;
            if (masterChanged)
            {
                s.MasterAdminPasswordHash = SecurityHelper.HashPassword(newMaster);
                var builtInAdmin = s.RemoteUsers.FirstOrDefault(u => u.Username.Equals("admin", StringComparison.OrdinalIgnoreCase));
                if (builtInAdmin != null)
                {
                    builtInAdmin.PlainPassword = newMaster;
                    builtInAdmin.PasswordHash = SecurityHelper.HashPassword(newMaster);
                }
            }
            s.DefaultPassword = newDefault;
            s.DefaultSourcePassword = newSource;
            s.AutoRefreshEnabled = _autoRefreshCheck.Checked;
            s.PollingIntervalSeconds = (int)_pollingBox.Value;
            s.RequestTimeoutSeconds = (int)_timeoutBox.Value;
            s.NotifyOnStreamOffline = _notifyOfflineCheck.Checked;
            s.StreamingServerEnabled = _streamingEnabledCheck.Checked;
            s.StreamingServerPort = (int)_streamingPortBox.Value;
            s.MaxListenersPerMount = (int)_maxListenersBox.Value;
            s.TrustedProxies = proxies;
            s.PublicDomain = string.IsNullOrWhiteSpace(_publicDomainBox.Text) ? "stream.radiotedu.com" : _publicDomainBox.Text.Trim();
            s.PublicProtocol = _protocolBox.SelectedItem?.ToString() ?? "https";
            s.RemoteServerEnabled = _remoteEnabledCheck.Checked;
            s.RemoteServerPort = (int)_remotePortBox.Value;
            s.MinimizeToTray = _minimizeTrayCheck.Checked;
            s.CloseToTray = _closeTrayCheck.Checked;
            try
            {
                Services.Config.SaveSettings(s);
            }
            catch (Exception ex)
            {
                CopySettings(s, oldSnapshot);
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = "Could not save settings: " + ex.Message;
                return;
            }
        }

        Services.ApplyRuntimeSettings(restartServers: true);
        Services.Audit.LogGlobalSettingsChanged(oldSnapshot, Services.Settings);
        LoadFromSettings();
        _statusLabel.ForeColor = Services.StartupErrors.Count > 0 ? Theme.P.Warning : Theme.P.Success;
        _statusLabel.Text = Services.StartupErrors.Count > 0
            ? "Settings saved, but a service could not start. Check the Audit page for details."
            : "Settings saved and applied.";
    }
}

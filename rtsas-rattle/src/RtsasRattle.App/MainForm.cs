using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public enum PageKind
{
    Overview,
    Channels,
    Listeners,
    Analytics,
    RemoteApi,
    Audit,
    Settings,
    About
}

public sealed class MainForm : Form
{
    private readonly AppServices _services;
    private readonly Dictionary<PageKind, NavButton> _navButtons = new();
    private readonly Dictionary<PageKind, AppPage> _pages = new();
    private readonly System.Windows.Forms.Timer _pollTimer = new();
    private NotifyIcon _trayIcon = null!;
    private ContextMenuStrip _trayMenu = new();
    private ToolStripMenuItem _trayAutoItem = new("Pause auto-monitor");

    private Panel _contentHost = null!;
    private Label _pageTitle = null!;
    private Label _pageSubtitle = null!;
    private Label _statusLeft = null!;
    private Label _statusRight = null!;
    private StatusPill _streamPill = null!;
    private StatusPill _apiPill = null!;
    private StatusPill _corePill = null!;
    private PageKind _currentPage = PageKind.Overview;
    private bool _initialized;
    private bool _forceExit;
    private bool _closing;

    public MainForm(AppServices services)
    {
        _services = services;
        Text = "RTSAS Rattle Edition";
        MinimumSize = new Size(1100, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; } catch { }

        BuildShell();
        SetupTray();

        Load += MainForm_Load;
        FormClosing += MainForm_FormClosing;
        Resize += MainForm_Resize;
        KeyDown += MainForm_KeyDown;
        _pollTimer.Tick += async (_, _) => await OnPollAsync();

        _services.StatusesUpdated += OnStatusesUpdated;
        _services.RuntimeStateChanged += OnRuntimeChanged;
        _services.RefreshingChanged += OnRuntimeChanged;
        _services.CoreStatusChanged += OnRuntimeChanged;
        _services.StreamOffline += OnStreamOffline;
        _services.Notice += OnNotice;
        _services.AuditAdded += OnAuditAdded;

        ShowPage(PageKind.Overview);
    }

    private void BuildShell()
    {
        SuspendLayout();
        Controls.Clear();
        _navButtons.Clear();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 236));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var sidebar = BuildSidebar();
        root.Controls.Add(sidebar, 0, 0);

        var right = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        right.Controls.Add(BuildHeader(), 0, 0);

        _contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        right.Controls.Add(_contentHost, 0, 1);
        right.Controls.Add(BuildStatusBar(), 0, 2);
        root.Controls.Add(right, 1, 0);
        Controls.Add(root);
        ResumeLayout(true);
        Theme.ApplyWindowChrome(this);
    }

    private Panel BuildSidebar()
    {
        var p = Theme.P;
        var sidebar = new Panel { Dock = DockStyle.Fill, BackColor = p.Sidebar, Margin = new Padding(0) };

        var brand = new Panel { Dock = DockStyle.Top, Height = 92, BackColor = p.Sidebar };
        var mark = new BrandMark { Location = new Point(20, 24), Size = new Size(42, 42) };
        brand.Controls.Add(mark);
        var name = Ui.Label("RTSAS", 16f, p.Text, FontStyle.Bold);
        name.Location = new Point(74, 22);
        brand.Controls.Add(name);
        var edition = Ui.Label("RATTLE EDITION", 7.5f, p.Accent, FontStyle.Bold);
        edition.Location = new Point(75, 50);
        brand.Controls.Add(edition);
        sidebar.Controls.Add(brand);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 128, BackColor = p.Sidebar };
        var themeButton = new RoundedButton(Theme.IsDark ? "Light theme" : "Dark theme", ButtonKind.Secondary)
        {
            Location = new Point(14, 6),
            Size = new Size(208, 36),
            SurfaceColor = p.Sidebar,
            Font = Theme.Font(8.8f, FontStyle.Bold)
        };
        themeButton.Click += (_, _) => ToggleTheme();
        bottom.Controls.Add(themeButton);
        var version = Ui.Label("Version 1.0.0 · Rattle core", 8f, p.Muted);
        version.Location = new Point(18, 54);
        bottom.Controls.Add(version);
        var dir = Ui.Label("Data: " + Ui.Truncate(_services.DataDirectory, 26), 7.5f, p.Muted);
        dir.Location = new Point(18, 74);
        dir.AutoSize = false;
        dir.Width = 212;
        dir.Height = 18;
        dir.AutoEllipsis = true;
        bottom.Controls.Add(dir);
        sidebar.Controls.Add(bottom);

        var navPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = p.Sidebar,
            Padding = new Padding(0, 8, 0, 0),
            Margin = new Padding(0)
        };
        AddNav(navPanel, PageKind.Overview, "Overview", NavIcon.Overview);
        AddNav(navPanel, PageKind.Channels, "Channels", NavIcon.Channels);
        AddNav(navPanel, PageKind.Listeners, "Listeners", NavIcon.Listeners);
        AddNav(navPanel, PageKind.Analytics, "Analytics", NavIcon.Analytics);
        AddNav(navPanel, PageKind.RemoteApi, "Remote API", NavIcon.Remote);
        AddNav(navPanel, PageKind.Audit, "Audit", NavIcon.Audit);
        AddNav(navPanel, PageKind.Settings, "Settings", NavIcon.Settings);
        AddNav(navPanel, PageKind.About, "About", NavIcon.About);

        var remoteConsole = new NavButton("Remote Console", NavIcon.Console)
        {
            Size = new Size(216, 44),
            Margin = new Padding(10, 10, 10, 2),
            Font = Theme.Font(9.5f, FontStyle.Regular)
        };
        remoteConsole.Click += (_, _) => OpenRemoteConsole();
        navPanel.Controls.Add(remoteConsole);

        sidebar.Controls.Add(navPanel);
        navPanel.BringToFront();
        return sidebar;
    }

    private void AddNav(FlowLayoutPanel panel, PageKind kind, string text, NavIcon icon)
    {
        var button = new NavButton(text, icon)
        {
            Size = new Size(216, 44),
            Margin = new Padding(10, 2, 10, 2),
            Selected = kind == _currentPage
        };
        button.Click += (_, _) => ShowPage(kind);
        panel.Controls.Add(button);
        _navButtons[kind] = button;
    }

    private Panel BuildHeader()
    {
        var p = Theme.P;
        var header = new Panel { Dock = DockStyle.Fill, BackColor = p.Background, Padding = new Padding(24, 12, 24, 8) };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = p.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var titlePanel = new Panel { Dock = DockStyle.Fill, BackColor = p.Background, Margin = new Padding(0, 0, 12, 0) };
        _pageTitle = Ui.Label(string.Empty, 18f, p.Text, FontStyle.Bold);
        _pageTitle.AutoSize = false;
        _pageTitle.AutoEllipsis = true;
        _pageTitle.TextAlign = ContentAlignment.MiddleLeft;
        titlePanel.Controls.Add(_pageTitle);
        _pageSubtitle = Ui.Muted(string.Empty, 9f);
        _pageSubtitle.AutoSize = false;
        _pageSubtitle.AutoEllipsis = true;
        _pageSubtitle.TextAlign = ContentAlignment.MiddleLeft;
        titlePanel.Controls.Add(_pageSubtitle);
        void LayoutTitle()
        {
            var width = Math.Max(40, titlePanel.ClientSize.Width);
            _pageTitle.Size = new Size(width, 32);
            _pageTitle.Location = new Point(0, 2);
            _pageSubtitle.Size = new Size(width, 20);
            _pageSubtitle.Location = new Point(0, 36);
        }
        titlePanel.Resize += (_, _) => LayoutTitle();
        LayoutTitle();

        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            BackColor = p.Background,
            Padding = new Padding(0, 10, 0, 0),
            Margin = new Padding(0),
            Anchor = AnchorStyles.Right | AnchorStyles.Top
        };
        _streamPill = new StatusPill { SurfaceColor = p.Background, Margin = new Padding(0, 2, 8, 0) };
        _apiPill = new StatusPill { SurfaceColor = p.Background, Margin = new Padding(0, 2, 8, 0) };
        _corePill = new StatusPill { SurfaceColor = p.Background, Margin = new Padding(0, 2, 8, 0) };
        var refresh = new RoundedButton("Refresh", ButtonKind.Secondary)
        {
            Width = 88,
            Height = 32,
            SurfaceColor = p.Background,
            Margin = new Padding(0, 0, 0, 0)
        };
        refresh.Click += async (_, _) => await RefreshNowAsync();
        right.Controls.Add(_streamPill);
        right.Controls.Add(_apiPill);
        right.Controls.Add(_corePill);
        right.Controls.Add(refresh);
        layout.Controls.Add(titlePanel, 0, 0);
        layout.Controls.Add(right, 1, 0);
        header.Controls.Add(layout);
        return header;
    }

    private Panel BuildStatusBar()
    {
        var p = Theme.P;
        var bar = new Panel { Dock = DockStyle.Fill, BackColor = p.Sidebar, Padding = new Padding(24, 0, 24, 0) };
        _statusLeft = Ui.Label(string.Empty, 8.5f, p.Muted);
        _statusLeft.AutoSize = false;
        _statusLeft.Dock = DockStyle.Fill;
        _statusLeft.TextAlign = ContentAlignment.MiddleLeft;
        bar.Controls.Add(_statusLeft);
        _statusRight = Ui.Label(string.Empty, 8.5f, p.Muted);
        _statusRight.AutoSize = false;
        _statusRight.Width = 360;
        _statusRight.Dock = DockStyle.Right;
        _statusRight.TextAlign = ContentAlignment.MiddleRight;
        bar.Controls.Add(_statusRight);
        return bar;
    }

    private void SetupTray()
    {
        try
        {
            var icon = Icon ?? SystemIcons.Application;
            _trayMenu.Items.Add("Open RTSAS Rattle", null, (_, _) => RestoreFromTray());
            _trayMenu.Items.Add("Refresh now", null, async (_, _) => await RefreshNowAsync());
            _trayAutoItem.Click += (_, _) => ToggleAutoRefresh();
            _trayMenu.Items.Add(_trayAutoItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Exit", null, (_, _) => { _forceExit = true; Close(); });
            _trayIcon = new NotifyIcon
            {
                Icon = icon,
                Text = "RTSAS Rattle Edition",
                Visible = true,
                ContextMenuStrip = _trayMenu
            };
            _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            // Tray support is optional; the application remains usable.
            _trayIcon = new NotifyIcon();
        }
    }

    private async void MainForm_Load(object? sender, EventArgs e)
    {
        try
        {
            _services.AttachUi(SynchronizationContext.Current);
            Theme.ApplyWindowChrome(this);
            ApplyWindowSettings();
            _services.StartRuntime();
            UpdateRuntimeUi();
            ApplyAutoTimer();
            _initialized = true;
            await RefreshNowAsync();
            if (_services.StartupErrors.Count > 0)
            {
                MessageBox.Show(this,
                    "Some services could not start:\n\n" + string.Join("\n", _services.StartupErrors.Select(s => "• " + s)) +
                    "\n\nYou can change ports or disable the conflicting service in Settings.",
                    "RTSAS Rattle Edition", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            _services.Audit.Log(AuditCategory.System, "", "Startup Error", ex.Message);
            MessageBox.Show(this, "Startup encountered an error:\n\n" + ex.Message, "RTSAS Rattle Edition",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyWindowChrome(this);
    }

    private void ApplyWindowSettings()
    {
        try
        {
            var settings = _services.Settings;
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
            var width = Math.Clamp(settings.WindowWidth, 1100, Math.Max(1100, area.Width));
            var height = Math.Clamp(settings.WindowHeight, 700, Math.Max(700, area.Height));
            Width = width;
            Height = height;
            if (settings.WindowLeft >= 0 && settings.WindowTop >= 0 &&
                settings.WindowLeft < area.Right - 100 && settings.WindowTop < area.Bottom - 100)
            {
                StartPosition = FormStartPosition.Manual;
                Location = new Point(settings.WindowLeft, settings.WindowTop);
            }
            if (settings.IsMaximized)
                WindowState = FormWindowState.Maximized;
        }
        catch { }
    }

    private void ShowPage(PageKind kind)
    {
        _currentPage = kind;
        if (!_pages.TryGetValue(kind, out var page))
        {
            page = CreatePage(kind);
            page.NavigateRequested += ShowPage;
            page.Dock = DockStyle.Fill;
            _pages[kind] = page;
            _contentHost.Controls.Add(page);
        }
        foreach (var pair in _pages)
            pair.Value.Visible = pair.Key == kind;
        page.Visible = true;
        page.BringToFront();
        foreach (var pair in _navButtons)
            pair.Value.Selected = pair.Key == kind;

        var (title, subtitle) = PageText(kind);
        _pageTitle.Text = title;
        _pageSubtitle.Text = subtitle;
        try { page.RefreshFromServices(); } catch { }
    }

    private AppPage CreatePage(PageKind kind) => kind switch
    {
        PageKind.Overview => new OverviewPage(_services),
        PageKind.Channels => new ChannelsPage(_services),
        PageKind.Listeners => new ListenersPage(_services),
        PageKind.Analytics => new AnalyticsPage(_services),
        PageKind.RemoteApi => new RemoteApiPage(_services),
        PageKind.Audit => new AuditPage(_services),
        PageKind.Settings => new SettingsPage(_services),
        PageKind.About => new AboutPage(_services),
        _ => new OverviewPage(_services)
    };

    private static (string title, string subtitle) PageText(PageKind kind) => kind switch
    {
        PageKind.Overview => ("Station overview", "Live status of your streams, listeners and local services."),
        PageKind.Channels => ("Channels & mounts", "Manage monitoring targets and embedded streaming mounts."),
        PageKind.Listeners => ("Connected listeners", "Inspect, copy and manage connected client sessions."),
        PageKind.Analytics => ("24-hour analytics", "Listener, bandwidth and latency history with CSV export."),
        PageKind.RemoteApi => ("Remote API", "LAN/WAN remote control, users and granular permissions."),
        PageKind.Audit => ("Audit log", "Configuration changes, authentication events and stream alerts."),
        PageKind.Settings => ("Settings", "Security, monitoring, streaming server and application behavior."),
        PageKind.About => ("About RTSAS Rattle", "Version, Rattle core status, diagnostics and upstream information."),
        _ => ("RTSAS Rattle", string.Empty)
    };

    private void UpdateRuntimeUi()
    {
        if (IsDisposed || _closing) return;
        var p = Theme.P;
        try
        {
            _streamPill.SetStatus(_services.Streaming.IsRunning ? $"LIVE :{_services.Streaming.Port}" : "STREAMING OFF",
                _services.Streaming.IsRunning ? p.Success : p.Danger);
            _apiPill.SetStatus(_services.RemoteApi.IsRunning ? $"API :{_services.RemoteApi.Port}" : "API OFF",
                _services.RemoteApi.IsRunning ? p.Success : p.Muted);
            _corePill.SetStatus(_services.Rattle.CoreInUse ? "RATTLE" : "FALLBACK",
                _services.Rattle.CoreInUse ? p.Success : p.Warning);

            var statuses = _services.GetStatusSnapshot();
            var channels = _services.GetChannelsSnapshot();
            var active = channels.Count(c => c.Enabled);
            var online = channels.Count(c => c.Enabled && statuses.TryGetValue(c.Id, out var s) && s.IsOnline);
            var listeners = channels.Where(c => c.Enabled && statuses.ContainsKey(c.Id)).Sum(c => statuses[c.Id].ConcurrentListeners);
            _statusLeft.Text = _services.IsRefreshing
                ? "Refreshing streams..."
                : !string.IsNullOrEmpty(_services.LastRefreshError)
                    ? "Refresh error: " + Ui.Truncate(_services.LastRefreshError, 90)
                    : _services.LastRefreshAt == default
                        ? "Waiting for the first refresh"
                        : $"Last refresh {_services.LastRefreshAt:HH:mm:ss} · {_services.LastRefreshDurationMs} ms · {_services.RefreshCount} cycles";
            _statusRight.Text = $"{online}/{active} online · {listeners:N0} listeners";
            var trayText = $"RTSAS Rattle | {online}/{active} online | {listeners:N0} listeners";
            if (trayText.Length > 63) trayText = trayText[..63];
            _trayIcon.Text = trayText;
            _trayAutoItem.Text = _services.Settings.AutoRefreshEnabled ? "Pause auto-monitor" : "Resume auto-monitor";
        }
        catch { }
    }

    private void ApplyAutoTimer()
    {
        _pollTimer.Stop();
        if (!_services.Settings.AutoRefreshEnabled)
            return;
        _pollTimer.Interval = Math.Clamp(_services.Settings.PollingIntervalSeconds, 1, 300) * 1000;
        _pollTimer.Start();
    }

    private async Task OnPollAsync()
    {
        if (!_services.Settings.AutoRefreshEnabled || _services.IsRefreshing)
            return;
        await RefreshNowAsync();
    }

    private async Task RefreshNowAsync()
    {
        try
        {
            await _services.RefreshStreamsAsync();
        }
        catch (Exception ex)
        {
            _services.Audit.Log(AuditCategory.System, "", "Refresh Error", ex.Message);
        }
        SafeUi(UpdateRuntimeUi);
    }

    private void ToggleAutoRefresh()
    {
        lock (_services.SyncRoot)
        {
            _services.Settings.AutoRefreshEnabled = !_services.Settings.AutoRefreshEnabled;
            try { _services.Config.SaveSettings(_services.Settings); }
            catch (Exception ex) { _services.Audit.Log(AuditCategory.System, "", "Settings Error", ex.Message); }
        }
        ApplyAutoTimer();
        UpdateRuntimeUi();
    }

    private void ToggleTheme()
    {
        Theme.SetDark(!Theme.IsDark);
        lock (_services.SyncRoot)
        {
            _services.Settings.DarkModeEnabled = Theme.IsDark;
            try { _services.Config.SaveSettings(_services.Settings); }
            catch (Exception ex) { _services.Audit.Log(AuditCategory.System, "", "Settings Error", ex.Message); }
        }
        RebuildForTheme();
    }

    private void RebuildForTheme()
    {
        foreach (var page in _pages.Values)
        {
            try { page.Dispose(); } catch { }
        }
        _pages.Clear();
        BuildShell();
        ShowPage(_currentPage);
        UpdateRuntimeUi();
    }

    private void OnRuntimeChanged()
    {
        SafeUi(() =>
        {
            ApplyAutoTimer();
            UpdateRuntimeUi();
        });
    }

    private void OnStatusesUpdated(Dictionary<Guid, StreamStatus> statuses) => SafeUi(UpdateRuntimeUi);

    private void OnAuditAdded(AuditLogEntry entry) => SafeUi(UpdateRuntimeUi);

    private void OnNotice(string message) => SafeUi(() => _statusLeft.Text = message);

    private void OnStreamOffline(string name, string message)
    {
        SafeUi(() =>
        {
            if (_services.Settings.NotifyOnStreamOffline && _trayIcon.Visible)
            {
                try { _trayIcon.ShowBalloonTip(3000, "Stream offline", $"{name} is offline: {message}", ToolTipIcon.Warning); } catch { }
            }
            UpdateRuntimeUi();
        });
    }

    private void SafeUi(Action action)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try
            {
                if (IsHandleCreated) BeginInvoke(action);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        action();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        ShowInTaskbar = true;
        BringToFront();
        Activate();
    }

    private void MainForm_Resize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized && _services.Settings.MinimizeToTray && _initialized)
        {
            Hide();
            ShowInTaskbar = false;
            try { _trayIcon.ShowBalloonTip(1500, "RTSAS Rattle", "Running in the system tray. Double-click the icon to open.", ToolTipIcon.Info); } catch { }
        }
    }

    private void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.N)
        {
            ShowPage(PageKind.Channels);
            if (_pages.TryGetValue(PageKind.Channels, out var p) && p is ChannelsPage channels)
                channels.AddChannelInteractive(this);
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.F5)
        {
            _ = RefreshNowAsync();
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.G)
        {
            ShowPage(PageKind.Analytics);
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.L)
        {
            ShowPage(PageKind.Listeners);
            e.Handled = true;
            return;
        }
        if (e.Control && e.KeyCode == Keys.Oemcomma)
        {
            ShowPage(PageKind.Settings);
            e.Handled = true;
            return;
        }
        if (_pages.TryGetValue(_currentPage, out var current) && current is ChannelsPage cp && cp.HandleShortcut(e.KeyData))
            e.Handled = true;
    }

    private void OpenRemoteConsole()
    {
        using var login = new RemoteLoginForm();
        if (login.ShowDialog(this) == DialogResult.OK && login.Client != null && login.Session != null)
        {
            login.TransferClient();
            using var remote = new RemoteMainForm(login.Client, login.Session);
            remote.ShowDialog(this);
        }
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && _services.Settings.CloseToTray && !_forceExit)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            try { _trayIcon.ShowBalloonTip(1500, "RTSAS Rattle", "Continuing to monitor in the background. Double-click the tray icon to restore.", ToolTipIcon.Info); } catch { }
            return;
        }

        _closing = true;
        _pollTimer.Stop();
        _services.StatusesUpdated -= OnStatusesUpdated;
        _services.RuntimeStateChanged -= OnRuntimeChanged;
        _services.RefreshingChanged -= OnRuntimeChanged;
        _services.CoreStatusChanged -= OnRuntimeChanged;
        _services.StreamOffline -= OnStreamOffline;
        _services.Notice -= OnNotice;
        _services.AuditAdded -= OnAuditAdded;

        try
        {
            var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (bounds.Width > 400 && bounds.Height > 400)
            {
                lock (_services.SyncRoot)
                {
                    _services.Settings.WindowWidth = bounds.Width;
                    _services.Settings.WindowHeight = bounds.Height;
                    _services.Settings.WindowLeft = bounds.Left;
                    _services.Settings.WindowTop = bounds.Top;
                    _services.Settings.IsMaximized = WindowState == FormWindowState.Maximized;
                }
            }
            lock (_services.SyncRoot)
                _services.Config.SaveSettings(_services.Settings);
        }
        catch { }

        try
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayMenu.Dispose();
        }
        catch { }
    }
}

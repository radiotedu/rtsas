using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class OverviewPage : AppPage
{
    private readonly MetricCard _channelsMetric;
    private readonly MetricCard _listenersMetric;
    private readonly MetricCard _trafficMetric;
    private readonly MetricCard _uptimeMetric;
    private readonly FlowLayoutPanel _channelFlow;
    private readonly Label _serviceStreaming;
    private readonly Label _serviceApi;
    private readonly Label _serviceCore;
    private readonly Label _serviceRefresh;
    private readonly Label _activityLabel;
    private readonly Label _channelsTitle;
    private readonly RoundedButton _demoButton;

    public OverviewPage(AppServices services) : base(services)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 126));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var metrics = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0, 0, 0, 12)
        };
        for (var i = 0; i < 4; i++)
            metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        _channelsMetric = new MetricCard("Channels online", "—", "active monitoring targets") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0) };
        _listenersMetric = new MetricCard("Listeners now", "0", "across enabled channels") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0) };
        _trafficMetric = new MetricCard("24h traffic", "0 MB", "estimated data transfer") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0) };
        _uptimeMetric = new MetricCard("24h uptime", "—", "average across channels") { Dock = DockStyle.Fill, Margin = new Padding(0) };
        metrics.Controls.Add(_channelsMetric, 0, 0);
        metrics.Controls.Add(_listenersMetric, 1, 0);
        metrics.Controls.Add(_trafficMetric, 2, 0);
        metrics.Controls.Add(_uptimeMetric, 3, 0);
        root.Controls.Add(metrics, 0, 0);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var channelsCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 14, 14, 14),
            Margin = new Padding(0, 0, 12, 0)
        };
        var header = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.P.Card };
        _channelsTitle = Ui.SectionTitle("Live channels");
        _channelsTitle.Location = new Point(0, 6);
        header.Controls.Add(_channelsTitle);
        var headerButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            BackColor = Theme.P.Card,
            Padding = new Padding(0),
            Margin = new Padding(0)
        };
        var addButton = Ui.SecondaryButton("Add channel", 108, 32);
        addButton.SurfaceColor = Theme.P.Card;
        addButton.Font = Theme.Font(8.5f, FontStyle.Bold);
        addButton.Margin = new Padding(0, 0, 6, 0);
        addButton.Click += (_, _) => ChannelActions.AddChannel(FindForm(), Services);
        _demoButton = Ui.SecondaryButton("Start demo", 98, 32);
        _demoButton.SurfaceColor = Theme.P.Card;
        _demoButton.Font = Theme.Font(8.5f, FontStyle.Bold);
        _demoButton.Margin = new Padding(0, 0, 6, 0);
        _demoButton.Click += async (_, _) =>
        {
            try
            {
                if (Services.IsDemoRunning)
                {
                    Services.StopDemo();
                }
                else
                {
                    var (ok, error) = await Services.StartDemoAsync();
                    if (!ok)
                        MessageBox.Show(FindForm(), "Could not start the demo feed:\n\n" + error, "Demo feed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                Services.Audit.Log(AuditCategory.System, "Demo Feed", "Error", ex.Message);
            }
            RefreshFromServices();
        };
        var refreshButton = Ui.GhostButton("Refresh", 78, 32);
        refreshButton.SurfaceColor = Theme.P.Card;
        refreshButton.Click += async (_, _) =>
        {
            try { await Services.RefreshStreamsAsync(); }
            catch (Exception ex) { Services.Audit.Log(AuditCategory.System, "", "Refresh Error", ex.Message); }
            RefreshFromServices();
        };
        headerButtons.Controls.Add(addButton);
        headerButtons.Controls.Add(_demoButton);
        headerButtons.Controls.Add(refreshButton);
        header.Controls.Add(headerButtons);
        channelsCard.Controls.Add(header);

        _channelFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = Theme.P.Card,
            Padding = new Padding(0, 8, 4, 0),
            Margin = new Padding(0)
        };
        _channelFlow.Resize += (_, _) => LayoutChannelCards();
        channelsCard.Controls.Add(_channelFlow);
        _channelFlow.BringToFront();
        content.Controls.Add(channelsCard, 0, 0);

        var rightColumn = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        rightColumn.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.Absolute, 190));
        rightColumn.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var servicesCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18),
            Margin = new Padding(0, 0, 0, 12)
        };
        var servicesTitle = Ui.SectionTitle("Local services");
        servicesTitle.Location = new Point(18, 14);
        servicesCard.Controls.Add(servicesTitle);
        _serviceStreaming = Ui.Label(string.Empty, 9f, Theme.P.Muted);
        _serviceStreaming.AutoSize = false;
        _serviceStreaming.Location = new Point(18, 50);
        _serviceStreaming.Size = new Size(400, 22);
        _serviceStreaming.AutoEllipsis = true;
        _serviceApi = Ui.Label(string.Empty, 9f, Theme.P.Muted);
        _serviceApi.AutoSize = false;
        _serviceApi.Location = new Point(18, 78);
        _serviceApi.Size = new Size(400, 22);
        _serviceApi.AutoEllipsis = true;
        _serviceCore = Ui.Label(string.Empty, 9f, Theme.P.Muted);
        _serviceCore.AutoSize = false;
        _serviceCore.Location = new Point(18, 106);
        _serviceCore.Size = new Size(400, 22);
        _serviceCore.AutoEllipsis = true;
        _serviceRefresh = Ui.Muted(string.Empty, 8.5f);
        _serviceRefresh.AutoSize = false;
        _serviceRefresh.Location = new Point(18, 140);
        _serviceRefresh.Size = new Size(400, 20);
        _serviceRefresh.AutoEllipsis = true;
        servicesCard.Controls.Add(_serviceStreaming);
        servicesCard.Controls.Add(_serviceApi);
        servicesCard.Controls.Add(_serviceCore);
        servicesCard.Controls.Add(_serviceRefresh);
        servicesCard.Resize += (_, _) =>
        {
            var width = Math.Max(120, servicesCard.ClientSize.Width - 36);
            _serviceStreaming.Width = width;
            _serviceApi.Width = width;
            _serviceCore.Width = width;
            _serviceRefresh.Width = width;
        };
        rightColumn.Controls.Add(servicesCard, 0, 0);

        var activityCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0)
        };
        var activityTitle = Ui.SectionTitle("Recent activity");
        activityTitle.Dock = DockStyle.Top;
        activityTitle.Height = 30;
        activityCard.Controls.Add(activityTitle);
        _activityLabel = Ui.Muted("No audit events yet.", 8.5f);
        _activityLabel.Dock = DockStyle.Fill;
        _activityLabel.AutoSize = false;
        _activityLabel.Padding = new Padding(0, 6, 0, 0);
        activityCard.Controls.Add(_activityLabel);
        _activityLabel.BringToFront();
        rightColumn.Controls.Add(activityCard, 0, 1);
        content.Controls.Add(rightColumn, 1, 0);
        root.Controls.Add(content, 0, 1);
        Controls.Add(root);

        Services.StatusesUpdated += OnServicesChanged;
        Services.AuditAdded += OnAuditAdded;
        Services.RuntimeStateChanged += OnRuntimeChanged;
        Services.CoreStatusChanged += OnRuntimeChanged;
    }

    private void OnServicesChanged(Dictionary<Guid, StreamStatus> statuses) =>
        SafeUi(() => { if (Visible) RefreshFromServices(); });

    private void OnAuditAdded(AuditLogEntry entry) =>
        SafeUi(() => { if (Visible) RefreshFromServices(); });

    private void OnRuntimeChanged() =>
        SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.StatusesUpdated -= OnServicesChanged;
        Services.AuditAdded -= OnAuditAdded;
        Services.RuntimeStateChanged -= OnRuntimeChanged;
        Services.CoreStatusChanged -= OnRuntimeChanged;
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        var channels = Services.GetChannelsSnapshot();
        var statuses = Services.GetStatusSnapshot();

        var active = channels.Count(c => c.Enabled);
        var online = channels.Count(c => c.Enabled && statuses.TryGetValue(c.Id, out var s) && s.IsOnline);
        var listeners = channels.Where(c => c.Enabled && statuses.ContainsKey(c.Id)).Sum(c => statuses[c.Id].ConcurrentListeners);
        _channelsMetric.SetValue($"{online}/{active}", active == 0 ? "add a channel to begin" : "online / active monitoring targets");
        _listenersMetric.SetValue(listeners.ToString("N0"), $"{channels.Count(c => c.Enabled)} enabled channel(s)");
        double traffic = 0;
        double uptimeSum = 0;
        var uptimeCount = 0;
        foreach (var channel in channels)
        {
            var metrics = Services.History.GetMetricsSummary(channel.Id);
            traffic += metrics.TotalMegaBytesTransferred;
            if (metrics.TotalSnapshots > 0)
            {
                uptimeSum += metrics.UptimePercentage;
                uptimeCount++;
            }
        }
        _trafficMetric.SetValue(traffic >= 1024 ? $"{traffic / 1024:0.00} GB" : $"{traffic:0.0} MB", "24-hour estimate");
        _uptimeMetric.SetValue(uptimeCount > 0 ? $"{uptimeSum / uptimeCount:0.0}%" : "—", uptimeCount > 0 ? "average across channels" : "no history yet");

        _channelsTitle.Text = $"Live channels · {channels.Count}";
        _demoButton.Text = Services.IsDemoRunning ? "Stop demo" : "Start demo";

        foreach (Control control in _channelFlow.Controls.Cast<Control>().ToList())
        {
            _channelFlow.Controls.Remove(control);
            control.Dispose();
        }
        if (channels.Count == 0)
        {
            var empty = Ui.Muted("No channels yet.\n\nUse Add channel, or import a TinyIce / legacy RTSAS configuration from the Channels page to start monitoring.", 10f);
            empty.AutoSize = true;
            empty.MaximumSize = new Size(520, 0);
            empty.Margin = new Padding(8, 24, 0, 0);
            _channelFlow.Controls.Add(empty);
        }
        else
        {
            foreach (var channel in channels)
            {
                var card = new ChannelCard(channel, statuses.GetValueOrDefault(channel.Id));
                card.ListenersClicked += ch =>
                {
                    Services.SelectedChannelId = ch.Id;
                    Navigate(PageKind.Listeners);
                };
                card.AnalyticsClicked += ch =>
                {
                    Services.SelectedChannelId = ch.Id;
                    Navigate(PageKind.Analytics);
                };
                card.EditClicked += ch =>
                {
                    ChannelActions.EditChannel(FindForm(), Services, ch.Id);
                    RefreshFromServices();
                };
                _channelFlow.Controls.Add(card);
            }
        }
        LayoutChannelCards();

        var p = Theme.P;
        _serviceStreaming.Text = Services.Streaming.IsRunning
            ? $"●  Streaming  ·  port {Services.Streaming.Port}"
            : "○  Streaming  ·  stopped";
        _serviceStreaming.ForeColor = Services.Streaming.IsRunning ? p.Success : p.Muted;
        _serviceApi.Text = Services.RemoteApi.IsRunning
            ? $"●  Remote API  ·  port {Services.RemoteApi.Port}  ·  {Services.RemoteApi.ActiveSessionCount} session(s)"
            : "○  Remote API  ·  stopped";
        _serviceApi.ForeColor = Services.RemoteApi.IsRunning ? p.Success : p.Muted;
        _serviceCore.Text = Services.Rattle.CoreInUse
            ? $"●  Rattle core  ·  {Services.Rattle.CoreVersion}"
            : $"▲  Rattle core fallback  ·  {Ui.Truncate(Services.Rattle.CoreError, 80)}";
        _serviceCore.ForeColor = Services.Rattle.CoreInUse ? p.Success : p.Warning;
        _serviceRefresh.Text = Services.LastRefreshAt == default
            ? "Waiting for the first monitoring cycle."
            : $"Last refresh {Services.LastRefreshAt:HH:mm:ss}  ·  {Services.LastRefreshDurationMs} ms  ·  {Services.RefreshCount} cycle(s)";
        _serviceRefresh.ForeColor = p.Muted;

        var entries = Services.Audit.GetEntries().Take(5).ToList();
        _activityLabel.Font = Theme.Font(8.2f);
        _activityLabel.Text = entries.Count == 0
            ? "No audit events yet."
            : string.Join("\n", entries.Select(e => $"{e.FormattedTimestamp[11..]}  {e.CategoryDisplayName,-7}  {Ui.Truncate(string.IsNullOrWhiteSpace(e.ChannelName) ? e.Action : e.ChannelName + " · " + e.Action, 42)}"));
        _activityLabel.ForeColor = p.Muted;
    }

    private void LayoutChannelCards()
    {
        var width = Math.Max(260, _channelFlow.ClientSize.Width - 8);
        foreach (Control control in _channelFlow.Controls)
        {
            if (control is ChannelCard)
                control.Width = width;
        }
    }
}

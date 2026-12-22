using System.Globalization;
using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class AnalyticsPage : AppPage
{
    private sealed record ChannelItem(Guid Id, string Name, string MountPath)
    {
        public override string ToString() => $"{Name} ({MountPath})";
    }

    private readonly ThemedComboBox _channelBox;
    private readonly List<ChannelItem> _items = new();
    private readonly MetricCard _peakCard;
    private readonly MetricCard _averageCard;
    private readonly MetricCard _dataCard;
    private readonly MetricCard _uptimeCard;
    private readonly MetricCard _latencyCard;
    private readonly HistoricalChartControl _listenersChart;
    private readonly HistoricalChartControl _dataChart;
    private readonly HistoricalChartControl _latencyChart;
    private readonly DataGridView _grid;
    private readonly Label _statusLabel;
    private bool _reloading;

    public AnalyticsPage(AppServices services) : base(services)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.None,
            Location = new Point(0, 0),
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 180));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 156));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            BackColor = Theme.P.Background,
            Padding = new Padding(0, 0, 0, 8),
            Margin = new Padding(0)
        };
        var channelLabel = Ui.FieldLabel("CHANNEL");
        channelLabel.Margin = new Padding(0, 9, 6, 0);
        _channelBox = new ThemedComboBox { Width = 320, Margin = new Padding(0, 0, 10, 6) };
        _channelBox.SelectedIndexChanged += (_, _) =>
        {
            if (_reloading) return;
            if (_channelBox.SelectedItem is ChannelItem item)
                Services.SelectedChannelId = item.Id;
            LoadAnalytics();
        };
        var refresh = Ui.SecondaryButton("Refresh", 80, 34);
        refresh.SurfaceColor = Theme.P.Background;
        refresh.Margin = new Padding(0, 0, 6, 6);
        refresh.Click += async (_, _) =>
        {
            try { await Services.RefreshStreamsAsync(); }
            catch (Exception ex) { Services.Audit.Log(AuditCategory.System, "", "Refresh Error", ex.Message); }
            LoadAnalytics();
        };
        var export = Ui.SecondaryButton("Export CSV", 96, 34);
        export.SurfaceColor = Theme.P.Background;
        export.Margin = new Padding(0, 0, 6, 6);
        export.Click += (_, _) => ExportCsv();
        _statusLabel = Ui.Muted("History is recorded after each monitoring refresh.", 8.5f);
        _statusLabel.Margin = new Padding(8, 9, 0, 0);
        toolbar.Controls.AddRange(new Control[] { channelLabel, _channelBox, refresh, export, _statusLabel });
        root.Controls.Add(toolbar, 0, 0);

        var summary = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0, 0, 0, 10)
        };
        for (var i = 0; i < 5; i++)
            summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        _peakCard = new MetricCard("Peak listeners", "—", "24-hour high") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _averageCard = new MetricCard("Average listeners", "—", "while online") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _dataCard = new MetricCard("Data transfer", "—", "estimated over 24h") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _uptimeCard = new MetricCard("Uptime", "—", "of recorded snapshots") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _latencyCard = new MetricCard("Average latency", "—", "online probes") { Dock = DockStyle.Fill, Margin = new Padding(0) };
        summary.Controls.Add(_peakCard, 0, 0);
        summary.Controls.Add(_averageCard, 1, 0);
        summary.Controls.Add(_dataCard, 2, 0);
        summary.Controls.Add(_uptimeCard, 3, 0);
        summary.Controls.Add(_latencyCard, 4, 0);
        root.Controls.Add(summary, 0, 1);

        var chartRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0, 0, 0, 10)
        };
        chartRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        chartRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _listenersChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        _dataChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        chartRow.Controls.Add(ChartCard(_listenersChart, new Padding(0, 0, 10, 0)), 0, 0);
        chartRow.Controls.Add(ChartCard(_dataChart, new Padding(0)), 1, 0);
        root.Controls.Add(chartRow, 0, 2);

        _latencyChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        var latencyCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(12),
            Margin = new Padding(0, 0, 0, 10)
        };
        latencyCard.Controls.Add(_latencyChart);
        root.Controls.Add(latencyCard, 0, 3);

        var logsCard = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(8),
            Margin = new Padding(0)
        };
        _grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_grid);
        _grid.Columns.Add(Column("Time", "time", 140));
        _grid.Columns.Add(Column("Status", "status", 76));
        _grid.Columns.Add(Column("Live", "listeners", 60));
        _grid.Columns.Add(Column("Bitrate", "bitrate", 80));
        _grid.Columns.Add(Column("Data MB", "data", 80));
        _grid.Columns.Add(Column("Latency", "latency", 76));
        _grid.Columns.Add(Column("Title / Status", "title", 320, fill: true));
        logsCard.Controls.Add(_grid);
        root.Controls.Add(logsCard, 0, 4);
        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Theme.P.Background
        };
        scroll.Controls.Add(root);
        Controls.Add(scroll);
        const int contentMinHeight = 646;
        void LayoutContent()
        {
            root.Width = Math.Max(200, scroll.ClientSize.Width);
            root.Height = Math.Max(contentMinHeight, scroll.ClientSize.Height);
        }
        scroll.Resize += (_, _) => LayoutContent();
        LayoutContent();

        Services.StatusesUpdated += OnStatuses;
        Services.RuntimeStateChanged += OnRuntime;
    }

    private static RoundedPanel ChartCard(HistoricalChartControl chart, Padding margin)
    {
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            CornerRadius = 14,
            Padding = new Padding(10),
            Margin = margin
        };
        card.Controls.Add(chart);
        return card;
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void OnStatuses(Dictionary<Guid, StreamStatus> statuses) => SafeUi(() => { if (Visible) LoadAnalytics(); });
    private void OnRuntime() => SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.StatusesUpdated -= OnStatuses;
        Services.RuntimeStateChanged -= OnRuntime;
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        var channels = Services.GetChannelsSnapshot();
        var selected = (_channelBox.SelectedItem as ChannelItem)?.Id ?? Services.SelectedChannelId;
        _reloading = true;
        _items.Clear();
        _channelBox.Items.Clear();
        foreach (var channel in channels)
        {
            var item = new ChannelItem(channel.Id, channel.Name, channel.MountPath);
            _items.Add(item);
            _channelBox.Items.Add(item);
        }
        if (_items.Count > 0)
        {
            var index = 0;
            if (selected.HasValue)
            {
                var found = _items.FindIndex(i => i.Id == selected.Value);
                if (found >= 0) index = found;
            }
            _channelBox.SelectedIndex = index;
            Services.SelectedChannelId = _items[index].Id;
        }
        _reloading = false;
        LoadAnalytics();
    }

    private void LoadAnalytics()
    {
        if (IsDisposed) return;
        if (_channelBox.SelectedItem is not ChannelItem item)
        {
            _grid.Rows.Clear();
            _listenersChart.SetSeries("Concurrent listeners (24h)", "listeners", Theme.P.Accent, Array.Empty<ChartPoint>());
            _dataChart.SetSeries("Data transfer (cumulative MB)", "MB", Theme.P.Info, Array.Empty<ChartPoint>());
            _latencyChart.SetSeries("Probe latency (24h)", "ms", Theme.P.Warning, Array.Empty<ChartPoint>());
            _peakCard.SetValue("—", "add a channel first");
            _averageCard.SetValue("—", "add a channel first");
            _dataCard.SetValue("—", "add a channel first");
            _uptimeCard.SetValue("—", "add a channel first");
            _latencyCard.SetValue("—", "add a channel first");
            _statusLabel.Text = "No channels configured.";
            return;
        }

        var history = Services.History.Get24HourHistory(item.Id);
        var metrics = Services.History.GetMetricsSummary(item.Id);
        _peakCard.SetValue(metrics.PeakListeners.ToString("N0"));
        _averageCard.SetValue(metrics.AverageListeners.ToString("0.0"));
        _dataCard.SetValue(metrics.TotalMegaBytesTransferred >= 1024
            ? $"{metrics.TotalMegaBytesTransferred / 1024:0.00} GB"
            : $"{metrics.TotalMegaBytesTransferred:0.0} MB");
        _uptimeCard.SetValue(metrics.TotalSnapshots > 0 ? $"{metrics.UptimePercentage:0.0}%" : "—");
        _latencyCard.SetValue(metrics.TotalSnapshots > 0 ? $"{metrics.AverageLatencyMs:0} ms" : "—");

        _listenersChart.SetSeries("Concurrent listeners (24h)", "listeners", Theme.P.Accent,
            history.Select(h => new ChartPoint(h.Timestamp, h.Listeners)));
        var cumulative = new List<ChartPoint>();
        double total = 0;
        foreach (var point in history)
        {
            total += point.MegaBytesTransferred;
            cumulative.Add(new ChartPoint(point.Timestamp, total));
        }
        _dataChart.SetSeries("Data transfer (cumulative MB)", "MB", Theme.P.Info, cumulative);
        _latencyChart.SetSeries("Probe latency (24h)", "ms", Theme.P.Warning,
            history.Select(h => new ChartPoint(h.Timestamp, h.LatencyMs)));

        _grid.Rows.Clear();
        foreach (var log in history.OrderByDescending(h => h.Timestamp))
        {
            var rowIndex = _grid.Rows.Add(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                log.IsOnline ? "Online" : "Offline", log.Listeners.ToString("N0"),
                log.BitRateKbps > 0 ? $"{log.BitRateKbps} kbps" : "-",
                $"{log.MegaBytesTransferred:0.00} MB",
                log.LatencyMs > 0 ? $"{log.LatencyMs} ms" : "-",
                !string.IsNullOrWhiteSpace(log.SongTitle) ? log.SongTitle : log.StatusMessage);
            var row = _grid.Rows[rowIndex];
            row.Height = 34;
            row.Cells["status"].Style.ForeColor = log.IsOnline ? Theme.P.Success : Theme.P.Danger;
            row.Cells["status"].Style.Font = Theme.Font(8.8f, FontStyle.Bold);
        }
        _statusLabel.Text = history.Count == 0
            ? "No history yet — data appears after the first refreshes."
            : $"{history.Count} snapshot(s) in the last 24 hours · latest {history[^1].Timestamp:HH:mm:ss}";
    }

    private string CsvEscape(string? value)
    {
        var text = value ?? string.Empty;
        try { return Services.Rattle.CsvField(text); }
        catch { return RattleReference.CsvField(text); }
    }

    private void ExportCsv()
    {
        if (_channelBox.SelectedItem is not ChannelItem item)
        {
            Info(FindForm(), "Select a channel first.");
            return;
        }
        var history = Services.History.Get24HourHistory(item.Id);
        if (history.Count == 0)
        {
            Info(FindForm(), "There are no log entries to export yet.");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"stream_logs_{item.MountPath.TrimStart('/').Replace('/', '_')}_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Timestamp,Status,ConcurrentListeners,BitRateKbps,DataTransferMB,LatencyMs,SongTitle");
            foreach (var log in history)
            {
                sb.Append(CsvEscape(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"))).Append(',');
                sb.Append(CsvEscape(log.IsOnline ? "ONLINE" : "OFFLINE")).Append(',');
                sb.Append(log.Listeners.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(log.BitRateKbps.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(log.MegaBytesTransferred.ToString("F4", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(log.LatencyMs.ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.AppendLine(CsvEscape(log.SongTitle));
            }
            File.WriteAllText(dialog.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
            Info(FindForm(), $"Exported {history.Count} log record(s) to:\n{dialog.FileName}", "Export complete");
        }
        catch (Exception ex)
        {
            Error(FindForm(), "Could not export CSV: " + ex.Message);
        }
    }
}

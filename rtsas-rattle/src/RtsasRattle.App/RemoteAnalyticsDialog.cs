using System.Globalization;
using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteAnalyticsDialog : Form
{
    private readonly RemoteApiClient _client;
    private readonly RemoteStreamItem _stream;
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

    public RemoteAnalyticsDialog(RemoteApiClient client, RemoteStreamItem stream)
    {
        _client = client;
        _stream = stream;
        Text = $"Remote Analytics · {stream.Name}";
        MinimumSize = new Size(980, 700);
        Size = new Size(1140, 780);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Theme.P.Background,
            Padding = new Padding(18, 12, 18, 14),
            Margin = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 106));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 220));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 138));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var heading = Ui.Label($"24-hour analytics · {stream.Name}", 16f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(0, 4);
        root.Controls.Add(heading, 0, 0);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Theme.P.Background, Padding = new Padding(0, 0, 0, 6) };
        var refresh = Ui.SecondaryButton("Refresh", 80, 32);
        refresh.SurfaceColor = Theme.P.Background;
        refresh.Margin = new Padding(0, 0, 8, 0);
        refresh.Click += async (_, _) => await LoadAsync();
        var export = Ui.SecondaryButton("Export CSV", 96, 32);
        export.SurfaceColor = Theme.P.Background;
        export.Margin = new Padding(0, 0, 8, 0);
        export.Click += (_, _) => ExportCsv();
        _statusLabel = Ui.Muted($"Channel: {_stream.Host}:{_stream.Port}{_stream.MountPath}", 8.5f);
        _statusLabel.Margin = new Padding(4, 8, 0, 0);
        toolbar.Controls.AddRange(new Control[] { refresh, export, _statusLabel });
        root.Controls.Add(toolbar, 0, 1);

        var summary = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, BackColor = Theme.P.Background, Margin = new Padding(0), Padding = new Padding(0, 0, 0, 10) };
        for (var i = 0; i < 5; i++) summary.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        _peakCard = new MetricCard("Peak listeners", "—") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _averageCard = new MetricCard("Average listeners", "—") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _dataCard = new MetricCard("Data transfer", "—") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _uptimeCard = new MetricCard("Uptime", "—") { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        _latencyCard = new MetricCard("Average latency", "—") { Dock = DockStyle.Fill, Margin = new Padding(0) };
        summary.Controls.Add(_peakCard, 0, 0);
        summary.Controls.Add(_averageCard, 1, 0);
        summary.Controls.Add(_dataCard, 2, 0);
        summary.Controls.Add(_uptimeCard, 3, 0);
        summary.Controls.Add(_latencyCard, 4, 0);
        root.Controls.Add(summary, 0, 2);

        var chartRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.P.Background, Margin = new Padding(0), Padding = new Padding(0, 0, 0, 10) };
        chartRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        chartRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _listenersChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        _dataChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        chartRow.Controls.Add(ChartCard(_listenersChart, new Padding(0, 0, 10, 0)), 0, 0);
        chartRow.Controls.Add(ChartCard(_dataChart, new Padding(0)), 1, 0);
        root.Controls.Add(chartRow, 0, 3);

        _latencyChart = new HistoricalChartControl { Dock = DockStyle.Fill };
        var latencyCard = new RoundedPanel { Dock = DockStyle.Fill, FillColor = Theme.P.Card, BorderColor = Theme.P.Border, CornerRadius = 14, Padding = new Padding(10), Margin = new Padding(0, 0, 0, 10) };
        latencyCard.Controls.Add(_latencyChart);
        root.Controls.Add(latencyCard, 0, 4);

        var logsCard = new RoundedPanel { Dock = DockStyle.Fill, FillColor = Theme.P.Card, BorderColor = Theme.P.Border, CornerRadius = 14, Padding = new Padding(8), Margin = new Padding(0) };
        _grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_grid);
        _grid.Columns.Add(Column("Time", "time", 140));
        _grid.Columns.Add(Column("Status", "status", 74));
        _grid.Columns.Add(Column("Live", "listeners", 60));
        _grid.Columns.Add(Column("Bitrate", "bitrate", 80));
        _grid.Columns.Add(Column("Data MB", "data", 80));
        _grid.Columns.Add(Column("Latency", "latency", 76));
        _grid.Columns.Add(Column("Title / Status", "title", 300, fill: true));
        logsCard.Controls.Add(_grid);
        root.Controls.Add(logsCard, 0, 5);
        Controls.Add(root);
        Shown += async (_, _) => await LoadAsync();
    }

    private static RoundedPanel ChartCard(HistoricalChartControl chart, Padding margin)
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, FillColor = Theme.P.Card, BorderColor = Theme.P.Border, CornerRadius = 14, Padding = new Padding(10), Margin = margin };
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

    private List<RemoteSnapshotLog> _history = new();

    private async Task LoadAsync()
    {
        _statusLabel.ForeColor = Theme.P.Warning;
        _statusLabel.Text = "Loading 24-hour history from the remote server...";
        var (success, error, metrics, history) = await _client.GetHistoryAsync(_stream.Id);
        if (!success)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Could not load analytics: " + error;
            return;
        }
        _history = history;
        _peakCard.SetValue(metrics.PeakListeners.ToString("N0"));
        _averageCard.SetValue(metrics.AverageListeners.ToString("0.0"));
        _dataCard.SetValue(metrics.TotalMegaBytesTransferred >= 1024 ? $"{metrics.TotalMegaBytesTransferred / 1024:0.00} GB" : $"{metrics.TotalMegaBytesTransferred:0.0} MB");
        _uptimeCard.SetValue(metrics.TotalSnapshots > 0 ? $"{metrics.UptimePercentage:0.0}%" : "—");
        _latencyCard.SetValue(metrics.TotalSnapshots > 0 ? $"{metrics.AverageLatencyMs:0} ms" : "—");

        _listenersChart.SetSeries("Concurrent listeners (24h)", "listeners", Theme.P.Accent, history.Select(h => new ChartPoint(h.Timestamp, h.Listeners)));
        var cumulative = new List<ChartPoint>();
        double total = 0;
        foreach (var h in history) { total += h.MegaBytesTransferred; cumulative.Add(new ChartPoint(h.Timestamp, total)); }
        _dataChart.SetSeries("Data transfer (cumulative MB)", "MB", Theme.P.Info, cumulative);
        _latencyChart.SetSeries("Probe latency (24h)", "ms", Theme.P.Warning, history.Select(h => new ChartPoint(h.Timestamp, h.LatencyMs)));

        _grid.Rows.Clear();
        foreach (var log in history.OrderByDescending(h => h.Timestamp))
        {
            var rowIndex = _grid.Rows.Add(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"), log.IsOnline ? "Online" : "Offline",
                log.Listeners.ToString("N0"), log.BitRateKbps > 0 ? $"{log.BitRateKbps} kbps" : "-",
                $"{log.MegaBytesTransferred:0.00} MB", log.LatencyMs > 0 ? $"{log.LatencyMs} ms" : "-",
                !string.IsNullOrWhiteSpace(log.SongTitle) ? log.SongTitle : log.StatusMessage);
            var row = _grid.Rows[rowIndex];
            row.Height = 34;
            row.Cells["status"].Style.ForeColor = log.IsOnline ? Theme.P.Success : Theme.P.Danger;
            row.Cells["status"].Style.Font = Theme.Font(8.8f, FontStyle.Bold);
        }
        _statusLabel.ForeColor = Theme.P.Muted;
        _statusLabel.Text = history.Count == 0 ? "No history recorded yet." : $"{history.Count} snapshot(s) · latest {history[^1].Timestamp:HH:mm:ss}";
    }

    private static string CsvEscape(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@')
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private void ExportCsv()
    {
        if (_history.Count == 0)
        {
            MessageBox.Show(this, "There is no history to export yet.", "Remote Analytics", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dialog = new SaveFileDialog { Filter = "CSV file (*.csv)|*.csv", FileName = $"remote_logs_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Timestamp,Status,ConcurrentListeners,BitRateKbps,DataTransferMB,LatencyMs,SongTitle");
            foreach (var log in _history)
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
            _statusLabel.Text = $"Exported {_history.Count} row(s) to {dialog.FileName}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not export CSV: " + ex.Message, "Remote Analytics", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

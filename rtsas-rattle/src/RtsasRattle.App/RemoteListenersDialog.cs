using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteListenersDialog : Form
{
    private readonly RemoteApiClient _client;
    private readonly RemoteStreamItem _stream;
    private readonly DataGridView _grid;
    private readonly Label _statusLabel;
    private readonly CheckBox _autoRefreshCheck;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private bool _loading;

    public RemoteListenersDialog(RemoteApiClient client, RemoteStreamItem stream)
    {
        _client = client;
        _stream = stream;
        Text = $"Remote Listeners · {stream.Name}";
        MinimumSize = new Size(820, 520);
        Size = new Size(1000, 640);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        Theme.ApplyWindowChrome(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Theme.P.Background,
            Padding = new Padding(18, 12, 18, 14),
            Margin = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var heading = Ui.Label($"Connected listeners · {stream.Name}", 16f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(0, 4);
        root.Controls.Add(heading, 0, 0);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Theme.P.Background, Padding = new Padding(0, 0, 0, 6) };
        var refresh = Ui.SecondaryButton("Refresh", 80, 32);
        refresh.SurfaceColor = Theme.P.Background;
        refresh.Margin = new Padding(0, 0, 8, 0);
        refresh.Click += async (_, _) => await LoadAsync();
        _autoRefreshCheck = new CheckBox { Text = "Auto-refresh 5s", Checked = true, AutoSize = true, Margin = new Padding(4, 8, 10, 0) };
        Ui.StyleCheckBox(_autoRefreshCheck);
        _autoRefreshCheck.CheckedChanged += (_, _) => UpdateTimer();
        var copySelected = Ui.SecondaryButton("Copy selected IPs", 128, 32);
        copySelected.SurfaceColor = Theme.P.Background;
        copySelected.Margin = new Padding(0, 0, 8, 0);
        copySelected.Click += (_, _) => CopySelected();
        var copyAll = Ui.SecondaryButton("Copy all", 80, 32);
        copyAll.SurfaceColor = Theme.P.Background;
        copyAll.Margin = new Padding(0, 0, 8, 0);
        copyAll.Click += (_, _) => CopyAll();
        toolbar.Controls.AddRange(new Control[] { refresh, _autoRefreshCheck, copySelected, copyAll });
        root.Controls.Add(toolbar, 0, 1);

        _statusLabel = Ui.Muted("Loading listeners from the remote server...", 8.5f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 24;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Margin = new Padding(0, 0, 0, 6);
        root.Controls.Add(_statusLabel, 0, 2);

        var card = new RoundedPanel { Dock = DockStyle.Fill, FillColor = Theme.P.Card, BorderColor = Theme.P.Border, CornerRadius = 14, Padding = new Padding(8), Margin = new Padding(0) };
        _grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_grid);
        _grid.Columns.Add(Column("ID", "id", 60));
        _grid.Columns.Add(Column("IP address", "ip", 160));
        _grid.Columns.Add(Column("Location", "location", 130));
        _grid.Columns.Add(Column("Connected", "connected", 96));
        _grid.Columns.Add(Column("Bytes sent", "bytes", 100));
        _grid.Columns.Add(Column("Player / User-Agent", "agent", 320, fill: true));
        card.Controls.Add(_grid);
        root.Controls.Add(card, 0, 3);
        Controls.Add(root);

        _timer.Tick += async (_, _) =>
        {
            if (Visible && _autoRefreshCheck.Checked && !_loading)
                await LoadAsync();
        };
        Shown += async (_, _) =>
        {
            await LoadAsync();
            UpdateTimer();
        };
        FormClosing += (_, _) => _timer.Stop();
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void UpdateTimer()
    {
        _timer.Stop();
        if (Visible && _autoRefreshCheck.Checked)
            _timer.Start();
    }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            var (allowed, message, listeners) = await _client.GetListenersAsync(_stream.Id);
            if (!allowed)
            {
                _grid.Rows.Clear();
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = message;
                return;
            }
            if (!string.IsNullOrEmpty(message))
            {
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = "Error: " + message;
                return;
            }
            _grid.Rows.Clear();
            foreach (var listener in listeners)
            {
                var rowIndex = _grid.Rows.Add(listener.Id, listener.IpAddress, listener.Location,
                    listener.FormattedConnectedTime, Ui.FormatBytes(listener.BytesSent), listener.CleanUserAgent);
                var row = _grid.Rows[rowIndex];
                row.Tag = listener;
                row.Height = 36;
                row.Cells["ip"].Style.Font = Theme.Font(9.5f, FontStyle.Bold);
            }
            _statusLabel.ForeColor = listeners.Count > 0 ? Theme.P.Success : Theme.P.Muted;
            _statusLabel.Text = listeners.Count > 0
                ? $"Found {listeners.Count} connected listener(s) at {DateTime.Now:HH:mm:ss}."
                : "No connected listeners were returned. The source may be offline, or the remote server may require different admin credentials.";
        }
        catch (Exception ex)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Error: " + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private void CopySelected()
    {
        if (_grid.CurrentRow == null)
        {
            MessageBox.Show(this, "Select a listener row first.", "Remote Listeners", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var ip = _grid.CurrentRow.Cells["ip"].Value?.ToString();
        if (string.IsNullOrEmpty(ip)) return;
        try { Clipboard.SetText(ip); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {ip} to the clipboard.";
    }

    private void CopyAll()
    {
        if (_grid.Rows.Count == 0)
        {
            MessageBox.Show(this, "There are no listener rows to copy.", "Remote Listeners", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# Listeners for {_stream.Name} ({_stream.MountPath}) at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("# ID\tIP Address\tLocation\tConnected\tBytes Sent\tPlayer/User-Agent");
        foreach (DataGridViewRow row in _grid.Rows)
            sb.AppendLine($"{row.Cells["id"].Value}\t{row.Cells["ip"].Value}\t{row.Cells["location"].Value}\t{row.Cells["connected"].Value}\t{row.Cells["bytes"].Value}\t{row.Cells["agent"].Value}");
        try { Clipboard.SetText(sb.ToString()); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {_grid.Rows.Count} listener(s) to the clipboard.";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

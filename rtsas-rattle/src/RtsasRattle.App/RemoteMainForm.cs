using System.Diagnostics;
using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteMainForm : Form
{
    private readonly RemoteApiClient _client;
    private readonly RemoteUserSession _session;
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 5000 };
    private List<RemoteStreamItem> _streams = new();
    private DataGridView _grid = null!;
    private Label _statusLabel = null!;
    private CheckBox _autoRefreshCheck = null!;
    private bool _isUpdating;
    private bool _closing;

    public RemoteMainForm(RemoteApiClient client, RemoteUserSession session)
    {
        _client = client;
        _session = session;
        Text = "RTSAS Remote Console";
        MinimumSize = new Size(1000, 640);
        Size = new Size(1200, 760);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; } catch { }

        BuildUi();
        _pollTimer.Tick += async (_, _) =>
        {
            if (!Visible || !_autoRefreshCheck.Checked || _isUpdating) return;
            await RefreshDataAsync();
        };
        Load += async (_, _) =>
        {
            Theme.ApplyWindowChrome(this);
            await RefreshDataAsync();
            UpdateTimer();
        };
        FormClosing += (_, _) => { _closing = true; _pollTimer.Stop(); };
    }

    private void BuildUi()
    {
        SuspendLayout();
        Controls.Clear();
        var p = Theme.P;
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = p.Background,
            Padding = new Padding(20, 10, 20, 14),
            Margin = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = p.Background };
        var title = Ui.Label("Remote Console", 18f, p.Text, FontStyle.Bold);
        title.Location = new Point(0, 8);
        header.Controls.Add(title);
        var subtitle = Ui.Muted($"Connected to {_client.BaseUrl}  ·  {_session.Username} ({_session.Role})", 9f);
        subtitle.Location = new Point(0, 42);
        header.Controls.Add(subtitle);
        var headerButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = p.Background,
            Padding = new Padding(0, 14, 0, 0),
            Margin = new Padding(0)
        };
        var themeButton = Ui.SecondaryButton(Theme.IsDark ? "Light theme" : "Dark theme", 100, 34);
        themeButton.SurfaceColor = p.Background;
        themeButton.Margin = new Padding(0, 0, 6, 0);
        themeButton.Click += (_, _) =>
        {
            Theme.SetDark(!Theme.IsDark);
            BuildUi();
            UpdateTimer();
            PopulateGrid();
            _statusLabel.Text = "Theme changed.";
        };
        var close = Ui.SecondaryButton("Close", 76, 34);
        close.SurfaceColor = p.Background;
        close.Click += (_, _) => Close();
        headerButtons.Controls.Add(themeButton);
        headerButtons.Controls.Add(close);
        header.Controls.Add(headerButtons);
        root.Controls.Add(header, 0, 0);

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            BackColor = p.Background,
            Padding = new Padding(0, 0, 0, 6),
            Margin = new Padding(0)
        };
        RoundedButton Tool(string text, ButtonKind kind = ButtonKind.Secondary)
        {
            var b = new RoundedButton(text, kind)
            {
                Width = Math.Max(72, TextRenderer.MeasureText(text, Theme.Font(8.8f, FontStyle.Bold)).Width + 26),
                Height = 34,
                SurfaceColor = p.Background,
                Margin = new Padding(0, 0, 6, 6),
                Font = Theme.Font(8.8f, FontStyle.Bold)
            };
            return b;
        }
        var refresh = Tool("Refresh");
        refresh.Enabled = _session.Permissions.CanRefreshStreams;
        refresh.Click += async (_, _) => await TriggerRefreshAsync();
        _autoRefreshCheck = new CheckBox { Text = "Auto-refresh 5s", Checked = true, AutoSize = true, Margin = new Padding(4, 9, 10, 0) };
        Ui.StyleCheckBox(_autoRefreshCheck);
        _autoRefreshCheck.CheckedChanged += (_, _) => UpdateTimer();
        var analytics = Tool("Analytics");
        analytics.Enabled = _session.Permissions.CanViewLogs;
        analytics.Click += (_, _) => OpenAnalytics();
        var listeners = Tool("Listeners");
        listeners.Enabled = _session.Permissions.CanViewListenerIps;
        listeners.Click += (_, _) => OpenListeners();
        var add = Tool("Add channel", ButtonKind.Primary);
        add.Visible = _session.Permissions.CanManageChannels;
        add.Click += async (_, _) => await AddChannelAsync();
        var delete = Tool("Delete channel", ButtonKind.Danger);
        delete.Visible = _session.Permissions.CanManageChannels;
        delete.Click += async (_, _) => await DeleteChannelAsync();
        var copyUrl = Tool("Copy stream URL");
        copyUrl.Click += (_, _) => CopyStreamUrl();
        var openStream = Tool("Open stream");
        openStream.Click += (_, _) => OpenStream();
        var audit = Tool("Audit");
        audit.Visible = _session.Permissions.CanViewAuditLogs;
        audit.Click += (_, _) =>
        {
            using var dlg = new RemoteAuditDialog(_client);
            dlg.ShowDialog(this);
        };
        toolbar.Controls.AddRange(new Control[] { refresh, _autoRefreshCheck, analytics, listeners, add, delete, copyUrl, openStream, audit });
        root.Controls.Add(toolbar, 0, 1);

        _statusLabel = Ui.Muted("Connecting to the remote API...", 8.5f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 22;
        _statusLabel.Margin = new Padding(0, 0, 0, 6);
        _statusLabel.Dock = DockStyle.Fill;
        root.Controls.Add(_statusLabel, 0, 2);

        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            FillColor = p.Card,
            BorderColor = p.Border,
            CornerRadius = 14,
            Padding = new Padding(8),
            Margin = new Padding(0)
        };
        _grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_grid);
        _grid.Columns.Add(Column("Status", "status", 78));
        _grid.Columns.Add(Column("Channel", "name", 140));
        _grid.Columns.Add(Column("Mount", "mount", 120));
        _grid.Columns.Add(Column("Host", "host", 130));
        _grid.Columns.Add(Column("Listeners", "listeners", 74));
        _grid.Columns.Add(Column("Peak", "peak", 60));
        _grid.Columns.Add(Column("Format", "format", 86));
        _grid.Columns.Add(Column("Bitrate", "bitrate", 74));
        _grid.Columns.Add(Column("Title", "title", 220, fill: true));
        _grid.Columns.Add(Column("Latency", "latency", 70));
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                if (_session.Permissions.CanViewLogs) OpenAnalytics();
                else if (_session.Permissions.CanViewListenerIps) OpenListeners();
            }
        };
        card.Controls.Add(_grid);
        root.Controls.Add(card, 0, 3);
        Controls.Add(root);
        ResumeLayout(true);
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private RemoteStreamItem? SelectedStream => _grid.CurrentRow?.Tag as RemoteStreamItem;

    private void UpdateTimer()
    {
        _pollTimer.Stop();
        if (!_closing && Visible && _autoRefreshCheck.Checked)
            _pollTimer.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateTimer();
    }

    private async Task RefreshDataAsync()
    {
        if (_isUpdating || _closing) return;
        _isUpdating = true;
        try
        {
            var (success, error, streams) = await _client.GetStreamsAsync();
            if (success)
            {
                _streams = streams;
                PopulateGrid();
                _statusLabel.ForeColor = Theme.P.Muted;
                _statusLabel.Text = $"Last updated {DateTime.Now:HH:mm:ss}  ·  {streams.Count} channel(s)  ·  {streams.Sum(s => s.ConcurrentListeners):N0} listeners";
            }
            else
            {
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = "Refresh failed: " + error;
            }
        }
        catch (Exception ex)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Refresh error: " + ex.Message;
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void PopulateGrid()
    {
        if (_grid == null || _grid.IsDisposed) return;
        var selectedId = SelectedStream?.Id;
        _grid.Rows.Clear();
        foreach (var stream in _streams)
        {
            var rowIndex = _grid.Rows.Add(stream.IsOnline ? "ONLINE" : "OFFLINE", stream.Name, stream.MountPath,
                $"{stream.Host}:{stream.Port}", stream.ConcurrentListeners.ToString("N0"), stream.PeakListeners.ToString("N0"),
                stream.AudioFormat, stream.BitRateKbps > 0 ? $"{stream.BitRateKbps} kbps" : "-",
                stream.StreamTitle, stream.LatencyMs > 0 ? $"{stream.LatencyMs} ms" : "-");
            var row = _grid.Rows[rowIndex];
            row.Tag = stream;
            row.Height = 38;
            row.Cells["status"].Style.Font = Theme.Font(8.8f, FontStyle.Bold);
            row.Cells["status"].Style.ForeColor = stream.IsOnline ? Theme.P.Success : Theme.P.Danger;
            row.Cells["listeners"].Style.Font = Theme.Font(9.5f, FontStyle.Bold);
            row.Cells["mount"].Style.ForeColor = Theme.P.Info;
        }
        DataGridViewRow? select = null;
        if (selectedId.HasValue)
            select = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is RemoteStreamItem s && s.Id == selectedId.Value);
        if (select == null && _grid.Rows.Count > 0)
            select = _grid.Rows[0];
        if (select != null)
        {
            select.Selected = true;
            _grid.CurrentCell = select.Cells["name"];
        }
    }

    private async Task TriggerRefreshAsync()
    {
        if (!_session.Permissions.CanRefreshStreams) return;
        var (success, error) = await _client.TriggerRefreshAsync();
        if (!success)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Refresh trigger failed: " + error;
            return;
        }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = "Remote server refresh triggered. Waiting for updated status...";
        await Task.Delay(350);
        await RefreshDataAsync();
    }

    private void OpenAnalytics()
    {
        if (!_session.Permissions.CanViewLogs)
        {
            MessageBox.Show(this, "Your role does not allow viewing 24-hour logs.", "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (SelectedStream is not { } stream)
        {
            MessageBox.Show(this, "Select a channel first.", "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dialog = new RemoteAnalyticsDialog(_client, stream);
        dialog.ShowDialog(this);
    }

    private void OpenListeners()
    {
        if (!_session.Permissions.CanViewListenerIps)
        {
            MessageBox.Show(this, "Your role does not allow viewing listener IP addresses.", "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (SelectedStream is not { } stream)
        {
            MessageBox.Show(this, "Select a channel first.", "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dialog = new RemoteListenersDialog(_client, stream);
        dialog.ShowDialog(this);
    }

    private async Task AddChannelAsync()
    {
        if (!_session.Permissions.CanManageChannels) return;
        using var dialog = new RemoteAddChannelDialog();
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var (success, error) = await _client.AddChannelAsync(dialog.ChannelName, dialog.MountPath, dialog.Host, dialog.Port, dialog.ServerType);
        if (!success)
        {
            MessageBox.Show(this, "Could not add channel: " + error, "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Channel '{dialog.ChannelName}' added.";
        await Task.Delay(200);
        await RefreshDataAsync();
    }

    private async Task DeleteChannelAsync()
    {
        if (!_session.Permissions.CanManageChannels) return;
        if (SelectedStream is not { } stream)
        {
            MessageBox.Show(this, "Select a channel first.", "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, $"Delete channel '{stream.Name}' ({stream.MountPath}) on the remote server?", "Confirm delete", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        var (success, error) = await _client.DeleteChannelAsync(stream.Id);
        if (!success)
        {
            MessageBox.Show(this, "Could not delete channel: " + error, "Remote Console", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Channel '{stream.Name}' deleted.";
        await Task.Delay(200);
        await RefreshDataAsync();
    }

    private string StreamUrl(RemoteStreamItem stream) =>
        $"http://{stream.Host}:{stream.Port}{(stream.MountPath.StartsWith('/') ? stream.MountPath : "/" + stream.MountPath)}";

    private void CopyStreamUrl()
    {
        if (SelectedStream is not { } stream) return;
        try { Clipboard.SetText(StreamUrl(stream)); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = "Copied stream URL: " + StreamUrl(stream);
    }

    private void OpenStream()
    {
        if (SelectedStream is not { } stream) return;
        try { Process.Start(new ProcessStartInfo { FileName = StreamUrl(stream), UseShellExecute = true }); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _pollTimer.Stop(); _pollTimer.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

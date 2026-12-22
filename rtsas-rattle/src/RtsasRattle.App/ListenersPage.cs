using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class ListenersPage : AppPage
{
    private sealed record ChannelItem(Guid Id, string Name, string MountPath, string Host, int Port)
    {
        public override string ToString() => $"{Name} ({MountPath})";
    }

    private readonly ThemedComboBox _channelBox;
    private readonly CheckBox _autoRefreshCheck;
    private readonly DataGridView _grid;
    private readonly Label _statusLabel;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private readonly List<ChannelItem> _items = new();
    private CancellationTokenSource? _cts;
    private bool _loading;
    private bool _reloadingChannels;
    private int _loadVersion;

    public ListenersPage(AppServices services) : base(services)
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.P.Background,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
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
        _channelBox = new ThemedComboBox { Width = 300, Margin = new Padding(0, 0, 10, 6) };
        _channelBox.SelectedIndexChanged += async (_, _) =>
        {
            if (_reloadingChannels) return;
            if (_channelBox.SelectedItem is ChannelItem item)
                Services.SelectedChannelId = item.Id;
            await LoadAsync();
        };
        _autoRefreshCheck = new CheckBox { Text = "Auto-refresh every 5s", Checked = true, Margin = new Padding(0, 8, 10, 6) };
        Ui.StyleCheckBox(_autoRefreshCheck);
        _autoRefreshCheck.CheckedChanged += (_, _) => UpdateTimer();
        var refresh = ToolButton(Ui.SecondaryButton("Refresh", 80, 34));
        refresh.Click += async (_, _) => await LoadAsync();
        var copySelected = ToolButton(Ui.SecondaryButton("Copy selected IPs", 128, 34));
        copySelected.Click += (_, _) => CopySelected();
        var copyAll = ToolButton(Ui.SecondaryButton("Copy all", 80, 34));
        copyAll.Click += (_, _) => CopyAll();
        var export = ToolButton(Ui.SecondaryButton("Export CSV", 96, 34));
        export.Click += (_, _) => ExportCsv();
        var kick = ToolButton(Ui.DangerButton("Disconnect selected", 148, 34));
        kick.Click += async (_, _) => await KickSelectedAsync();

        toolbar.Controls.AddRange(new Control[] { channelLabel, _channelBox, _autoRefreshCheck, refresh, copySelected, copyAll, export, kick });
        root.Controls.Add(toolbar, 0, 0);

        _statusLabel = Ui.Muted("Select a channel to inspect its connected listeners.", 9f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 24;
        _statusLabel.Margin = new Padding(0, 0, 0, 6);
        _statusLabel.Dock = DockStyle.Fill;
        root.Controls.Add(_statusLabel, 0, 1);

        var card = new RoundedPanel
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
        _grid.Columns.Add(Column("ID", "id", 60));
        _grid.Columns.Add(Column("IP address", "ip", 160));
        _grid.Columns.Add(Column("Location", "location", 120));
        _grid.Columns.Add(Column("Connected", "connected", 96));
        _grid.Columns.Add(Column("Bytes sent", "bytes", 100));
        _grid.Columns.Add(Column("Player / User-Agent", "agent", 320, fill: true));
        card.Controls.Add(_grid);
        root.Controls.Add(card, 0, 2);
        Controls.Add(root);

        _timer.Tick += async (_, _) =>
        {
            if (!Visible || !_autoRefreshCheck.Checked) return;
            await LoadAsync();
        };
        Services.RuntimeStateChanged += OnRuntimeChanged;
        VisibleChanged += (_, _) => UpdateTimer();
    }

    private static RoundedButton ToolButton(RoundedButton button)
    {
        button.SurfaceColor = Theme.P.Background;
        button.Height = 34;
        button.Margin = new Padding(0, 0, 6, 6);
        button.Font = Theme.Font(8.8f, FontStyle.Bold);
        return button;
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void OnRuntimeChanged() => SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.RuntimeStateChanged -= OnRuntimeChanged;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateTimer();
    }

    private void UpdateTimer()
    {
        _timer.Stop();
        if (Visible && _autoRefreshCheck.Checked)
            _timer.Start();
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        var channels = Services.GetChannelsSnapshot();
        var selectedId = (_channelBox.SelectedItem as ChannelItem)?.Id ?? Services.SelectedChannelId;
        _reloadingChannels = true;
        _items.Clear();
        _channelBox.Items.Clear();
        foreach (var channel in channels)
        {
            var item = new ChannelItem(channel.Id, channel.Name, channel.MountPath, channel.Host, channel.Port);
            _items.Add(item);
            _channelBox.Items.Add(item);
        }
        if (_items.Count > 0)
        {
            var index = 0;
            if (selectedId.HasValue)
            {
                var found = _items.FindIndex(i => i.Id == selectedId.Value);
                if (found >= 0) index = found;
            }
            _channelBox.SelectedIndex = index;
            Services.SelectedChannelId = _items[index].Id;
        }
        _reloadingChannels = false;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading || IsDisposed)
            return;
        if (_channelBox.SelectedItem is not ChannelItem item)
        {
            _grid.Rows.Clear();
            _statusLabel.Text = "No channels configured. Add a channel first.";
            return;
        }

        StreamChannel? channel;
        string defaultPassword;
        lock (Services.SyncRoot)
        {
            channel = Services.Settings.Channels.FirstOrDefault(c => c.Id == item.Id)?.Clone(false);
            defaultPassword = Services.Settings.DefaultPassword;
        }
        if (channel == null)
            return;

        _loading = true;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var version = ++_loadVersion;
        _statusLabel.ForeColor = Theme.P.Warning;
        _statusLabel.Text = "Fetching connected client sessions...";
        try
        {
            var listeners = await Services.Monitor.GetListenersAsync(channel, defaultPassword, TimeSpan.FromSeconds(5), _cts.Token);
            if (IsDisposed || version != _loadVersion)
                return;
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
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                _statusLabel.ForeColor = Theme.P.Danger;
                _statusLabel.Text = "Error: " + ex.Message;
            }
        }
        finally
        {
            if (version == _loadVersion)
                _loading = false;
        }
    }

    private string CsvEscape(string? value)
    {
        var text = value ?? string.Empty;
        try { return Services.Rattle.CsvField(text); }
        catch { return RattleReference.CsvField(text); }
    }

    private void CopySelected()
    {
        if (_grid.CurrentRow == null)
        {
            Info(FindForm(), "Select a listener row first.");
            return;
        }
        var ip = _grid.CurrentRow.Cells["ip"].Value?.ToString();
        if (string.IsNullOrEmpty(ip))
            return;
        try { Clipboard.SetText(ip); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {ip} to the clipboard.";
    }

    private void CopyAll()
    {
        if (_grid.Rows.Count == 0)
        {
            Info(FindForm(), "There are no listener rows to copy.");
            return;
        }
        var sb = new System.Text.StringBuilder();
        var item = _channelBox.SelectedItem as ChannelItem;
        sb.AppendLine($"# Listeners for {item?.Name} ({item?.MountPath}) at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("# ID\tIP Address\tLocation\tConnected\tBytes Sent\tPlayer/User-Agent");
        foreach (DataGridViewRow row in _grid.Rows)
        {
            sb.AppendLine($"{row.Cells["id"].Value}\t{row.Cells["ip"].Value}\t{row.Cells["location"].Value}\t{row.Cells["connected"].Value}\t{row.Cells["bytes"].Value}\t{row.Cells["agent"].Value}");
        }
        try { Clipboard.SetText(sb.ToString()); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {_grid.Rows.Count} listener(s) to the clipboard.";
    }

    private void ExportCsv()
    {
        if (_grid.Rows.Count == 0)
        {
            Info(FindForm(), "There are no listener rows to export.");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"listeners_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("ID,IP Address,Location,Connected,BytesSent,Player/User-Agent");
            foreach (DataGridViewRow row in _grid.Rows)
            {
                sb.Append(CsvEscape(row.Cells["id"].Value?.ToString())).Append(',');
                sb.Append(CsvEscape(row.Cells["ip"].Value?.ToString())).Append(',');
                sb.Append(CsvEscape(row.Cells["location"].Value?.ToString())).Append(',');
                sb.Append(CsvEscape(row.Cells["connected"].Value?.ToString())).Append(',');
                sb.Append(CsvEscape(row.Cells["bytes"].Value?.ToString())).Append(',');
                sb.AppendLine(CsvEscape(row.Cells["agent"].Value?.ToString()));
            }
            File.WriteAllText(dialog.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
            Info(FindForm(), $"Exported {_grid.Rows.Count} listener row(s) to:\n{dialog.FileName}", "Export complete");
        }
        catch (Exception ex)
        {
            Error(FindForm(), "Could not export the listener list: " + ex.Message);
        }
    }

    private async Task KickSelectedAsync()
    {
        if (_channelBox.SelectedItem is not ChannelItem item)
            return;
        if (_grid.CurrentRow?.Tag is not ListenerInfo listener)
        {
            Info(FindForm(), "Select a listener row to disconnect.");
            return;
        }
        var local = (item.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                     item.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                     item.Host.Equals("::1", StringComparison.OrdinalIgnoreCase)) &&
                    Services.Streaming.IsRunning && item.Port == Services.Streaming.Port;
        if (!local)
        {
            Info(FindForm(), "Disconnecting a listener is available for channels served by this RTSAS Rattle instance. Remote Icecast/SHOUTcast servers require their own admin console.");
            return;
        }
        var mount = Services.Streaming.GetMount(item.MountPath);
        if (mount == null || !mount.KickClient(listener.Id))
        {
            Info(FindForm(), "That listener may already be disconnected.");
        }
        else
        {
            _statusLabel.ForeColor = Theme.P.Success;
            _statusLabel.Text = $"Disconnected listener {listener.Id} ({listener.IpAddress}).";
        }
        await Task.Delay(100);
        await LoadAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
            try { _cts?.Cancel(); _cts?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

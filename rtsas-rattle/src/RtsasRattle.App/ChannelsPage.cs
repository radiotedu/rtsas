using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class ChannelsPage : AppPage
{
    private readonly DataGridView _grid;
    private readonly TextBox _searchBox;
    private readonly RoundedButton _toggleButton;
    private bool _suppressSelection;

    public ChannelsPage(AppServices services) : base(services)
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
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            BackColor = Theme.P.Background,
            Padding = new Padding(0, 0, 0, 10),
            Margin = new Padding(0)
        };
        var add = ToolButton(Ui.PrimaryButton("Add channel", 110, 34));
        add.Click += (_, _) => AddChannelInteractive(FindForm());
        var edit = ToolButton(Ui.SecondaryButton("Edit", 72, 34));
        edit.Click += (_, _) => EditSelected();
        var duplicate = ToolButton(Ui.SecondaryButton("Duplicate", 86, 34));
        duplicate.Click += (_, _) =>
        {
            if (SelectedId is { } id) ChannelActions.DuplicateChannel(FindForm(), Services, id);
        };
        var delete = ToolButton(Ui.DangerButton("Delete", 76, 34));
        delete.Click += (_, _) =>
        {
            if (SelectedId is { } id) ChannelActions.DeleteChannel(FindForm(), Services, id);
        };
        _toggleButton = ToolButton(Ui.SecondaryButton("Pause", 78, 34));
        _toggleButton.Click += (_, _) =>
        {
            if (SelectedId is { } id) ChannelActions.ToggleChannel(Services, id);
        };
        var importTiny = ToolButton(Ui.SecondaryButton("Import TinyIce", 118, 34));
        importTiny.Click += (_, _) => ChannelActions.ImportTinyIce(FindForm(), Services);
        var importLegacy = ToolButton(Ui.SecondaryButton("Import legacy RTSAS", 150, 34));
        importLegacy.Click += (_, _) => ChannelActions.ImportLegacyRtsas(FindForm(), Services);
        var refresh = ToolButton(Ui.GhostButton("Refresh", 78, 34));
        refresh.Click += async (_, _) =>
        {
            try { await Services.RefreshStreamsAsync(); }
            catch (Exception ex) { Services.Audit.Log(AuditCategory.System, "", "Refresh Error", ex.Message); }
            RefreshFromServices();
        };
        _searchBox = new TextBox
        {
            Width = 190,
            Height = 34,
            PlaceholderText = "Search channels...",
            Margin = new Padding(8, 0, 0, 0)
        };
        Ui.StyleTextBox(_searchBox);
        _searchBox.TextChanged += (_, _) => RefreshFromServices();

        toolbar.Controls.AddRange(new Control[] { add, edit, duplicate, delete, _toggleButton, importTiny, importLegacy, refresh, _searchBox });
        root.Controls.Add(toolbar, 0, 0);

        var gridCard = new RoundedPanel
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
        _grid.Columns.Add(Column("On", "active", 46));
        _grid.Columns.Add(Column("Channel", "name", 126));
        _grid.Columns.Add(Column("Mount", "mount", 108));
        _grid.Columns.Add(Column("Server", "server", 124));
        _grid.Columns.Add(Column("Type", "type", 76));
        _grid.Columns.Add(Column("Auth", "auth", 56));
        _grid.Columns.Add(Column("State", "status", 68));
        _grid.Columns.Add(Column("Live", "listeners", 58));
        _grid.Columns.Add(Column("Format", "format", 80));
        _grid.Columns.Add(Column("kbps", "bitrate", 62));
        _grid.Columns.Add(Column("Title / Details", "details", 180, fill: true));
        _grid.SelectionChanged += (_, _) =>
        {
            if (_suppressSelection) return;
            if (_grid.CurrentRow?.Tag is Guid id)
            {
                Services.SelectedChannelId = id;
                UpdateToggleButton(id);
            }
        };
        _grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0) EditSelected();
        };
        _grid.KeyDown += (_, e) =>
        {
            if (HandleShortcut(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };
        gridCard.Controls.Add(_grid);
        root.Controls.Add(gridCard, 0, 1);
        Controls.Add(root);

        Services.StatusesUpdated += OnStatuses;
        Services.RuntimeStateChanged += OnRuntime;
        Services.AuditAdded += OnAudit;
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

    private Guid? SelectedId => _grid.CurrentRow?.Tag is Guid id ? id : null;

    private void OnStatuses(Dictionary<Guid, StreamStatus> statuses) => SafeUi(() => { if (Visible) RefreshFromServices(); });
    private void OnRuntime() => SafeUi(() => { if (Visible) RefreshFromServices(); });
    private void OnAudit(AuditLogEntry entry) => SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.StatusesUpdated -= OnStatuses;
        Services.RuntimeStateChanged -= OnRuntime;
        Services.AuditAdded -= OnAudit;
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        var channels = Services.GetChannelsSnapshot();
        var statuses = Services.GetStatusSnapshot();
        var search = _searchBox.Text.Trim();
        if (search.Length > 0)
        {
            channels = channels.Where(c =>
                c.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                c.MountPath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                c.Host.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        _suppressSelection = true;
        var selected = SelectedId ?? Services.SelectedChannelId;
        _grid.Rows.Clear();
        foreach (var channel in channels)
        {
            var status = statuses.GetValueOrDefault(channel.Id);
            var rowIndex = _grid.Rows.Add(
                channel.Enabled ? "ACTIVE" : "PAUSED",
                channel.Name,
                channel.MountPath,
                $"{channel.Host}:{channel.Port}",
                channel.ServerType.ToString(),
                channel.UseDefaultPassword ? "Default" : "Custom",
                !channel.Enabled ? "Disabled" : status == null ? "Pending" : status.IsOnline ? "Online" : "Offline",
                status?.IsOnline == true ? status.ConcurrentListeners.ToString("N0") : "-",
                status?.AudioFormat ?? "-",
                status?.BitRateKbps > 0 ? $"{status.BitRateKbps} kbps" : "-",
                status?.IsOnline == true
                    ? (!string.IsNullOrWhiteSpace(status.StreamTitle) ? status.StreamTitle : status.ServerDescription)
                    : status?.StatusMessage ?? "Waiting for check");
            var row = _grid.Rows[rowIndex];
            row.Tag = channel.Id;
            row.Height = 38;
            var p = Theme.P;
            row.Cells["active"].Style.ForeColor = channel.Enabled ? p.Success : p.Muted;
            var statusCell = row.Cells["status"];
            statusCell.Style.ForeColor = !channel.Enabled ? p.Muted
                : status == null ? p.Warning
                : status.IsOnline ? p.Success : p.Danger;
            statusCell.Style.Font = Theme.Font(9f, FontStyle.Bold);
            row.Cells["listeners"].Style.Font = Theme.Font(9.5f, FontStyle.Bold);
            row.Cells["mount"].Style.ForeColor = p.Info;
            if (status?.IsOnline == true)
                row.Cells["details"].ToolTipText = status.StreamTitle;
        }
        _grid.ClearSelection();
        DataGridViewRow? selectRow = null;
        if (selected.HasValue)
            selectRow = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is Guid id && id == selected.Value);
        if (selectRow == null && _grid.Rows.Count > 0)
            selectRow = _grid.Rows[0];
        if (selectRow != null)
        {
            selectRow.Selected = true;
            _grid.CurrentCell = selectRow.Cells["name"];
        }
        _suppressSelection = false;
        UpdateToggleButton(SelectedId);
    }

    private void UpdateToggleButton(Guid? id)
    {
        StreamChannel? channel = null;
        if (id.HasValue)
        {
            lock (Services.SyncRoot)
                channel = Services.Settings.Channels.FirstOrDefault(c => c.Id == id.Value);
        }
        _toggleButton.Text = channel?.Enabled == false ? "Resume" : "Pause";
    }

    private void EditSelected()
    {
        if (SelectedId is { } id)
            ChannelActions.EditChannel(FindForm(), Services, id);
    }

    public void AddChannelInteractive(IWin32Window owner)
    {
        ChannelActions.AddChannel(owner, Services);
        RefreshFromServices();
    }

    public bool HandleShortcut(Keys keyData)
    {
        var key = keyData & Keys.KeyCode;
        var control = (keyData & Keys.Control) == Keys.Control;
        if (control && key == Keys.D)
        {
            if (SelectedId is { } id) ChannelActions.DuplicateChannel(FindForm(), Services, id);
            return true;
        }
        if (key == Keys.Delete)
        {
            if (SelectedId is { } id) ChannelActions.DeleteChannel(FindForm(), Services, id);
            return true;
        }
        if (key == Keys.Space)
        {
            if (SelectedId is { } id) ChannelActions.ToggleChannel(Services, id);
            return true;
        }
        if (key == Keys.Enter)
        {
            EditSelected();
            return true;
        }
        return false;
    }
}

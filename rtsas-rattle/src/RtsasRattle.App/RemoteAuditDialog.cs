using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class RemoteAuditDialog : Form
{
    private readonly RemoteApiClient _client;
    private readonly DataGridView _grid;
    private readonly Label _statusLabel;

    public RemoteAuditDialog(RemoteApiClient client)
    {
        _client = client;
        Text = "Remote Audit Log";
        MinimumSize = new Size(820, 520);
        Size = new Size(1040, 660);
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
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var heading = Ui.Label("Audit log", 16f, Theme.P.Text, FontStyle.Bold);
        heading.Location = new Point(0, 4);
        root.Controls.Add(heading, 0, 0);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = Theme.P.Background, Padding = new Padding(0, 0, 0, 6) };
        var refresh = Ui.SecondaryButton("Refresh", 80, 32);
        refresh.SurfaceColor = Theme.P.Background;
        refresh.Margin = new Padding(0, 0, 8, 0);
        refresh.Click += async (_, _) => await LoadAsync();
        var copy = Ui.SecondaryButton("Copy all", 84, 32);
        copy.SurfaceColor = Theme.P.Background;
        copy.Click += (_, _) => CopyAll();
        toolbar.Controls.AddRange(new Control[] { refresh, copy });
        root.Controls.Add(toolbar, 0, 1);

        _statusLabel = Ui.Muted("Loading audit events from the remote server...", 8.5f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 24;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Margin = new Padding(0, 0, 0, 6);
        root.Controls.Add(_statusLabel, 0, 2);

        var card = new RoundedPanel { Dock = DockStyle.Fill, FillColor = Theme.P.Card, BorderColor = Theme.P.Border, CornerRadius = 14, Padding = new Padding(8), Margin = new Padding(0) };
        _grid = new DataGridView { Dock = DockStyle.Fill, Margin = new Padding(0) };
        Ui.StyleGrid(_grid);
        _grid.Columns.Add(Column("Time", "time", 150));
        _grid.Columns.Add(Column("Type", "type", 86));
        _grid.Columns.Add(Column("Channel", "channel", 140));
        _grid.Columns.Add(Column("Action", "action", 170));
        _grid.Columns.Add(Column("Details", "details", 360, fill: true));
        card.Controls.Add(_grid);
        root.Controls.Add(card, 0, 3);
        Controls.Add(root);
        Shown += async (_, _) => await LoadAsync();
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private async Task LoadAsync()
    {
        _statusLabel.ForeColor = Theme.P.Warning;
        _statusLabel.Text = "Loading audit events from the remote server...";
        var (success, error, logs) = await _client.GetAuditAsync();
        if (!success)
        {
            _statusLabel.ForeColor = Theme.P.Danger;
            _statusLabel.Text = "Could not load audit log: " + error;
            return;
        }
        _grid.Rows.Clear();
        foreach (var log in logs.OrderByDescending(l => l.Timestamp))
        {
            var rowIndex = _grid.Rows.Add(log.FormattedTimestamp, log.CategoryDisplayName, log.ChannelName, log.Action, log.Details);
            var row = _grid.Rows[rowIndex];
            row.Height = 36;
            row.Cells["type"].Style.Font = Theme.Font(8.5f, FontStyle.Bold);
            row.Cells["type"].Style.ForeColor = log.Category switch
            {
                3 => Theme.P.Danger,
                0 => Theme.P.Info,
                1 => Theme.P.Accent,
                2 => Theme.P.Success,
                _ => Theme.P.Muted
            };
        }
        _statusLabel.ForeColor = Theme.P.Muted;
        _statusLabel.Text = $"{logs.Count} audit event(s) returned by the remote server.";
    }

    private void CopyAll()
    {
        if (_grid.Rows.Count == 0) return;
        var sb = new System.Text.StringBuilder();
        foreach (DataGridViewRow row in _grid.Rows)
            sb.AppendLine($"[{row.Cells["time"].Value}] [{row.Cells["type"].Value}] [{row.Cells["channel"].Value}] {row.Cells["action"].Value}: {row.Cells["details"].Value}");
        try { Clipboard.SetText(sb.ToString()); } catch { }
        _statusLabel.ForeColor = Theme.P.Success;
        _statusLabel.Text = $"Copied {_grid.Rows.Count} audit event(s) to the clipboard.";
    }
}

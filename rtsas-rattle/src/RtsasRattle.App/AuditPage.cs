using RtsasRattle.Models;
using RtsasRattle.Services;

namespace RtsasRattle;

public sealed class AuditPage : AppPage
{
    private readonly ThemedComboBox _filterBox;
    private readonly TextBox _searchBox;
    private readonly DataGridView _grid;
    private readonly Label _statusLabel;

    public AuditPage(AppServices services) : base(services)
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
        _filterBox = new ThemedComboBox { Width = 190, Margin = new Padding(0, 0, 10, 6) };
        _filterBox.Items.AddRange(new object[] { "All events", "Configuration changes", "Authentication", "Channel management", "Stream alerts", "System" });
        _filterBox.SelectedIndex = 0;
        _filterBox.SelectedIndexChanged += (_, _) => RefreshFromServices();
        _searchBox = new TextBox { Width = 220, PlaceholderText = "Search audit events...", Margin = new Padding(0, 0, 10, 6) };
        Ui.StyleTextBox(_searchBox);
        _searchBox.TextChanged += (_, _) => RefreshFromServices();
        var refresh = Ui.SecondaryButton("Refresh", 80, 34);
        refresh.SurfaceColor = Theme.P.Background;
        refresh.Margin = new Padding(0, 0, 6, 6);
        refresh.Click += (_, _) => RefreshFromServices();
        var copy = Ui.SecondaryButton("Copy filtered", 112, 34);
        copy.SurfaceColor = Theme.P.Background;
        copy.Margin = new Padding(0, 0, 6, 6);
        copy.Click += (_, _) => CopyFiltered();
        var export = Ui.SecondaryButton("Export CSV", 96, 34);
        export.SurfaceColor = Theme.P.Background;
        export.Margin = new Padding(0, 0, 6, 6);
        export.Click += (_, _) => ExportCsv();
        var clear = Ui.DangerButton("Clear logs", 92, 34);
        clear.Margin = new Padding(0, 0, 6, 6);
        clear.Click += (_, _) =>
        {
            if (!Confirm(FindForm(), "Clear the entire audit log history?\n\nThis cannot be undone.", "Clear audit logs"))
                return;
            Services.Audit.ClearLogs();
            RefreshFromServices();
        };
        toolbar.Controls.AddRange(new Control[] { _filterBox, _searchBox, refresh, copy, export, clear });
        root.Controls.Add(toolbar, 0, 0);

        _statusLabel = Ui.Muted("Loading audit events...", 8.5f);
        _statusLabel.AutoSize = false;
        _statusLabel.Height = 22;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.Margin = new Padding(0, 0, 0, 6);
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
        _grid.Columns.Add(Column("Time", "time", 150));
        _grid.Columns.Add(Column("Type", "type", 86));
        _grid.Columns.Add(Column("Channel", "channel", 140));
        _grid.Columns.Add(Column("Action", "action", 180));
        _grid.Columns.Add(Column("Details", "details", 420, fill: true));
        card.Controls.Add(_grid);
        root.Controls.Add(card, 0, 2);
        Controls.Add(root);

        Services.AuditAdded += OnAuditAdded;
    }

    private static DataGridViewTextBoxColumn Column(string header, string name, int width, bool fill = false) => new()
    {
        HeaderText = header,
        Name = name,
        Width = width,
        AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
        SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private void OnAuditAdded(AuditLogEntry entry) => SafeUi(() => { if (Visible) RefreshFromServices(); });

    protected override void Unsubscribe()
    {
        Services.AuditAdded -= OnAuditAdded;
    }

    private List<AuditLogEntry> GetFiltered()
    {
        var entries = Services.Audit.GetEntries();
        var filter = _filterBox.SelectedIndex;
        AuditCategory? category = filter switch
        {
            1 => AuditCategory.ConfigChange,
            2 => AuditCategory.AuthChange,
            3 => AuditCategory.ChannelManagement,
            4 => AuditCategory.StreamAlert,
            5 => AuditCategory.System,
            _ => null
        };
        var search = _searchBox.Text.Trim();
        return entries.Where(e =>
            (category == null || e.Category == category) &&
            (search.Length == 0 ||
             e.Action.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             e.Details.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             e.ChannelName.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public override void RefreshFromServices()
    {
        if (IsDisposed) return;
        var all = Services.Audit.GetEntries();
        var entries = GetFiltered();
        _grid.Rows.Clear();
        foreach (var entry in entries)
        {
            var rowIndex = _grid.Rows.Add(entry.FormattedTimestamp, entry.CategoryDisplayName, entry.ChannelName, entry.Action, entry.Details);
            var row = _grid.Rows[rowIndex];
            row.Height = 36;
            row.Cells["type"].Style.Font = Theme.Font(8.5f, FontStyle.Bold);
            row.Cells["type"].Style.ForeColor = entry.Category switch
            {
                AuditCategory.StreamAlert => Theme.P.Danger,
                AuditCategory.ConfigChange => Theme.P.Info,
                AuditCategory.AuthChange => Theme.P.Accent,
                AuditCategory.ChannelManagement => Theme.P.Success,
                _ => Theme.P.Muted
            };
        }
        _statusLabel.Text = $"{entries.Count} of {all.Count} audit event(s) shown.";
    }

    private void CopyFiltered()
    {
        var entries = GetFiltered();
        if (entries.Count == 0)
        {
            Info(FindForm(), "There are no audit events to copy.");
            return;
        }
        var text = string.Join(Environment.NewLine, entries.Select(e => e.ToString()));
        try { Clipboard.SetText(text); } catch { }
        _statusLabel.Text = $"Copied {entries.Count} audit event(s) to the clipboard.";
    }

    private string CsvEscape(string? value)
    {
        var text = value ?? string.Empty;
        try { return Services.Rattle.CsvField(text); }
        catch { return RattleReference.CsvField(text); }
    }

    private void ExportCsv()
    {
        var entries = GetFiltered();
        if (entries.Count == 0)
        {
            Info(FindForm(), "There are no audit events to export.");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv|All files (*.*)|*.*",
            FileName = $"rtsas_audit_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Timestamp,Category,Channel,Action,Details");
            foreach (var entry in entries)
            {
                sb.Append(CsvEscape(entry.FormattedTimestamp)).Append(',');
                sb.Append(CsvEscape(entry.CategoryDisplayName)).Append(',');
                sb.Append(CsvEscape(entry.ChannelName)).Append(',');
                sb.Append(CsvEscape(entry.Action)).Append(',');
                sb.AppendLine(CsvEscape(entry.Details));
            }
            File.WriteAllText(dialog.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
            Info(FindForm(), $"Exported {entries.Count} audit event(s) to:\n{dialog.FileName}", "Export complete");
        }
        catch (Exception ex)
        {
            Error(FindForm(), "Could not export the audit log: " + ex.Message);
        }
    }
}

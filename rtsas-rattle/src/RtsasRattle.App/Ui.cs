using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace RtsasRattle;

public static class Ui
{
    public static Label Label(string text, float size = 9.5f, Color? color = null, FontStyle style = FontStyle.Regular)
    {
        return new Label
        {
            Text = text,
            AutoSize = true,
            BackColor = Color.Transparent,
            ForeColor = color ?? Theme.P.Text,
            Font = Theme.Font(size, style),
            Margin = new Padding(0),
            UseMnemonic = false
        };
    }

    public static Label Muted(string text, float size = 9f, FontStyle style = FontStyle.Regular) =>
        Label(text, size, Theme.P.Muted, style);

    public static Label PageTitle(string text) => Label(text, 22f, Theme.P.Text, FontStyle.Bold);

    public static Label SectionTitle(string text) => Label(text, 12f, Theme.P.Text, FontStyle.Bold);

    public static Label FieldLabel(string text) => Label(text, 8.5f, Theme.P.Muted, FontStyle.Bold);

    public static RoundedButton PrimaryButton(string text, int width = 0, int height = 36) =>
        new(text, ButtonKind.Primary) { Width = width > 0 ? width : 120, Height = height };

    public static RoundedButton SecondaryButton(string text, int width = 0, int height = 36) =>
        new(text, ButtonKind.Secondary) { Width = width > 0 ? width : 120, Height = height };

    public static RoundedButton GhostButton(string text, int width = 0, int height = 34) =>
        new(text, ButtonKind.Ghost) { Width = width > 0 ? width : 100, Height = height };

    public static RoundedButton DangerButton(string text, int width = 0, int height = 36) =>
        new(text, ButtonKind.Danger) { Width = width > 0 ? width : 120, Height = height };

    public static RoundedPanel Card(Control? child = null, Padding? padding = null)
    {
        var panel = new RoundedPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.P.Background,
            FillColor = Theme.P.Card,
            BorderColor = Theme.P.Border,
            Padding = padding ?? new Padding(16),
            Margin = new Padding(0)
        };
        if (child != null)
            panel.Controls.Add(child);
        return panel;
    }

    public static void StyleTextBox(TextBox box)
    {
        box.BackColor = Theme.P.Input;
        box.ForeColor = Theme.P.Text;
        box.BorderStyle = BorderStyle.FixedSingle;
        box.Font = Theme.Font(9.5f);
        box.Margin = new Padding(0);
    }

    public static void StyleCheckBox(CheckBox box)
    {
        box.BackColor = Color.Transparent;
        box.ForeColor = Theme.P.Text;
        box.Font = Theme.Font(9.5f);
        box.FlatStyle = FlatStyle.Flat;
        box.FlatAppearance.BorderSize = 0;
        box.AutoSize = true;
        box.UseVisualStyleBackColor = false;
    }

    public static void DoubleBuffer(DataGridView grid)
    {
        try
        {
            typeof(DataGridView).InvokeMember("DoubleBuffered",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.SetProperty,
                null, grid, new object[] { true });
        }
        catch { }
    }

    public static void StyleGrid(DataGridView grid)
    {
        var p = Theme.P;
        grid.BackgroundColor = p.Card;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = p.Border;
        grid.EnableHeadersVisualStyles = false;
        grid.RowHeadersVisible = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.AutoGenerateColumns = false;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = p.Surface,
            ForeColor = p.Muted,
            Font = Theme.Font(8.5f, FontStyle.Bold),
            SelectionBackColor = p.Surface,
            SelectionForeColor = p.Muted,
            Padding = new Padding(8, 0, 8, 0),
            Alignment = DataGridViewContentAlignment.MiddleLeft
        };
        grid.ColumnHeadersHeight = 38;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = p.Card,
            ForeColor = p.Text,
            Font = Theme.Font(9.5f),
            SelectionBackColor = p.GridSelect,
            SelectionForeColor = p.Text,
            Padding = new Padding(8, 0, 8, 0),
            Alignment = DataGridViewContentAlignment.MiddleLeft
        };
        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = p.GridAlt,
            ForeColor = p.Text,
            Font = Theme.Font(9.5f),
            SelectionBackColor = p.GridSelect,
            SelectionForeColor = p.Text,
            Padding = new Padding(8, 0, 8, 0)
        };
        grid.RowTemplate.Height = 38;
        grid.RowTemplate.MinimumHeight = 38;
        grid.CellMouseDoubleClick += (_, _) => { };
        grid.ShowCellToolTips = true;
        DoubleBuffer(grid);
    }

    public static DataGridViewTextBoxColumn TextColumn(string header, string property, int width = 100, bool fill = false)
    {
        return new DataGridViewTextBoxColumn
        {
            HeaderText = header,
            DataPropertyName = property,
            Name = property,
            Width = width,
            AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None,
            SortMode = DataGridViewColumnSortMode.NotSortable
        };
    }

    public static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return text.Length <= max ? text : text[..Math.Max(0, max - 1)] + "…";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    public static Color StatusColor(bool online) => online ? Theme.P.Success : Theme.P.Danger;
}

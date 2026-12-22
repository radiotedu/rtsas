using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace RtsasRattle;

internal static class Drawing
{
    public static GraphicsPath RoundRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0)
            return path;
        var d = Math.Min(Math.Max(1f, radius * 2f), Math.Min(rect.Width, rect.Height));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

public enum ButtonKind
{
    Primary,
    Secondary,
    Ghost,
    Danger
}

public sealed class RoundedButton : Button
{
    private bool _hover;
    private bool _pressed;

    public ButtonKind Kind { get; set; }
    public int CornerRadius { get; set; } = 8;
    public Color SurfaceColor { get; set; } = Theme.P.Card;

    public RoundedButton(string text, ButtonKind kind)
    {
        Text = text;
        Kind = kind;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        Font = Theme.Font(9.5f, FontStyle.Bold);
        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = SurfaceColor;
        ForeColor = Theme.P.Text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var width = Width > 0 ? Width : TextRenderer.MeasureText(Text, Font).Width + 24;
        var height = Height > 0 ? Height : 34;
        return new Size(width, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var p = Theme.P;
        e.Graphics.Clear(SurfaceColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        Color fill, border, text;
        switch (Kind)
        {
            case ButtonKind.Primary:
                fill = _pressed ? Theme.Alpha(p.Accent, 200) : (_hover ? p.AccentHover : p.Accent);
                border = fill;
                text = p.OnAccent;
                break;
            case ButtonKind.Danger:
                fill = _pressed ? Theme.Alpha(p.Danger, 70) : (_hover ? Theme.Alpha(p.Danger, 55) : Theme.Alpha(p.Danger, 28));
                border = Theme.Alpha(p.Danger, 130);
                text = p.Danger;
                break;
            case ButtonKind.Ghost:
                fill = _pressed ? Theme.Alpha(p.Accent, 55) : (_hover ? Theme.Alpha(p.Accent, 30) : SurfaceColor);
                border = _hover ? Theme.Alpha(p.Accent, 120) : SurfaceColor;
                text = _hover ? p.Text : p.Muted;
                break;
            default:
                fill = _pressed ? p.Border : (_hover ? p.CardHover : p.Surface);
                border = _hover ? p.BorderStrong : p.Border;
                text = p.Text;
                break;
        }
        if (!Enabled)
        {
            fill = Theme.Alpha(p.Border, 80);
            border = p.Border;
            text = p.Muted;
        }
        using (var path = Drawing.RoundRect(rect, CornerRadius))
        using (var brush = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        {
            e.Graphics.FillPath(brush, path);
            if (border != fill) e.Graphics.DrawPath(pen, path);
        }
        if (Focused && Enabled)
        {
            using var focusPen = new Pen(Theme.Alpha(p.Accent, 180), 1f) { DashStyle = DashStyle.Dot };
            using var focusPath = Drawing.RoundRect(new RectangleF(2.5f, 2.5f, Width - 6f, Height - 6f), Math.Max(2, CornerRadius - 2));
            e.Graphics.DrawPath(focusPen, focusPath);
        }
        var textRect = new Rectangle(4, 0, Width - 8, Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, textRect, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

public class RoundedPanel : Panel
{
    private Color _fillColor = Theme.P.Card;
    private Color _borderColor = Theme.P.Border;
    private int _cornerRadius = 12;
    private int _borderWidth = 1;

    public Color FillColor
    {
        get => _fillColor;
        set { _fillColor = value; BackColor = value; Invalidate(); }
    }

    public Color BorderColor
    {
        get => _borderColor;
        set { _borderColor = value; Invalidate(); }
    }

    public int CornerRadius
    {
        get => _cornerRadius;
        set { _cornerRadius = value; Invalidate(); }
    }

    public int BorderWidth
    {
        get => _borderWidth;
        set { _borderWidth = value; Invalidate(); }
    }

    public RoundedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = _fillColor;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Width <= 0 || Height <= 0)
            return;
        var outer = Parent?.BackColor ?? Theme.P.Background;
        e.Graphics.Clear(outer);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Drawing.RoundRect(new RectangleF(0, 0, Width, Height), CornerRadius);
        using var brush = new SolidBrush(FillColor);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (BorderWidth <= 0 || Width <= 1 || Height <= 1) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(BorderWidth / 2f, BorderWidth / 2f, Width - BorderWidth, Height - BorderWidth);
        using var path = Drawing.RoundRect(rect, CornerRadius);
        using var pen = new Pen(BorderColor, BorderWidth);
        e.Graphics.DrawPath(pen, path);
    }
}

public sealed class StatusPill : Control
{
    private string _statusText = "OFFLINE";
    private Color _statusColor = Theme.P.Muted;

    public Color SurfaceColor { get; set; } = Theme.P.Card;
    public int CornerRadius { get; set; } = 12;

    public StatusPill()
    {
        Font = Theme.Font(8.5f, FontStyle.Bold);
        Height = 26;
        Width = 80;
        TabStop = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    public void SetStatus(string text, Color color)
    {
        _statusText = text;
        _statusColor = color;
        var measured = TextRenderer.MeasureText(text, Font);
        Width = Math.Max(58, measured.Width + 32);
        Invalidate();
    }

    public void SetSurface(Color surface)
    {
        SurfaceColor = surface;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(SurfaceColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = Drawing.RoundRect(rect, CornerRadius))
        using (var brush = new SolidBrush(Theme.Alpha(_statusColor, 34)))
        using (var pen = new Pen(Theme.Alpha(_statusColor, 90), 1f))
        {
            e.Graphics.FillPath(brush, path);
            e.Graphics.DrawPath(pen, path);
        }
        using (var dot = new SolidBrush(_statusColor))
            e.Graphics.FillEllipse(dot, 10, Height / 2f - 3.5f, 7, 7);
        var textRect = new Rectangle(22, 0, Width - 26, Height);
        TextRenderer.DrawText(e.Graphics, _statusText, Font, textRect, _statusColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

public enum NavIcon
{
    Overview,
    Channels,
    Listeners,
    Analytics,
    Remote,
    Audit,
    Settings,
    About,
    Console
}

public sealed class NavButton : Button
{
    private bool _hover;
    private bool _selected;

    public NavIcon IconKind { get; set; }
    public bool Selected
    {
        get => _selected;
        set { _selected = value; Invalidate(); }
    }

    public NavButton(string text, NavIcon icon)
    {
        Text = text;
        IconKind = icon;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        TextAlign = ContentAlignment.MiddleLeft;
        UseVisualStyleBackColor = false;
        Font = Theme.Font(10f, FontStyle.Regular);
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var p = Theme.P;
        e.Graphics.Clear(p.Sidebar);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (_selected || _hover)
        {
            var rect = new RectangleF(10, 4, Width - 20, Height - 8);
            using var path = Drawing.RoundRect(rect, 9);
            using var brush = new SolidBrush(_selected ? p.SidebarSelected : p.SidebarHover);
            e.Graphics.FillPath(brush, path);
        }
        if (_selected)
        {
            using var brush = new SolidBrush(p.Accent);
            e.Graphics.FillRoundedRectangle(brush, new RectangleF(0, 10, 3, Height - 20), 1.5f);
        }
        var color = _selected ? p.Text : p.Muted;
        using (var pen = new Pen(_selected ? p.Accent : p.Muted, 1.7f)
               {
                   StartCap = LineCap.Round,
                   EndCap = LineCap.Round,
                   LineJoin = LineJoin.Round
               })
        {
            DrawIcon(e.Graphics, pen, new RectangleF(26, Height / 2f - 8, 16, 16), IconKind);
        }
        var textRect = new Rectangle(56, 0, Width - 66, Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, textRect, color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static void DrawIcon(Graphics g, Pen pen, RectangleF r, NavIcon icon)
    {
        var cx = r.X + r.Width / 2f;
        var cy = r.Y + r.Height / 2f;
        switch (icon)
        {
            case NavIcon.Overview:
                using (var brush = new SolidBrush(pen.Color))
                {
                    g.FillRoundedRectangle(brush, new RectangleF(r.X, r.Y, 6.5f, 6.5f), 1.5f);
                    g.FillRoundedRectangle(brush, new RectangleF(r.Right - 6.5f, r.Y, 6.5f, 6.5f), 1.5f);
                    g.FillRoundedRectangle(brush, new RectangleF(r.X, r.Bottom - 6.5f, 6.5f, 6.5f), 1.5f);
                    g.FillRoundedRectangle(brush, new RectangleF(r.Right - 6.5f, r.Bottom - 6.5f, 6.5f, 6.5f), 1.5f);
                }
                break;
            case NavIcon.Channels:
                for (var i = 0; i < 3; i++)
                {
                    var y = r.Y + 3 + i * 5f;
                    g.DrawEllipse(pen, r.X, y - 1.2f, 2.4f, 2.4f);
                    g.DrawLine(pen, r.X + 5, y, r.Right, y);
                }
                break;
            case NavIcon.Listeners:
                g.DrawEllipse(pen, cx - 4, r.Y, 8, 8);
                g.DrawArc(pen, cx - 7, r.Y + 7, 14, 12, 200, 140);
                g.DrawEllipse(pen, r.X, r.Y + 3, 5, 5);
                g.DrawArc(pen, r.X - 2, r.Y + 8, 10, 9, 200, 130);
                break;
            case NavIcon.Analytics:
                g.DrawLine(pen, r.X, r.Bottom - 1, r.Right, r.Bottom - 1);
                g.DrawLine(pen, r.X + 2, r.Bottom - 2, r.X + 2, r.Bottom - 7);
                g.DrawLine(pen, cx, r.Bottom - 2, cx, r.Y + 2);
                g.DrawLine(pen, r.Right - 2, r.Bottom - 2, r.Right - 2, r.Bottom - 11);
                break;
            case NavIcon.Remote:
            case NavIcon.Console:
                g.DrawRoundedRectangle(pen, new RectangleF(r.X, r.Y + 1, r.Width, 10), 2);
                g.DrawLine(pen, cx - 3, r.Bottom, cx + 3, r.Bottom);
                g.DrawLine(pen, cx, r.Y + 11, cx, r.Bottom);
                if (icon == NavIcon.Console)
                {
                    g.DrawLine(pen, r.X + 3, r.Y + 4, r.X + 5.5f, r.Y + 6);
                    g.DrawLine(pen, r.X + 5.5f, r.Y + 6, r.X + 3, r.Y + 8);
                }
                break;
            case NavIcon.Audit:
                g.DrawRoundedRectangle(pen, new RectangleF(r.X + 2, r.Y, r.Width - 4, r.Height), 2);
                g.DrawLine(pen, r.X + 5, r.Y + 5, r.Right - 5, r.Y + 5);
                g.DrawLine(pen, r.X + 5, r.Y + 8, r.Right - 5, r.Y + 8);
                g.DrawLine(pen, r.X + 5, r.Y + 11, r.Right - 7, r.Y + 11);
                break;
            case NavIcon.Settings:
                g.DrawEllipse(pen, cx - 3.5f, cy - 3.5f, 7, 7);
                for (var i = 0; i < 8; i++)
                {
                    var angle = i * MathF.PI / 4f;
                    var x1 = cx + MathF.Cos(angle) * 5.2f;
                    var y1 = cy + MathF.Sin(angle) * 5.2f;
                    var x2 = cx + MathF.Cos(angle) * 7.2f;
                    var y2 = cy + MathF.Sin(angle) * 7.2f;
                    g.DrawLine(pen, x1, y1, x2, y2);
                }
                break;
            case NavIcon.About:
                g.DrawEllipse(pen, r.X, r.Y, r.Width, r.Height);
                g.DrawLine(pen, cx, cy - 1, cx, cy + 5);
                g.DrawEllipse(pen, cx - 1, cy - 5, 2, 2);
                break;
        }
    }
}

public sealed class BrandMark : Control
{
    public BrandMark()
    {
        Size = new Size(40, 40);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.P.Sidebar);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(1, 1, Width - 2, Height - 2);
        using var path = Drawing.RoundRect(rect, 11);
        using var brush = new LinearGradientBrush(rect, Theme.P.Accent, Color.FromArgb(255, 150, 92), 45f);
        e.Graphics.FillPath(brush, path);
        using var font = Theme.Font(17f, FontStyle.Bold);
        TextRenderer.DrawText(e.Graphics, "R", font, new Rectangle(0, -1, Width, Height), Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

public sealed class MetricCard : RoundedPanel
{
    private readonly Label _titleLabel;
    private readonly Label _valueLabel;
    private readonly Label _subtitleLabel;

    public MetricCard(string title, string value = "—", string subtitle = "")
    {
        FillColor = Theme.P.Card;
        BorderColor = Theme.P.Border;
        CornerRadius = 14;
        Padding = new Padding(18);
        Height = 112;
        _titleLabel = Ui.Label(title.ToUpperInvariant(), 8.5f, Theme.P.Muted, FontStyle.Bold);
        _titleLabel.AutoSize = false;
        _titleLabel.Height = 20;
        _titleLabel.Location = new Point(18, 12);
        _valueLabel = Ui.Label(value, 22f, Theme.P.Text, FontStyle.Bold);
        _valueLabel.AutoSize = false;
        _valueLabel.Height = 40;
        _valueLabel.Location = new Point(18, 32);
        _subtitleLabel = Ui.Muted(subtitle, 8.5f);
        _subtitleLabel.AutoSize = false;
        _subtitleLabel.Height = 18;
        _subtitleLabel.AutoEllipsis = true;
        _subtitleLabel.Location = new Point(18, 76);
        Controls.Add(_titleLabel);
        Controls.Add(_valueLabel);
        Controls.Add(_subtitleLabel);
    }

    public void SetValue(string value, string? subtitle = null)
    {
        _valueLabel.Text = value;
        if (subtitle != null)
            _subtitleLabel.Text = subtitle;
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (_titleLabel == null || _valueLabel == null || _subtitleLabel == null)
            return;
        var width = Math.Max(20, Width - 36);
        _titleLabel.Width = width;
        _valueLabel.Width = width;
        _subtitleLabel.Width = width;
    }
}

public sealed class ThemedComboBox : ComboBox
{
    public ThemedComboBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        DropDownStyle = ComboBoxStyle.DropDownList;
        BackColor = Theme.P.Input;
        ForeColor = Theme.P.Text;
        Font = Theme.Font(9.5f);
        ItemHeight = 28;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index < 0 || e.Index >= Items.Count)
            return;
        var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        using (var brush = new SolidBrush(selected ? Theme.P.GridSelect : Theme.P.Input))
            e.Graphics.FillRectangle(brush, e.Bounds);
        var text = GetItemText(Items[e.Index]);
        TextRenderer.DrawText(e.Graphics, text, Font, new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height),
            Theme.P.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

public sealed record ChartPoint(DateTime Time, double Value);

public sealed class HistoricalChartControl : Control
{
    private readonly List<ChartPoint> _points = new();
    private string _chartTitle = "Timeline";
    private string _unit = string.Empty;
    private Color _lineColor = Theme.P.Accent;
    private int _hoverIndex = -1;

    public HistoricalChartControl()
    {
        BackColor = Theme.P.Card;
        Font = Theme.Font(9f);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        MouseMove += (_, e) => UpdateHover(e.X);
        MouseLeave += (_, _) => { _hoverIndex = -1; Invalidate(); };
    }

    public void SetSeries(string title, string unit, Color color, IEnumerable<ChartPoint> points)
    {
        _chartTitle = title;
        _unit = unit;
        _lineColor = color;
        _points.Clear();
        _points.AddRange(points.OrderBy(p => p.Time));
        _hoverIndex = -1;
        Invalidate();
    }

    private void UpdateHover(int x)
    {
        if (_points.Count == 0) return;
        var plot = PlotRect();
        if (plot.Width <= 0 || x < plot.Left - 10 || x > plot.Right + 10)
        {
            _hoverIndex = -1;
            Invalidate();
            return;
        }
        var span = Math.Max(1.0, (_points[^1].Time - _points[0].Time).TotalSeconds);
        var index = 0;
        var best = double.MaxValue;
        for (var i = 0; i < _points.Count; i++)
        {
            var px = plot.Left + (_points[i].Time - _points[0].Time).TotalSeconds / span * plot.Width;
            var distance = Math.Abs(px - x);
            if (distance < best) { best = distance; index = i; }
        }
        if (_hoverIndex != index) { _hoverIndex = index; Invalidate(); }
    }

    private RectangleF PlotRect()
    {
        return new RectangleF(56, 44, Math.Max(10, Width - 74), Math.Max(10, Height - 78));
    }

    private string FormatValue(double value, bool axis)
    {
        if (_unit.Equals("listeners", StringComparison.OrdinalIgnoreCase) || _unit.Equals("ms", StringComparison.OrdinalIgnoreCase))
            return axis ? $"{value:0}" : $"{value:0} {_unit}";
        return axis ? $"{value:0.#}" : $"{value:0.0} {_unit}";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var p = Theme.P;
        var g = e.Graphics;
        g.Clear(p.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var titleFont = Theme.Font(10f, FontStyle.Bold))
            TextRenderer.DrawText(g, _chartTitle, titleFont, new Rectangle(4, 8, Width - 8, 24), p.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var plot = PlotRect();
        if (plot.Width < 20 || plot.Height < 20) return;
        if (_points.Count == 0)
        {
            TextRenderer.DrawText(g, "No history yet — data appears after the first refreshes.", Font, Rectangle.Round(plot), p.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }

        var minTime = _points[0].Time;
        var maxTime = _points[^1].Time;
        var timeSpan = Math.Max(1.0, (maxTime - minTime).TotalSeconds);
        var maxValue = Math.Max(0.001, _points.Max(pt => pt.Value));
        var top = maxValue * 1.18;
        if (top <= 0.001) top = 1;
        using (var gridPen = new Pen(Theme.Alpha(p.Border, 150), 1f))
        using (var axisFont = Theme.Font(8f))
        {
            for (var i = 0; i <= 4; i++)
            {
                var y = plot.Bottom - plot.Height * i / 4f;
                g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                var label = FormatValue(top * i / 4.0, true);
                TextRenderer.DrawText(g, label, axisFont, new Rectangle(0, (int)(y - 9), (int)plot.Left - 8, 18), p.Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            var labelTimes = new[]
            {
                minTime,
                minTime + TimeSpan.FromSeconds(timeSpan / 2),
                maxTime
            };
            for (var i = 0; i < labelTimes.Length; i++)
            {
                var x = plot.Left + plot.Width * i / (labelTimes.Length - 1f);
                var label = labelTimes[i].ToString("HH:mm");
                var rect = new Rectangle((int)x - 28, (int)plot.Bottom + 6, 56, 18);
                TextRenderer.DrawText(g, label, axisFont, rect, p.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        var screen = new PointF[_points.Count];
        for (var i = 0; i < _points.Count; i++)
        {
            var x = plot.Left + (float)((_points[i].Time - minTime).TotalSeconds / timeSpan) * plot.Width;
            var y = plot.Bottom - (float)(_points[i].Value / top) * plot.Height;
            screen[i] = new PointF(x, y);
        }

        using (var area = new GraphicsPath())
        {
            area.AddLine(screen[0].X, plot.Bottom, screen[0].X, screen[0].Y);
            if (screen.Length > 1)
                area.AddLines(screen);
            area.AddLine(screen[^1].X, screen[^1].Y, screen[^1].X, plot.Bottom);
            area.CloseFigure();
            using var gradient = new LinearGradientBrush(
                new RectangleF(plot.Left, plot.Top, plot.Width, plot.Height),
                Theme.Alpha(_lineColor, 85), Theme.Alpha(_lineColor, 6), 90f);
            g.FillPath(gradient, area);
        }
        using (var linePen = new Pen(_lineColor, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            if (screen.Length > 1)
                g.DrawLines(linePen, screen);
            else
                g.DrawLine(linePen, screen[0].X - 2, screen[0].Y, screen[0].X + 2, screen[0].Y);
        }

        if (_hoverIndex >= 0 && _hoverIndex < screen.Length)
        {
            var point = screen[_hoverIndex];
            using (var guide = new Pen(Theme.Alpha(p.Muted, 150), 1f) { DashStyle = DashStyle.Dash })
                g.DrawLine(guide, point.X, plot.Top, point.X, plot.Bottom);
            using (var dotBrush = new SolidBrush(_lineColor))
                g.FillEllipse(dotBrush, point.X - 4, point.Y - 4, 8, 8);
            using (var outline = new Pen(p.Card, 2f))
                g.DrawEllipse(outline, point.X - 4, point.Y - 4, 8, 8);

            var value = _points[_hoverIndex];
            var tipText = $"{value.Time:HH:mm:ss}\n{FormatValue(value.Value, false)}";
            var tipSize = TextRenderer.MeasureText(tipText, Font);
            var tipWidth = Math.Max(112, tipSize.Width + 20);
            var tipHeight = 44;
            var tipX = point.X + 12;
            if (tipX + tipWidth > plot.Right) tipX = point.X - tipWidth - 12;
            if (tipX < plot.Left) tipX = plot.Left;
            var tipY = Math.Max(plot.Top, point.Y - tipHeight - 10);
            var tipRect = new RectangleF(tipX, tipY, tipWidth, tipHeight);
            using var tipPath = Drawing.RoundRect(tipRect, 7);
            using var tipBrush = new SolidBrush(p.Surface);
            using var tipPen = new Pen(p.BorderStrong, 1f);
            g.FillPath(tipBrush, tipPath);
            g.DrawPath(tipPen, tipPath);
            TextRenderer.DrawText(g, tipText, Font, Rectangle.Round(tipRect), p.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics g, Brush brush, RectangleF rect, float radius)
    {
        using var path = Drawing.RoundRect(rect, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, RectangleF rect, float radius)
    {
        using var path = Drawing.RoundRect(rect, radius);
        g.DrawPath(pen, path);
    }
}

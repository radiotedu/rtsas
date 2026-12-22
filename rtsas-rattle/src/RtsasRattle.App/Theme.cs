using System.Drawing;
using System.Runtime.InteropServices;

namespace RtsasRattle;

public sealed class Palette
{
    public Color Background { get; init; }
    public Color Sidebar { get; init; }
    public Color Surface { get; init; }
    public Color Card { get; init; }
    public Color CardHover { get; init; }
    public Color Border { get; init; }
    public Color BorderStrong { get; init; }
    public Color Text { get; init; }
    public Color Muted { get; init; }
    public Color Accent { get; init; }
    public Color AccentHover { get; init; }
    public Color OnAccent { get; init; }
    public Color Success { get; init; }
    public Color Warning { get; init; }
    public Color Danger { get; init; }
    public Color Info { get; init; }
    public Color GridAlt { get; init; }
    public Color GridSelect { get; init; }
    public Color Input { get; init; }
    public Color SidebarHover { get; init; }
    public Color SidebarSelected { get; init; }
}

public static class Theme
{
    public static bool IsDark { get; private set; } = true;
    public static Palette P => IsDark ? Dark : Light;
    public static event Action? Changed;

    public static readonly Palette Dark = new()
    {
        Background = Color.FromArgb(24, 24, 27),
        Sidebar = Color.FromArgb(18, 18, 20),
        Surface = Color.FromArgb(30, 30, 34),
        Card = Color.FromArgb(36, 36, 41),
        CardHover = Color.FromArgb(43, 43, 49),
        Border = Color.FromArgb(52, 52, 58),
        BorderStrong = Color.FromArgb(70, 70, 78),
        Text = Color.FromArgb(244, 244, 245),
        Muted = Color.FromArgb(161, 161, 170),
        Accent = Color.FromArgb(224, 108, 84),
        AccentHover = Color.FromArgb(236, 124, 100),
        OnAccent = Color.White,
        Success = Color.FromArgb(74, 222, 128),
        Warning = Color.FromArgb(251, 191, 36),
        Danger = Color.FromArgb(248, 113, 113),
        Info = Color.FromArgb(96, 165, 250),
        GridAlt = Color.FromArgb(28, 28, 32),
        GridSelect = Color.FromArgb(52, 58, 74),
        Input = Color.FromArgb(26, 26, 30),
        SidebarHover = Color.FromArgb(31, 31, 35),
        SidebarSelected = Color.FromArgb(51, 32, 28)
    };

    public static readonly Palette Light = new()
    {
        Background = Color.FromArgb(244, 245, 247),
        Sidebar = Color.White,
        Surface = Color.White,
        Card = Color.White,
        CardHover = Color.FromArgb(249, 250, 251),
        Border = Color.FromArgb(228, 228, 231),
        BorderStrong = Color.FromArgb(212, 212, 216),
        Text = Color.FromArgb(24, 24, 27),
        Muted = Color.FromArgb(113, 113, 122),
        Accent = Color.FromArgb(194, 65, 12),
        AccentHover = Color.FromArgb(234, 88, 12),
        OnAccent = Color.White,
        Success = Color.FromArgb(21, 128, 61),
        Warning = Color.FromArgb(180, 83, 9),
        Danger = Color.FromArgb(185, 28, 28),
        Info = Color.FromArgb(29, 78, 216),
        GridAlt = Color.FromArgb(250, 250, 250),
        GridSelect = Color.FromArgb(255, 237, 213),
        Input = Color.White,
        SidebarHover = Color.FromArgb(244, 244, 245),
        SidebarSelected = Color.FromArgb(255, 241, 235)
    };

    public static void SetDark(bool dark)
    {
        if (IsDark == dark)
            return;
        IsDark = dark;
        Changed?.Invoke();
    }

    public static Color Alpha(Color color, int alpha) => Color.FromArgb(Math.Clamp(alpha, 0, 255), color);

    public static Font Font(float size, FontStyle style = FontStyle.Regular) =>
        new("Segoe UI", size, style, GraphicsUnit.Point);

    public static Font Mono(float size, FontStyle style = FontStyle.Regular) =>
        new("Cascadia Mono", size, style, GraphicsUnit.Point);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyWindowChrome(Form form)
    {
        try
        {
            if (form.IsHandleCreated)
            {
                var useDark = IsDark ? 1 : 0;
                if (DwmSetWindowAttribute(form.Handle, 20, ref useDark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(form.Handle, 19, ref useDark, sizeof(int));
            }
        }
        catch { }
    }
}

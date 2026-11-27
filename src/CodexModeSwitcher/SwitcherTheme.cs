using System.Collections.Concurrent;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CodexModeSwitcher;

internal sealed record SwitcherPalette(
    bool IsDark,
    Color Surface,
    Color SurfaceHover,
    Color CardBackground,
    Color CardHover,
    Color CardActiveBackground,
    Color Border,
    Color TextPrimary,
    Color TextSecondary,
    Color AccentGateway,
    Color AccentAccount,
    Color HealthyDot,
    Color WarningDot)
{
    public static SwitcherPalette Dark { get; } = new(
        IsDark: true,
        Surface: Color.FromArgb(26, 28, 34),
        SurfaceHover: Color.FromArgb(36, 40, 49),
        CardBackground: Color.FromArgb(35, 38, 46),
        CardHover: Color.FromArgb(44, 48, 58),
        CardActiveBackground: Color.FromArgb(32, 52, 78),
        Border: Color.FromArgb(62, 68, 82),
        TextPrimary: Color.FromArgb(242, 244, 248),
        TextSecondary: Color.FromArgb(162, 170, 184),
        AccentGateway: Color.FromArgb(59, 130, 246),
        AccentAccount: Color.FromArgb(16, 185, 129),
        HealthyDot: Color.FromArgb(34, 197, 94),
        WarningDot: Color.FromArgb(245, 158, 11));

    public static SwitcherPalette Light { get; } = new(
        IsDark: false,
        Surface: Color.FromArgb(249, 250, 252),
        SurfaceHover: Color.FromArgb(238, 241, 246),
        CardBackground: Color.FromArgb(255, 255, 255),
        CardHover: Color.FromArgb(242, 245, 250),
        CardActiveBackground: Color.FromArgb(232, 242, 255),
        Border: Color.FromArgb(209, 215, 226),
        TextPrimary: Color.FromArgb(24, 28, 36),
        TextSecondary: Color.FromArgb(96, 105, 120),
        AccentGateway: Color.FromArgb(37, 99, 235),
        AccentAccount: Color.FromArgb(5, 150, 105),
        HealthyDot: Color.FromArgb(22, 163, 74),
        WarningDot: Color.FromArgb(217, 119, 6));

    public static SwitcherPalette Current()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int light && light == 1)
            {
                return Light;
            }
        }
        catch
        {
        }

        return Dark;
    }
}

internal static class GraphicsPaths
{
    public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return path;
        }

        var r = Math.Clamp(radius, 0, Math.Min(bounds.Width, bounds.Height) / 2);
        if (r == 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var d = r * 2;
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal static class TrayIconFactory
{
    private static readonly ConcurrentDictionary<(CodexModeKind Mode, bool Healthy), Icon> CachedIcons = new();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon GetCachedModeIcon(CodexModeKind mode, bool healthy) =>
        CachedIcons.GetOrAdd((mode, healthy), static key => BuildIcon(key.Mode, key.Healthy));

    public static void DisposeCachedIcons()
    {
        foreach (var icon in CachedIcons.Values)
        {
            try { icon.Dispose(); } catch { }
        }

        CachedIcons.Clear();
    }

    private static Icon BuildIcon(CodexModeKind mode, bool healthy)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var fill = mode == CodexModeKind.CustomGateway
                ? Color.FromArgb(59, 130, 246)
                : Color.FromArgb(16, 185, 129);

            using var bgPath = GraphicsPaths.RoundedRect(new Rectangle(2, 2, 28, 28), 8);
            using var bgBrush = new SolidBrush(fill);
            g.FillPath(bgBrush, bgPath);

            var glyph = mode == CodexModeKind.CustomGateway ? "A" : "C";
            using var font = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
            TextRenderer.DrawText(
                g,
                glyph,
                font,
                new Rectangle(2, 2, 28, 28),
                Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (!healthy)
            {
                using var warnBg = new SolidBrush(Color.FromArgb(24, 24, 28));
                using var warnDot = new SolidBrush(Color.FromArgb(245, 158, 11));
                g.FillEllipse(warnBg, 20, 20, 11, 11);
                g.FillEllipse(warnDot, 22, 22, 7, 7);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}

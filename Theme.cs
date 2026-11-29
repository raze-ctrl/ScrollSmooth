using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScrollSmooth;

// ---------- Light/dark theme + accent color ----------
// Follows Windows (Settings > Personalization > Colors) unless the user overrides it.
public static class Theme
{
    public static bool IsDark { get; private set; } = true;

    // Accent as Windows 11 uses it: lighter shade on dark backgrounds, darker shade on light ones.
    public static Color Accent { get; private set; } = Color.FromArgb(0x4C, 0xC2, 0xFF);
    // Accent for text and icons: a step further from the background than Accent, so it stays readable.
    public static Color AccentText { get; private set; } = Color.FromArgb(0x99, 0xEB, 0xFF);
    public static Color OnAccent => IsDark ? Color.Black : Color.White;

    public static event Action? Changed;

    // Windows 11 default blue palette (used when no other accent is chosen).
    public const string WindowsBlueHex = "#0078D4";
    static readonly Color BlueForDark = Color.FromArgb(0x4C, 0xC2, 0xFF);
    static readonly Color BlueForLight = Color.FromArgb(0x00, 0x67, 0xC0);
    static readonly Color BlueTextForDark = Color.FromArgb(0x99, 0xEB, 0xFF);
    static readonly Color BlueTextForLight = Color.FromArgb(0x00, 0x3E, 0x92);

    public static void Refresh()
    {
        bool dark = Engine.S.Theme switch
        {
            "Light" => false,
            "Dark" => true,
            _ => SystemUsesDark(),
        };

        Color accent = dark ? BlueForDark : BlueForLight;
        Color text = dark ? BlueTextForDark : BlueTextForLight;
        if (Engine.S.UseSystemAccent && ReadAccentPalette() is { } palette)
        {
            accent = dark ? palette[1] : palette[4]; // Light2 / Dark1
            text = dark ? palette[0] : palette[5];   // Light3 / Dark2
        }
        else if (!Engine.S.UseSystemAccent && ParseHex(Engine.S.AccentColor) is { } chosen
                 && !string.Equals(Engine.S.AccentColor, WindowsBlueHex, StringComparison.OrdinalIgnoreCase))
        {
            // Same idea as the Windows palette: lighter shades on dark, deeper ones on light.
            accent = dark ? Mix(chosen, Color.White, 0.4) : Mix(chosen, Color.Black, 0.12);
            text = dark ? Mix(chosen, Color.White, 0.62) : Mix(chosen, Color.Black, 0.4);
        }

        if (dark == IsDark && accent == Accent && text == AccentText)
            return;
        IsDark = dark;
        Accent = accent;
        AccentText = text;
        Changed?.Invoke();
    }

    static Color? ParseHex(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#'
            || !int.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out int rgb))
            return null;
        return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
    }

    static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t),
        (int)Math.Round(a.G + (b.G - a.G) * t),
        (int)Math.Round(a.B + (b.B - a.B) * t));

    static bool SystemUsesDark()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is not int light || light == 0;
    }

    // 8 colors (RGBA): Light3, Light2, Light1, Base, Dark1, Dark2, Dark3, unused.
    static Color[]? ReadAccentPalette()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (k?.GetValue("AccentPalette") is not byte[] b || b.Length < 32)
            return null;
        var colors = new Color[8];
        for (int i = 0; i < 8; i++)
            colors[i] = Color.FromArgb(b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
        return colors;
    }
}

// ---------- Windows 11 style tray menu ----------
sealed class FluentMenuRenderer : ToolStripProfessionalRenderer
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static Color Back => Theme.IsDark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249);
    static Color Hover => Theme.IsDark ? Color.FromArgb(61, 61, 61) : Color.FromArgb(234, 234, 234);
    static Color Text => Theme.IsDark ? Color.White : Color.FromArgb(26, 26, 26);
    static Color SubText => Theme.IsDark ? Color.FromArgb(170, 170, 170) : Color.FromArgb(110, 110, 110);
    static Color Disabled => Theme.IsDark ? Color.FromArgb(110, 110, 110) : Color.FromArgb(160, 160, 160);
    static Color Line => Theme.IsDark ? Color.FromArgb(64, 64, 64) : Color.FromArgb(229, 229, 229);

    const string GlyphFont = "Segoe Fluent Icons";

    public FluentMenuRenderer() : base(new ProfessionalColorTable { UseSystemColors = false })
    {
        RoundedEdges = false;
    }

    // Applies the look to a menu (and later its submenus): font, spacing, rounded corners.
    public static void Style(ToolStripDropDown menu)
    {
        menu.Renderer = new FluentMenuRenderer();
        menu.Font = new Font("Segoe UI", 10f);
        menu.Padding = new Padding(2, 4, 2, 4);
        menu.DropShadowEnabled = false; // the classic square shadow clashes with rounded corners
        menu.HandleCreated += (_, _) =>
        {
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(menu.Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
        };
        menu.Opening += (_, _) => Refresh(menu);
    }

    // Re-applies theme colors and glyph icons each time the menu opens.
    static void Refresh(ToolStripDropDown menu)
    {
        menu.BackColor = Back;
        foreach (ToolStripItem item in menu.Items)
        {
            item.Padding = new Padding(4, 5, 4, 5);
            if (item is ToolStripMenuItem mi)
            {
                if (mi.Tag is string glyph)
                    mi.Image = Glyph(glyph, Text);
                if (mi.HasDropDownItems && mi.DropDown.Renderer is not FluentMenuRenderer)
                    Style(mi.DropDown);
            }
        }
    }

    public static Bitmap Glyph(string glyph, Color color)
    {
        int size = (int)Math.Round(16 * DpiScale());
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var font = new Font(GlyphFont, size * 0.75f, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, font, brush, new RectangleF(0, 0, size, size), fmt);
        return bmp;
    }

    static float DpiScale()
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return g.DpiX / 96f;
    }

    static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(Back);

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { } // DWM draws the rounded border

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled)
            return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundRect(new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2), 4);
        using var brush = new SolidBrush(Hover);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        bool isShortcut = e.Item is ToolStripMenuItem mi && e.Text == mi.ShortcutKeyDisplayString;
        e.TextColor = !e.Item.Enabled ? Disabled : isShortcut ? SubText : Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(Line);
        e.Graphics.DrawLine(pen, 0, y, e.Item.Width, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        using var check = Glyph("", Theme.Accent); // CheckMark
        var r = e.ImageRectangle;
        e.Graphics.DrawImage(check, r.X + (r.Width - check.Width) / 2, r.Y + (r.Height - check.Height) / 2);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Enabled == false ? Disabled : Text;
        base.OnRenderArrow(e);
    }
}

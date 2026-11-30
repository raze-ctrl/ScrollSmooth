// Draws the ScrollSmooth icon. Used at runtime for the tray icon, and by tools/make-icon.ps1
// to build app.ico, so this file sticks to C# 5 syntax (Windows PowerShell compiles it too).
using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace ScrollSmooth
{
    public static class IconArt
    {
        // active = blue "bloom" tile with scroll arrows; paused = grey tile with pause bars.
        public static Bitmap Render(int size, bool active)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                float s = size;
                float inset = Math.Max(0.5f, s * 0.03f);
                var tile = new RectangleF(inset, inset, s - inset * 2, s - inset * 2);

                using (var path = RoundedRect(tile, s * 0.22f))
                {
                    // Radial "bloom" fill, brightest low and to the left.
                    using (var glow = new GraphicsPath())
                    {
                        glow.AddEllipse(-s * 0.5f, -s * 0.25f, s * 1.9f, s * 1.9f);
                        using (var brush = new PathGradientBrush(glow))
                        {
                            brush.CenterPoint = new PointF(s * 0.38f, s * 0.78f);
                            var blend = new ColorBlend(4);
                            blend.Colors = active
                                ? new[] { Hex(0x061A4A), Hex(0x0B3FB8), Hex(0x2F8CFF), Hex(0x9BE1FF) }
                                : new[] { Hex(0x2A2A2A), Hex(0x4A4A4A), Hex(0x6E6E6E), Hex(0x9A9A9A) };
                            blend.Positions = new[] { 0f, 0.4f, 0.75f, 1f };
                            brush.InterpolationColors = blend;
                            g.SetClip(path);
                            g.FillRectangle(brush, 0, 0, s, s);
                            g.ResetClip();
                        }
                    }

                    // Thin edge so the tile reads on both light and dark taskbars.
                    using (var edge = new Pen(Color.FromArgb(70, 0, 0, 0), Math.Max(1f, s / 64f)))
                        g.DrawPath(edge, path);
                }

                float w = Math.Max(1.6f, s * 0.085f);
                using (var pen = new Pen(Color.White, w))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;

                    if (active)
                    {
                        // Up/down scroll arrows (from the 10x15 design grid).
                        float h = s * 0.54f, unit = h / 15f;
                        float ox = s / 2f - 5f * unit, oy = s / 2f - 7.5f * unit;
                        Func<float, float, PointF> P = (x, y) => new PointF(ox + x * unit, oy + y * unit);
                        g.DrawLine(pen, P(5, 0.6f), P(5, 14.4f));
                        g.DrawLines(pen, new[] { P(0.5f, 4.5f), P(5, 0), P(9.5f, 4.5f) });
                        g.DrawLines(pen, new[] { P(0.5f, 10.5f), P(5, 15), P(9.5f, 10.5f) });
                    }
                    else
                    {
                        float top = s * 0.32f, bottom = s * 0.68f;
                        g.DrawLine(pen, s * 0.4f, top, s * 0.4f, bottom);
                        g.DrawLine(pen, s * 0.6f, top, s * 0.6f, bottom);
                    }
                }
            }
            return bmp;
        }

        static Color Hex(int rgb)
        {
            return Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }

        public static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            float d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}

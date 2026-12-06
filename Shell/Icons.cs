using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace Qinghe.Shell;

/// <summary>
/// Toolbar / tab glyphs are drawn with GDI+ instead of shipping PNGs: zero disk size,
/// no image decoding, and they stay crisp at any DPI.
///
/// v5: every glyph is drawn on the same 24-unit grid with the same 2.0 stroke weight and
/// round caps, so the set reads as one family. The ink colour comes from the theme (MD3
/// onSurfaceVariant), never from a hard-coded per-icon colour — that is what made the v4
/// star and shield look like they came from a different icon set.
/// </summary>
internal static class Icons
{
    private static readonly Dictionary<string, Bitmap> Cache = new();
    private static readonly object Gate = new();

    /// <summary>Stroke weight in the 24-unit design grid. Identical for every glyph.</summary>
    private const float Stroke = 2f;

    /// <summary>
    /// Drops every cached bitmap. Call on DPI change so the dictionary never grows
    /// unbounded when the window moves between monitors with different scaling.
    /// </summary>
    public static void ClearCache()
    {
        lock (Gate)
        {
            foreach (var bmp in Cache.Values)
            {
                try { bmp?.Dispose(); } catch { }
            }
            Cache.Clear();
        }
    }

    public static Bitmap Get(string name, int size = 20, Color? ink = null, bool filled = false)
    {
        var color = ink ?? Color.FromArgb(68, 71, 79);
        var key = name + "|" + size + "|" + color.ToArgb() + "|" + (filled ? 1 : 0);
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;

            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var s = size / 24f;
                g.ScaleTransform(s, s);
                Draw(g, name, color, filled);
            }

            Cache[key] = bmp;
            return bmp;
        }
    }

    private static Pen Pen(Color color) => new(color, Stroke)
    {
        StartCap = LineCap.Round,
        EndCap = LineCap.Round,
        LineJoin = LineJoin.Round,
    };

    private static void Draw(Graphics g, string name, Color ink, bool filled)
    {
        switch (name)
        {
            case "back":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(15f, 5f), new PointF(8f, 12f), new PointF(15f, 19f) });
                break;
            }
            case "forward":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(9f, 5f), new PointF(16f, 12f), new PointF(9f, 19f) });
                break;
            }
            case "stop":
            {
                using var pen = Pen(ink);
                g.DrawLine(pen, 7f, 7f, 17f, 17f);
                g.DrawLine(pen, 17f, 7f, 7f, 17f);
                break;
            }
            case "refresh":
            {
                using var pen = Pen(ink);
                g.DrawArc(pen, 4.5f, 4.5f, 15f, 15f, 40, 280);
                using var head = new SolidBrush(ink);
                g.FillPolygon(head, new[] { new PointF(17.2f, 2.4f), new PointF(21.2f, 7.4f), new PointF(14.4f, 6.8f) });
                break;
            }
            case "home":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(3.5f, 11.5f), new PointF(12f, 4f), new PointF(20.5f, 11.5f) });
                g.DrawLines(pen, new[] { new PointF(5.5f, 10.5f), new PointF(5.5f, 19.5f), new PointF(18.5f, 19.5f), new PointF(18.5f, 10.5f) });
                g.DrawLine(pen, 10f, 19.5f, 10f, 14f);
                g.DrawLine(pen, 10f, 14f, 14f, 14f);
                g.DrawLine(pen, 14f, 14f, 14f, 19.5f);
                break;
            }
            case "star":
            {
                var star = StarPoints(12f, 12.4f, 9.4f, 4.1f);
                if (filled)
                {
                    using var brush = new SolidBrush(ink);
                    g.FillPolygon(brush, star);
                }
                else
                {
                    using var pen = Pen(ink);
                    g.DrawPolygon(pen, star);
                }
                break;
            }
            case "history":
            {
                using var pen = Pen(ink);
                g.DrawEllipse(pen, 4f, 4f, 16f, 16f);
                g.DrawLine(pen, 12f, 7.5f, 12f, 12.4f);
                g.DrawLine(pen, 12f, 12.4f, 15.8f, 14.4f);
                break;
            }
            case "settings":
            {
                // MD3 "tune" style: two sliders, far more legible at 20px than a gear.
                using var pen = Pen(ink);
                g.DrawLine(pen, 4f, 7f, 20f, 7f);
                g.DrawLine(pen, 4f, 17f, 20f, 17f);
                using var fill = new SolidBrush(ink);
                g.FillEllipse(fill, 8f, 4f, 6f, 6f);
                g.FillEllipse(fill, 14f, 14f, 6f, 6f);
                break;
            }
            case "download":
            {
                using var pen = Pen(ink);
                g.DrawLine(pen, 12f, 4f, 12f, 15f);
                g.DrawLines(pen, new[] { new PointF(7.5f, 10.8f), new PointF(12f, 15.4f), new PointF(16.5f, 10.8f) });
                g.DrawLine(pen, 5f, 19.5f, 19f, 19.5f);
                break;
            }
            case "folder":
            {
                using var pen = Pen(ink);
                using var path = new GraphicsPath();
                path.AddLines(new[]
                {
                    new PointF(3.5f, 6.5f), new PointF(9.5f, 6.5f), new PointF(11.5f, 9f),
                    new PointF(20.5f, 9f), new PointF(20.5f, 18.5f), new PointF(3.5f, 18.5f),
                });
                path.CloseFigure();
                g.DrawPath(pen, path);
                break;
            }
            case "plus":
            {
                using var pen = Pen(ink);
                g.DrawLine(pen, 12f, 5f, 12f, 19f);
                g.DrawLine(pen, 5f, 12f, 19f, 12f);
                break;
            }
            case "close":
            {
                using var pen = Pen(ink);
                g.DrawLine(pen, 7f, 7f, 17f, 17f);
                g.DrawLine(pen, 17f, 7f, 7f, 17f);
                break;
            }
            case "search":
            {
                using var pen = Pen(ink);
                g.DrawEllipse(pen, 4f, 4f, 11.5f, 11.5f);
                g.DrawLine(pen, 13.6f, 13.6f, 19.6f, 19.6f);
                break;
            }
            case "chevron-down":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(6.5f, 9.5f), new PointF(12f, 15f), new PointF(17.5f, 9.5f) });
                break;
            }
            case "chevron-right":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(9.5f, 6.5f), new PointF(15f, 12f), new PointF(9.5f, 17.5f) });
                break;
            }
            case "shield":
            {
                using var path = new GraphicsPath();
                path.AddPolygon(new[]
                {
                    new PointF(12f, 3f), new PointF(19.5f, 6f), new PointF(19.5f, 12.4f),
                    new PointF(12f, 20.5f), new PointF(4.5f, 12.4f), new PointF(4.5f, 6f),
                });
                using var pen = Pen(ink);
                g.DrawPath(pen, path);
                using var check = Pen(ink);
                g.DrawLines(check, new[] { new PointF(8.6f, 12.2f), new PointF(11.2f, 14.8f), new PointF(15.6f, 9.6f) });
                break;
            }
            case "globe":
            {
                using var pen = Pen(ink);
                g.DrawEllipse(pen, 3.5f, 3.5f, 17f, 17f);
                g.DrawEllipse(pen, 8.5f, 3.5f, 7f, 17f);
                g.DrawLine(pen, 3.6f, 12f, 20.4f, 12f);
                break;
            }
            case "pause":
            {
                using var brush = new SolidBrush(ink);
                g.FillRectangle(brush, 7.5f, 5.5f, 3.2f, 13f);
                g.FillRectangle(brush, 13.3f, 5.5f, 3.2f, 13f);
                break;
            }
            case "pin":
            {
                using var pen = Pen(ink);
                g.DrawEllipse(pen, 9.4f, 3.4f, 5.2f, 5.2f);
                g.DrawLine(pen, 12f, 8.6f, 12f, 20.4f);
                break;
            }
            case "audio":
            {
                using var pen = Pen(ink);
                using var path = new GraphicsPath();
                path.AddLines(new[]
                {
                    new PointF(4f, 9.5f), new PointF(8f, 9.5f), new PointF(12.5f, 5.5f),
                    new PointF(12.5f, 18.5f), new PointF(8f, 14.5f), new PointF(4f, 14.5f),
                });
                path.CloseFigure();
                g.DrawPath(pen, path);
                g.DrawArc(pen, 13f, 8f, 6f, 8f, -60, 120);
                break;
            }
            case "more":
            {
                using var brush = new SolidBrush(ink);
                g.FillEllipse(brush, 4.5f, 10.5f, 3f, 3f);
                g.FillEllipse(brush, 10.5f, 10.5f, 3f, 3f);
                g.FillEllipse(brush, 16.5f, 10.5f, 3f, 3f);
                break;
            }
            case "check":
            {
                using var pen = Pen(ink);
                g.DrawLines(pen, new[] { new PointF(5.5f, 12.5f), new PointF(10f, 17f), new PointF(18.5f, 7.5f) });
                break;
            }
            default:
            {
                using var brush = new SolidBrush(ink);
                g.FillEllipse(brush, 7f, 7f, 10f, 10f);
                break;
            }
        }
    }

    private static PointF[] StarPoints(float cx, float cy, float outer, float inner)
    {
        var points = new PointF[10];
        for (int i = 0; i < 10; i++)
        {
            double angle = -Math.PI / 2 + i * Math.PI / 5;
            float radius = i % 2 == 0 ? outer : inner;
            points[i] = new PointF(
                cx + (float)(Math.Cos(angle) * radius),
                cy + (float)(Math.Sin(angle) * radius));
        }
        return points;
    }

    /// <summary>
    /// v5 app icon: loaded from the embedded app-icon.png so the exe has no external
    /// image dependency. Falls back to a drawn mark only if the resource is missing.
    /// </summary>
    public static Icon AppIcon(int size = 32)
    {
        try
        {
            var asm = typeof(Icons).Assembly;
            using var stream = asm.GetManifestResourceStream("Qinghe.app-icon.png");
            if (stream != null)
            {
                using var source = new Bitmap(stream);
                using var scaled = new Bitmap(size, size);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(source, 0, 0, size, size);
                }
                IntPtr h = scaled.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { DestroyIcon(h); }
            }
        }
        catch { /* fall through to the drawn fallback */ }

        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(11, 87, 208));
            g.FillRectangle(bg, new Rectangle(0, 0, size, size));
            using var ring = new Pen(Color.White, Math.Max(1.6f, size / 12f));
            float pad = size * 0.24f;
            g.DrawEllipse(ring, pad, pad, size - pad * 2, size - pad * 2);
        }
        IntPtr handle = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}

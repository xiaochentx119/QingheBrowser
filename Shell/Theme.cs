using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// v5 Material Design 3 palette for the shell chrome.
///
/// The roles below are the MD3 colour roles, generated from a blue source colour rather
/// than the M3 baseline purple: v4's history list turned purple when selected and the
/// v5 guide explicitly asks for the MD3 palette without that artefact.
///
/// Every pixel of the frame is drawn from these tokens, so a skin costs nothing at
/// runtime (no extra windows, no theming services, no per-tab cost).
/// </summary>
internal sealed class Theme
{
    /// <summary>True for the dark scheme. Named IsDark so it never collides with the static Dark palette.</summary>
    public bool IsDark { get; init; }

    // ---- MD3 colour roles -------------------------------------------------
    public Color Primary { get; init; }
    public Color OnPrimary { get; init; }
    public Color PrimaryContainer { get; init; }
    public Color OnPrimaryContainer { get; init; }

    public Color Secondary { get; init; }
    public Color OnSecondary { get; init; }
    public Color SecondaryContainer { get; init; }
    public Color OnSecondaryContainer { get; init; }

    public Color Tertiary { get; init; }
    public Color OnTertiary { get; init; }
    public Color TertiaryContainer { get; init; }
    public Color OnTertiaryContainer { get; init; }

    public Color Error { get; init; }
    public Color OnError { get; init; }
    public Color ErrorContainer { get; init; }
    public Color OnErrorContainer { get; init; }

    public Color Surface { get; init; }
    public Color OnSurface { get; init; }
    public Color SurfaceVariant { get; init; }
    public Color OnSurfaceVariant { get; init; }

    public Color SurfaceContainerLowest { get; init; }
    public Color SurfaceContainerLow { get; init; }
    public Color SurfaceContainer { get; init; }
    public Color SurfaceContainerHigh { get; init; }
    public Color SurfaceContainerHighest { get; init; }

    public Color Outline { get; init; }
    public Color OutlineVariant { get; init; }
    public Color InverseSurface { get; init; }
    public Color InverseOnSurface { get; init; }

    /// <summary>State-layer opacities from the MD3 spec (hover / focus / pressed).</summary>
    public const int StateHover = 20;    // 8%
    public const int StateFocus = 30;    // 12%
    public const int StatePressed = 40;  // 16%

    // ---- Typography -------------------------------------------------------
    // v5.1: the default UI face is 微软雅黑 (Microsoft YaHei UI). Segoe UI Regular read as
    // too thin in the chrome, and YaHei carries both the Latin and the CJK glyphs in one
    // family, so the text no longer depends on GDI font-linking to fill in Chinese.
    private static readonly string RegularFamily =
        ResolveFamily("Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI");
    private static readonly string BoldFamily =
        ResolveFamily("Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI");

    /// <summary>Family used for normal-weight chrome text.</summary>
    public string FontFamily { get; init; } = RegularFamily;
    /// <summary>Family used when <c>bold: true</c> is requested.</summary>
    public string BoldFontFamily { get; init; } = BoldFamily;
    /// <summary>Body size in points. 9pt == 12px at 96 DPI, the MD3 bodySmall step.</summary>
    public float FontSize { get; init; } = 9f;

    private static string ResolveFamily(params string[] candidates)
    {
        try
        {
            using var installed = new System.Drawing.Text.InstalledFontCollection();
            foreach (var name in candidates)
                foreach (var family in installed.Families)
                    if (string.Equals(family.Name, name, StringComparison.OrdinalIgnoreCase))
                        return name;
        }
        catch { }
        return candidates[candidates.Length - 1];
    }

    // ---- v5 derived aliases (kept so the drawing code reads naturally) -----
    /// <summary>Toolbar row background. Matches the active tab so the two rows read as one sheet.</summary>
    public Color ToolbarBack => SurfaceContainerLowest;
    public Color ChromeBack => SurfaceContainerLowest;
    public Color ChromeText => OnSurface;
    public Color ChromeTextDim => OnSurfaceVariant;
    public Color FieldBack => SurfaceContainerHigh;
    public Color FieldText => OnSurface;
    public Color FieldFocus => Primary;
    public Color BorderLight => SurfaceContainerHighest;
    public Color BorderDark => OutlineVariant;
    public Color BorderMid => OutlineVariant;
    public Color ButtonBack => SurfaceContainerLowest;
    public Color ButtonHover => SurfaceContainerHigh;
    public Color ButtonPressed => SurfaceContainerHighest;
    public Color TabActiveBack => TabActiveTint;
    public Color TabActiveText => OnSurface;
    public Color TabInactiveBack => TabStripBack;
    public Color TabInactiveText => TabStripOnDim;
    public Color Accent => Primary;
    public Color AccentText => OnPrimary;
    public Color StatusBack => SurfaceContainerLow;
    public Color StatusText => OnSurfaceVariant;
    public Color SelectionBack => PrimaryContainer;
    public Color SelectionText => OnPrimaryContainer;
    public Color TitleBarBack => TabStripBack;
    public Color TitleBarText => TabStripOn;
    public Color TitleBarTextDim => TabStripOnDim;
    public Color WindowButtonHover => TabStripHover;
    public bool Flat => true;

    // ---- Tab-strip band (the only tintable zone) ---------------------------
    /// <summary>Band behind the tabs. Tinted by the 外观 setting; equals SurfaceContainer by default.</summary>
    public Color TabStripBack { get; init; }
    /// <summary>Hover fill inside the band.</summary>
    public Color TabStripHover { get; init; }
    /// <summary>Primary ink inside the band (window buttons, active tab text).</summary>
    public Color TabStripOn { get; init; }
    /// <summary>Secondary ink inside the band (inactive tab text, dim glyphs).</summary>
    public Color TabStripOnDim { get; init; }
    /// <summary>Fill of the selected tab. Always the toolbar surface so the rows read as one sheet.</summary>
    public Color TabActiveTint { get; init; }
    /// <summary>Fill of an unselected tab (transparent-looking: same as the band).</summary>
    public Color TabInactiveTint { get; init; }

    // ---- Font cache -------------------------------------------------------
    // v4 created a new Font on every WithSize() call and never disposed it, which leaked
    // GDI handles until the process hit the 10k limit (text turned into boxes, then the
    // app crashed). v5 caches every size and disposes the whole set when the theme is
    // replaced.
    private readonly Dictionary<float, Font> _fonts = new();
    private readonly Dictionary<float, Font> _boldFonts = new();
    private readonly object _fontGate = new();

    public Font Font => WithSize(FontSize);

    public Font BoldFont => WithSize(FontSize, bold: true);

    public Font WithSize(float size, bool bold = false)
    {
        size = (float)Math.Round(size * 4f) / 4f;   // quarter-point steps keep the cache tiny
        lock (_fontGate)
        {
            var map = bold ? _boldFonts : _fonts;
            if (map.TryGetValue(size, out var cached)) return cached;
            var font = new Font(bold ? BoldFontFamily : FontFamily, size,
                bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            map[size] = font;
            return font;
        }
    }

    public void DisposeFonts()
    {
        lock (_fontGate)
        {
            foreach (var font in _fonts.Values) { try { font.Dispose(); } catch { } }
            foreach (var font in _boldFonts.Values) { try { font.Dispose(); } catch { } }
            _fonts.Clear();
            _boldFonts.Clear();
        }
    }

    // ---- Palettes ---------------------------------------------------------

    public static readonly Theme Light = new()
    {
        IsDark = false,
        Primary = Color.FromArgb(11, 87, 208),              // #0B57D0
        OnPrimary = Color.White,
        PrimaryContainer = Color.FromArgb(211, 227, 253),   // #D3E3FD
        OnPrimaryContainer = Color.FromArgb(4, 30, 73),     // #041E49

        Secondary = Color.FromArgb(83, 95, 112),            // #535F70
        OnSecondary = Color.White,
        SecondaryContainer = Color.FromArgb(215, 227, 247), // #D7E3F7
        OnSecondaryContainer = Color.FromArgb(16, 28, 43),  // #101C2B

        Tertiary = Color.FromArgb(107, 87, 120),            // #6B5778
        OnTertiary = Color.White,
        TertiaryContainer = Color.FromArgb(242, 218, 255),  // #F2DAFF
        OnTertiaryContainer = Color.FromArgb(37, 20, 49),   // #251431

        Error = Color.FromArgb(186, 26, 26),                // #BA1A1A
        OnError = Color.White,
        ErrorContainer = Color.FromArgb(255, 218, 214),     // #FFDAD6
        OnErrorContainer = Color.FromArgb(65, 0, 2),        // #410002

        Surface = Color.FromArgb(253, 251, 255),            // #FDFBFF
        OnSurface = Color.FromArgb(26, 27, 31),             // #1A1B1F
        SurfaceVariant = Color.FromArgb(225, 226, 236),     // #E1E2EC
        OnSurfaceVariant = Color.FromArgb(68, 71, 79),      // #44474F

        SurfaceContainerLowest = Color.FromArgb(255, 255, 255),
        SurfaceContainerLow = Color.FromArgb(245, 246, 251),
        SurfaceContainer = Color.FromArgb(239, 241, 248),
        SurfaceContainerHigh = Color.FromArgb(233, 235, 242),
        SurfaceContainerHighest = Color.FromArgb(227, 229, 236),

        Outline = Color.FromArgb(116, 119, 127),            // #74777F
        OutlineVariant = Color.FromArgb(196, 198, 208),     // #C4C6D0
        InverseSurface = Color.FromArgb(47, 48, 54),
        InverseOnSurface = Color.FromArgb(241, 240, 244),

        TabStripBack = Color.FromArgb(239, 241, 248),
        TabStripHover = Color.FromArgb(227, 229, 236),
        TabStripOn = Color.FromArgb(26, 27, 31),
        TabStripOnDim = Color.FromArgb(68, 71, 79),
        TabActiveTint = Color.FromArgb(255, 255, 255),
        TabInactiveTint = Color.FromArgb(239, 241, 248),
    };

    public static readonly Theme Dark = new()
    {
        IsDark = true,
        Primary = Color.FromArgb(168, 199, 250),            // #A8C7FA
        OnPrimary = Color.FromArgb(6, 46, 111),             // #062E6F
        PrimaryContainer = Color.FromArgb(8, 66, 160),      // #0842A0
        OnPrimaryContainer = Color.FromArgb(211, 227, 253),

        Secondary = Color.FromArgb(187, 199, 219),          // #BBC7DB
        OnSecondary = Color.FromArgb(37, 49, 64),
        SecondaryContainer = Color.FromArgb(59, 72, 88),    // #3B4858
        OnSecondaryContainer = Color.FromArgb(215, 227, 247),

        Tertiary = Color.FromArgb(215, 190, 228),
        OnTertiary = Color.FromArgb(59, 41, 72),
        TertiaryContainer = Color.FromArgb(82, 63, 95),
        OnTertiaryContainer = Color.FromArgb(242, 218, 255),

        Error = Color.FromArgb(255, 180, 171),              // #FFB4AB
        OnError = Color.FromArgb(105, 0, 5),
        ErrorContainer = Color.FromArgb(147, 0, 10),
        OnErrorContainer = Color.FromArgb(255, 218, 214),

        Surface = Color.FromArgb(26, 27, 31),               // #1A1B1F
        OnSurface = Color.FromArgb(227, 226, 230),          // #E3E2E6
        SurfaceVariant = Color.FromArgb(68, 71, 79),
        OnSurfaceVariant = Color.FromArgb(196, 198, 208),

        SurfaceContainerLowest = Color.FromArgb(15, 17, 20),
        SurfaceContainerLow = Color.FromArgb(26, 27, 31),
        SurfaceContainer = Color.FromArgb(30, 32, 36),
        SurfaceContainerHigh = Color.FromArgb(40, 42, 47),
        SurfaceContainerHighest = Color.FromArgb(51, 53, 58),

        Outline = Color.FromArgb(142, 144, 153),
        OutlineVariant = Color.FromArgb(68, 71, 79),
        InverseSurface = Color.FromArgb(227, 226, 230),
        InverseOnSurface = Color.FromArgb(47, 48, 54),

        TabStripBack = Color.FromArgb(30, 32, 36),
        TabStripHover = Color.FromArgb(51, 53, 58),
        TabStripOn = Color.FromArgb(227, 226, 230),
        TabStripOnDim = Color.FromArgb(196, 198, 208),
        TabActiveTint = Color.FromArgb(15, 17, 20),
        TabInactiveTint = Color.FromArgb(30, 32, 36),
    };

    /// <summary>
    /// Builds the shell theme for the current settings. The whole shell follows the
    /// light/dark scheme; only the tab-strip band can be tinted, and the tint is applied
    /// as an MD3 container colour so text contrast stays correct on any choice.
    /// </summary>
    public static Theme ForSettings(AppSettings settings)
    {
        var baseTheme = SchemeIsDark(settings?.ColorScheme) ? Dark : Light;
        var tint = settings?.TabStripColor;
        if (string.IsNullOrWhiteSpace(tint)) return baseTheme;
        return WithTabStripTint(baseTheme, tint);
    }

    private static bool SchemeIsDark(string scheme) =>
        string.Equals(scheme, "dark", StringComparison.OrdinalIgnoreCase);

    private static Theme WithTabStripTint(Theme source, string hex)
    {
        var color = ParseHex(hex, source.TabStripBack);
        double lum = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255.0;
        bool darkTint = lum < 0.55;

        var onTint = darkTint ? Color.FromArgb(255, 255, 255) : Color.FromArgb(26, 27, 31);
        var onTintDim = darkTint ? Color.FromArgb(210, 214, 220) : Color.FromArgb(68, 71, 79);
        var hover = darkTint
            ? Color.FromArgb(Math.Min(255, color.R + 26), Math.Min(255, color.G + 26), Math.Min(255, color.B + 26))
            : Color.FromArgb(Math.Max(0, color.R - 14), Math.Max(0, color.G - 14), Math.Max(0, color.B - 14));

        return new Theme
        {
            IsDark = source.IsDark,
            Primary = source.Primary, OnPrimary = source.OnPrimary,
            PrimaryContainer = source.PrimaryContainer, OnPrimaryContainer = source.OnPrimaryContainer,
            Secondary = source.Secondary, OnSecondary = source.OnSecondary,
            SecondaryContainer = source.SecondaryContainer, OnSecondaryContainer = source.OnSecondaryContainer,
            Tertiary = source.Tertiary, OnTertiary = source.OnTertiary,
            TertiaryContainer = source.TertiaryContainer, OnTertiaryContainer = source.OnTertiaryContainer,
            Error = source.Error, OnError = source.OnError,
            ErrorContainer = source.ErrorContainer, OnErrorContainer = source.OnErrorContainer,
            Surface = source.Surface, OnSurface = source.OnSurface,
            SurfaceVariant = source.SurfaceVariant, OnSurfaceVariant = source.OnSurfaceVariant,
            SurfaceContainerLowest = source.SurfaceContainerLowest,
            SurfaceContainerLow = source.SurfaceContainerLow,
            SurfaceContainerHigh = source.SurfaceContainerHigh,
            SurfaceContainerHighest = source.SurfaceContainerHighest,
            Outline = source.Outline, OutlineVariant = source.OutlineVariant,
            InverseSurface = source.InverseSurface, InverseOnSurface = source.InverseOnSurface,
            FontFamily = source.FontFamily, BoldFontFamily = source.BoldFontFamily,
            FontSize = source.FontSize,

            // Only the tab-strip band is tinted; the toolbar and page keep the base surfaces.
            TabStripBack = color,
            TabStripHover = hover,
            TabStripOn = onTint,
            TabStripOnDim = onTintDim,
            TabActiveTint = source.TabActiveTint,
            TabInactiveTint = color,
        };
    }

    private static Color ParseHex(string hex, Color fallback)
    {
        try
        {
            var s = hex.Trim().TrimStart('#');
            if (s.Length == 6)
                return Color.FromArgb(255, Convert.ToInt32(s.Substring(0, 2), 16),
                    Convert.ToInt32(s.Substring(2, 2), 16), Convert.ToInt32(s.Substring(4, 2), 16));
        }
        catch { }
        return fallback;
    }

    /// <summary>MD3 container swatches for the tab-strip band. Empty string = default surface.</summary>
    public static readonly IReadOnlyList<(string Hex, string Name)> TabStripColors = new[]
    {
        ("", "默认"),
        ("#E8DEF8", "淡紫"),
        ("#D3E3FD", "雾蓝"),
        ("#CDE7D8", "薄荷"),
        ("#F7D9E3", "樱粉"),
        ("#FBE3C2", "杏仁"),
        ("#D9E6EC", "晴空"),
        ("#E3E5EC", "云灰"),
        ("#3B4858", "深夜"),
        ("#0842A0", "藏蓝"),
        ("#523F5F", "紫藤"),
        ("#7A2E2E", "朱红"),
    };
}

/// <summary>GDI helpers shared by every custom-drawn control.</summary>
internal static class ChromeDraw
{
    /// <summary>Rounded rectangle path. radius &lt;= 0 gives a plain rectangle.</summary>
    public static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0) return path;
        float r = Math.Max(0f, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f));
        if (r <= 0f)
        {
            path.AddRectangle(rect);
            return path;
        }

        // v5.1: every arc is derived from the same box. v4/v5 used
        // `rect.Right - r*2 - 1` / `rect.Bottom - r*2 - 1` for the far corners, which
        // shifted them 1px inwards. On a full-radius pill (r == height/2) the two right
        // arcs then started 1px past the left ones, so CloseFigure joined the gap with a
        // visible vertical tick — the "两条蓝色小竖线" at both ends of the focused address
        // bar. Using float bounds and one consistent box closes the path cleanly at any
        // radius, including the degenerate full-radius case.
        float l = rect.Left, t = rect.Top, rt = rect.Right, b = rect.Bottom;
        float d = r * 2f;
        path.AddArc(l, t, d, d, 180, 90);
        path.AddArc(rt - d, t, d, d, 270, 90);
        path.AddArc(rt - d, b - d, d, d, 0, 90);
        path.AddArc(l, b - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Rounded rect with independent top / bottom radii (MD3 tab shape).</summary>
    public static GraphicsPath RoundedRectTop(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0) return path;
        float r = Math.Max(0f, Math.Min(radius, Math.Min(rect.Width / 2f, rect.Height)));
        if (r <= 0f)
        {
            path.AddRectangle(rect);
            return path;
        }

        float l = rect.Left, t = rect.Top, rt = rect.Right, b = rect.Bottom;
        float d = r * 2f;
        path.AddArc(l, t, d, d, 180, 90);
        path.AddArc(rt - d, t, d, d, 270, 90);
        path.AddLine(rt, t + r, rt, b);
        path.AddLine(rt, b, l, b);
        path.AddLine(l, b, l, t + r);
        path.CloseFigure();
        return path;
    }

    public static void Fill(Graphics g, Rectangle rect, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, rect);
    }

    public static void FillRounded(Graphics g, Rectangle rect, int radius, Color color)
    {
        using var brush = new SolidBrush(color);
        using var path = RoundedRect(rect, radius);
        g.FillPath(brush, path);
    }

    /// <summary>MD3 state layer: a translucent ink over the current surface.</summary>
    public static Color StateLayer(Color ink, int opacity) => Color.FromArgb(opacity, ink);

    public static void Text(Graphics g, string text, Font font, Color color, Rectangle r,
        TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left)
    {
        TextRenderer.DrawText(g, text ?? "", font, r, color, flags);
    }
}

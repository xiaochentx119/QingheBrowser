using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Qinghe.Browser;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// v5 tab strip. Chrome/Edge order, MD3 shape language, 4px grid:
///   · band height 40px, tab height 32px, 4px gap between tabs, 8px top radius
///   · active tab uses the toolbar surface and merges into the row below (no rule line)
///   · every glyph is 16px, every text baseline is vertically centred
///   · no separator lines anywhere (v4 drew one under the band and under each tab)
///
/// v4 leaked GDI font handles here (a new Font per paint). v5 asks the theme for a
/// cached font, so painting costs nothing.
/// </summary>
internal sealed class TabStrip : Control
{
    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    private const int BandHeight = 40;
    private const int TabHeight = 32;
    private const int TabGap = 4;
    private const int TabRadius = 8;
    private const int TabMinWidth = 112;
    private const int TabMaxWidth = 240;
    private const int IconSize = 16;
    private const int CloseSize = 20;     // hit area for the close glyph
    private const int LeftPad = 4;

    private readonly ToolTip _tip;
    private int _scrollX;
    private BrowserTab _hoverTab;
    private bool _hoverClose;
    private bool _hoverNew;
    private Rectangle _newTabRect;
    private readonly Dictionary<BrowserTab, Rectangle> _tabRects = new();
    private readonly Dictionary<BrowserTab, Rectangle> _closeRects = new();

    public TabHost Host { get; set; }
    public Theme Theme { get; set; } = Theme.Light;

    public event Action NewTabRequested;
    public event Action<BrowserTab, Point> TabContextMenuRequested;
    public event Action<Point> EmptyContextMenuRequested;
    /// <summary>Empty strip area dragged: the window should move (edge cases on the title bar).</summary>
    public event Action DragRequested;

    public TabStrip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        Height = Ui.Px(BandHeight);
        _tip = new ToolTip { InitialDelay = 500 };
    }

    private Font TabFont => Theme.WithSize(8.75f);

    /// <summary>
    /// v5.4: Chrome/Edge give every tab the same width — they do not grow and shrink per
    /// title. v5 sized each tab from its own title, and worse, measured with the regular
    /// face while the active tab is painted in bold, so the active title was always a few
    /// pixels too wide for its box and got clipped to "轻和...".
    ///
    /// The width is now one uniform value for the whole strip, computed from the available
    /// space and clamped to the min/max, so titles are never truncated differently from
    /// tab to tab and the active tab is not penalised for being bold.
    /// </summary>
    private int UniformTabWidth(int tabCount)
    {
        int min = Ui.Px(TabMinWidth);
        int max = Ui.Px(TabMaxWidth);
        if (tabCount <= 0) return min;

        int available = Width - Ui.Px(LeftPad) - Ui.Px(TabHeight) /* new-tab button */;
        int perTab = (available - Ui.Px(TabGap) * (tabCount - 1)) / tabCount;

        int grid = Ui.Px(4);
        int width = (int)Math.Floor(perTab / (double)grid) * grid;
        return Math.Clamp(width, min, max);
    }

    private int MeasureTab(BrowserTab tab)
    {
        int count = Host?.Tabs?.Count ?? 1;
        return UniformTabWidth(count);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var theme = Theme;

        g.Clear(theme.TabStripBack);

        _tabRects.Clear();
        _closeRects.Clear();

        var tabs = Host?.Tabs;
        if (tabs == null || tabs.Count == 0)
        {
            _newTabRect = NewTabRectAt(Ui.Px(LeftPad));
            DrawNewTabButton(g, theme);
            return;
        }

        // Lay every tab out first, then paint inactive ones followed by the active one
        // (so the active tab's rounded edge sits on top). Painting in a single pass with
        // a running cursor used to shift tabs left whenever the active one was not last.
        int cursor = Ui.Px(LeftPad) - _scrollX;
        var placements = new List<(BrowserTab Tab, int X, int Width)>(tabs.Count);
        foreach (var tab in tabs)
        {
            int width = MeasureTab(tab);
            placements.Add((tab, cursor, width));
            cursor += width + Ui.Px(TabGap);
        }

        var active = Host.Active;
        foreach (var p in placements)
            if (!ReferenceEquals(p.Tab, active)) PaintTab(g, theme, p.Tab, p.X, false);
        if (active != null)
            foreach (var p in placements)
                if (ReferenceEquals(p.Tab, active)) PaintTab(g, theme, p.Tab, p.X, true);

        _newTabRect = NewTabRectAt(cursor);
        DrawNewTabButton(g, theme);
    }

    private Rectangle NewTabRectAt(int x)
    {
        int size = Ui.Px(TabHeight);
        int y = (Height - size) / 2;
        return new Rectangle(x, y, size, size);
    }

    private void DrawNewTabButton(Graphics g, Theme theme)
    {
        if (_newTabRect.Width <= 0) return;
        if (_hoverNew)
            ChromeDraw.FillRounded(g, _newTabRect, Ui.Px(TabRadius), theme.TabStripHover);

        int ps = Ui.Px(IconSize);
        var plus = Icons.Get("plus", ps, theme.TabStripOnDim);
        g.DrawImage(plus,
            _newTabRect.X + (_newTabRect.Width - ps) / 2,
            _newTabRect.Y + (_newTabRect.Height - ps) / 2,
            ps, ps);
    }

    private int TotalWidth()
    {
        int total = 0;
        var tabs = Host?.Tabs;
        if (tabs != null)
            foreach (var tab in tabs) total += MeasureTab(tab) + Ui.Px(TabGap);
        return total;
    }

    private static string DisplayTitle(BrowserTab tab)
    {
        var title = string.IsNullOrWhiteSpace(tab.Title) ? "新标签页" : tab.Title.Trim();
        return title;
    }

    private void PaintTab(Graphics g, Theme theme, BrowserTab tab, int x, bool isActive)
    {
        int w = MeasureTab(tab);
        int h = Ui.Px(TabHeight);
        int top = Height - h;                       // tabs sit on the bottom edge of the band
        var rect = new Rectangle(x, top, w, h);
        _tabRects[tab] = rect;

        bool hovered = ReferenceEquals(tab, _hoverTab);

        // Active tab: toolbar surface, merges into the row below.
        // Inactive tab: transparent over the band; hover adds the state layer.
        if (isActive)
        {
            using var path = ChromeDraw.RoundedRectTop(rect, Ui.Px(TabRadius));
            using var fill = new SolidBrush(theme.TabActiveTint);
            g.FillPath(fill, path);
        }
        else if (hovered)
        {
            ChromeDraw.FillRounded(g, rect, Ui.Px(TabRadius), theme.TabStripHover);
        }

        int iconSize = Ui.Px(IconSize);
        int iconX = rect.Left + Ui.Px(8);
        int iconY = rect.Top + (rect.Height - iconSize) / 2;

        if (tab.Favicon != null)
        {
            g.DrawImage(tab.Favicon, iconX, iconY, iconSize, iconSize);
        }
        else if (tab.IsDiscarded)
        {
            var moon = Icons.Get("pause", iconSize, theme.TabStripOnDim);
            g.DrawImage(moon, iconX, iconY, iconSize, iconSize);
        }
        else
        {
            var ink = isActive ? theme.OnSurfaceVariant : theme.TabStripOnDim;
            var glyph = Icons.Get(tab.IsPrivate ? "shield" : "globe", iconSize, ink);
            g.DrawImage(glyph, iconX, iconY, iconSize, iconSize);
        }

        int closeSize = Ui.Px(CloseSize);
        var closeRect = new Rectangle(rect.Right - closeSize - Ui.Px(4),
            rect.Top + (rect.Height - closeSize) / 2, closeSize, closeSize);

        bool showClose = (hovered || isActive) && !tab.IsPinned;
        if (showClose) _closeRects[tab] = closeRect;
        else _closeRects.Remove(tab);

        // v5.4: the text box always reserves the close-button column, whether or not the
        // glyph is currently painted. Previously the active tab (which shows the glyph)
        // got a narrower text box than the inactive ones, so its title was clipped to
        // "轻和..." while the inactive tab next to it showed the full title.
        int textLeft = iconX + iconSize + Ui.Px(8);
        int textRight = closeRect.Left - Ui.Px(4);
        var textRect = new Rectangle(textLeft, rect.Top,
            Math.Max(0, textRight - textLeft), rect.Height);

        var textColor = isActive ? theme.OnSurface : theme.TabStripOnDim;
        TextRenderer.DrawText(g, DisplayTitle(tab),
            isActive ? Theme.WithSize(8.75f, bold: true) : TabFont,
            textRect, textColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if (showClose)
        {
            if (_hoverClose && hovered)
                ChromeDraw.FillRounded(g, closeRect, closeRect.Height / 2, theme.TabStripHover);

            int glyphSize = Ui.Px(IconSize);
            var close = Icons.Get("close", glyphSize,
                isActive ? theme.OnSurfaceVariant : theme.TabStripOnDim);
            g.DrawImage(close,
                closeRect.X + (closeRect.Width - glyphSize) / 2,
                closeRect.Y + (closeRect.Height - glyphSize) / 2,
                glyphSize, glyphSize);
        }

        if (tab.IsLoading)
        {
            // MD3 linear progress indicator: 4px tall, primary colour, bottom of the tab.
            int barH = Ui.Px(2);
            int barW = Math.Max(Ui.Px(8), (int)(rect.Width * 0.35));
            ChromeDraw.Fill(g,
                new Rectangle(rect.Left + Ui.Px(8), rect.Bottom - barH - Ui.Px(2), barW, barH),
                theme.Primary);
        }
        else if (tab.IsAudio)
        {
            int glyphSize = Ui.Px(IconSize);
            var audio = Icons.Get("audio", glyphSize, theme.Primary);
            g.DrawImage(audio,
                rect.Right - Ui.Px(CloseSize) - Ui.Px(4) - glyphSize - Ui.Px(4),
                rect.Top + (rect.Height - glyphSize) / 2,
                glyphSize, glyphSize);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var tab = TabAt(e.Location);
        bool close = tab != null && _closeRects.TryGetValue(tab, out var cr) && cr.Contains(e.Location);
        bool newTab = _newTabRect.Contains(e.Location);
        if (!ReferenceEquals(tab, _hoverTab) || close != _hoverClose || newTab != _hoverNew)
        {
            _hoverTab = tab;
            _hoverClose = close;
            _hoverNew = newTab;
            Cursor = close ? Cursors.Hand : Cursors.Default;
            if (tab != null)
            {
                // Memory is only surfaced here, on demand, hovering a tab. v5 reports the
                // whole browser tree and says so, instead of implying it is this tab's cost.
                var text = string.IsNullOrEmpty(tab.Title) ? "新标签页" : tab.Title;
                var memory = MemoryMeter.Format(MemoryMeter.TreeBytes());
                _tip.Show(text + "  ·  浏览器总内存 " + memory, this, e.X + 8, e.Y + 24, 5000);
            }
            else
            {
                _tip.Hide(this);
            }
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hoverTab = null;
        _hoverClose = false;
        _hoverNew = false;
        _tip.Hide(this);
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            if (_newTabRect.Contains(e.Location))
            {
                NewTabRequested?.Invoke();
                return;
            }
            var tab = TabAt(e.Location);
            if (tab != null)
            {
                if (_closeRects.TryGetValue(tab, out var close) && close.Contains(e.Location))
                {
                    Host?.Close(tab);
                    return;
                }
                Host?.Activate(tab);
            }
            else
            {
                // Empty part of the tab strip acts as the window title bar.
                DragRequested?.Invoke();
            }
        }
        else if (e.Button == MouseButtons.Middle)
        {
            var tab = TabAt(e.Location);
            if (tab != null) Host?.Close(tab);
        }
        else if (e.Button == MouseButtons.Right)
        {
            var tab = TabAt(e.Location);
            if (tab != null) TabContextMenuRequested?.Invoke(tab, PointToScreen(e.Location));
            else EmptyContextMenuRequested?.Invoke(PointToScreen(e.Location));
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && TabAt(e.Location) == null && !_newTabRect.Contains(e.Location))
            NewTabRequested?.Invoke();
        base.OnMouseDoubleClick(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int total = TotalWidth();
        int extra = Ui.Px(TabHeight);
        if (total + extra > Width)
        {
            _scrollX = Math.Clamp(_scrollX - Math.Sign(e.Delta) * Ui.Px(60),
                0, Math.Max(0, total + extra - Width));
            Invalidate();
        }
        else if (Host != null && Host.Tabs.Count > 1)
        {
            // Wheel on the tab strip cycles tabs, like modern browsers.
            var tabs = Host.Tabs;
            int index = 0;
            for (int i = 0; i < tabs.Count; i++) if (ReferenceEquals(tabs[i], Host.Active)) index = i;
            int next = (index + Math.Sign(e.Delta) + tabs.Count) % tabs.Count;
            Host.Activate(tabs[next]);
        }
        base.OnMouseWheel(e);
    }

    private BrowserTab TabAt(Point p)
    {
        foreach (var kv in _tabRects)
            if (kv.Value.Contains(p)) return kv.Key;
        return null;
    }

    public void NotifyTabsChanged()
    {
        _hoverTab = null;
        _hoverClose = false;
        Invalidate();
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _tip.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}

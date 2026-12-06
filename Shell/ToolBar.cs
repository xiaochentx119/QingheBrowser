using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>
/// v5 navigation toolbar. One row, 48px tall, every control on the 4px grid:
/// icon buttons are 20x20 glyphs centred in a 36x36 hit area, the address pill is 40px
/// tall with a full radius, and the gap between the pill and the right-hand buttons is
/// a fixed 8px.
///
/// v4 drew a 1px separator under this row (and under the tab band, and above/below the
/// bookmark bar) which produced the "several stray horizontal lines" the v5 guide calls
/// out. v5 separates the rows by surface colour only — no rules anywhere.
/// </summary>
internal sealed class ToolBar : Control
{
    // ---- design constants (96 DPI px, all multiples of 4) ------------------
    private const int RowHeight = 48;
    private const int HitSize = 36;      // button hit area
    private const int IconSize = 20;     // glyph size
    private const int EdgePad = 4;       // outer padding
    private const int IconGap = 0;       // buttons touch; the 36px hit area is the spacing

    private readonly List<ToolBarItem> _items = new();
    private ToolBarItem _hover;
    private ToolBarItem _pressed;
    private readonly ToolTip _tip;

    public Theme Theme { get; set; } = Theme.Light;
    public event Action<string> Command;
    public event Action<Point> ContextMenuRequested;

    public ToolBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Ui.Px(RowHeight);
        _tip = new ToolTip { InitialDelay = 400, ReshowDelay = 200, AutoPopDelay = 6000 };
    }

    public void Add(string id, string text, string icon)
    {
        _items.Add(new ToolBarItem { Id = id, Text = text, Icon = icon });
        LayoutItems();
    }

    public void SetEnabled(string id, bool enabled)
    {
        var item = Find(id);
        if (item == null || item.Enabled == enabled) return;
        item.Enabled = enabled;
        Invalidate();
    }

    public void SetVisible(string id, bool visible)
    {
        var item = Find(id);
        if (item == null || item.Visible == visible) return;
        item.Visible = visible;
        LayoutItems();
        Invalidate();
    }

    public void SetChecked(string id, bool value)
    {
        var item = Find(id);
        if (item == null) return;
        item.Checked = value;
        Invalidate();
    }

    public void SetIcon(string id, string icon)
    {
        var item = Find(id);
        if (item == null || item.Icon == icon) return;
        item.Icon = icon;
        Invalidate();
    }

    private ToolBarItem Find(string id)
    {
        foreach (var item in _items)
            if (string.Equals(item.Id, id, StringComparison.Ordinal)) return item;
        return null;
    }

    /// <summary>Screen rectangle of a tool item, used to anchor flyouts (e.g. downloads).</summary>
    public Rectangle GetItemScreenBounds(string id)
    {
        var item = Find(id);
        if (item == null || item.Bounds.IsEmpty) return Rectangle.Empty;
        return RectangleToScreen(item.Bounds);
    }

    private int _measuredWidth;

    /// <summary>Width the items actually need - used when the bar docks left/right.</summary>
    public int MeasuredWidth => _measuredWidth > 0 ? _measuredWidth : Ui.Px(HitSize * 4);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutItems();
    }

    private void LayoutItems()
    {
        int hit = Ui.Px(HitSize);
        int x = Ui.Px(EdgePad);
        int y = (Height - hit) / 2;
        foreach (var item in _items)
        {
            if (!item.Visible) { item.Bounds = Rectangle.Empty; continue; }
            item.Bounds = new Rectangle(x, y, hit, hit);
            x += hit + Ui.Px(IconGap);
        }
        _measuredWidth = x + Ui.Px(EdgePad);
        Invalidate();
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        LayoutItems();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.ToolbarBack);

        foreach (var item in _items)
        {
            if (item.Bounds.IsEmpty) continue;
            DrawItem(g, item);
        }
    }

    private void DrawItem(Graphics g, ToolBarItem item)
    {
        var rect = item.Bounds;
        bool hovered = ReferenceEquals(item, _hover);
        bool pressed = ReferenceEquals(item, _pressed);

        // MD3 state layer: a rounded 36x36 container, fully round (radius = half).
        if (pressed || item.Checked || hovered)
        {
            var fill = pressed || item.Checked
                ? Theme.SurfaceContainerHighest
                : Theme.SurfaceContainerHigh;
            ChromeDraw.FillRounded(g, rect, rect.Height / 2, fill);
        }

        int px = Ui.Px(IconSize);
        var ink = item.Enabled ? Theme.OnSurfaceVariant : Theme.Outline;
        var glyph = Icons.Get(item.Icon, px, ink);
        g.DrawImage(glyph,
            rect.X + (rect.Width - px) / 2,
            rect.Y + (rect.Height - px) / 2,
            px, px);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var item = HitTest(e.Location);
        if (!ReferenceEquals(item, _hover))
        {
            _hover = item;
            Invalidate();
            if (item != null && item.Enabled && !string.IsNullOrEmpty(item.Text))
                _tip.Show(item.Text, this, item.Bounds.Left, item.Bounds.Bottom + Ui.Px(2), 3000);
            else
                _tip.Hide(this);
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = null;
        _pressed = null;
        _tip.Hide(this);
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            var item = HitTest(e.Location);
            if (item != null && item.Enabled)
            {
                _pressed = item;
                Invalidate();
            }
        }
        else if (e.Button == MouseButtons.Right)
        {
            ContextMenuRequested?.Invoke(PointToScreen(e.Location));
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_pressed != null && e.Button == MouseButtons.Left)
        {
            var item = HitTest(e.Location);
            var pressed = _pressed;
            _pressed = null;
            Invalidate();
            if (ReferenceEquals(item, pressed)) Command?.Invoke(pressed.Id);
        }
        base.OnMouseUp(e);
    }

    private ToolBarItem HitTest(Point p)
    {
        foreach (var item in _items)
        {
            if (item.Bounds.IsEmpty) continue;
            if (item.Bounds.Contains(p)) return item;
        }
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _tip.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}

internal sealed class ToolBarItem
{
    public string Id;
    public string Text;
    public string Icon;
    public bool Enabled = true;
    public bool Visible = true;
    public bool Checked;
    public Rectangle Bounds;
}

/// <summary>
/// A single MD3 icon button. Used stand-alone where a whole toolbar row would be
/// overkill (the "all tabs" chevron in the tab band), and drawn by the same rules as
/// <see cref="ToolBar"/> items: 20px glyph centred in the control, fully round state layer.
/// </summary>
internal sealed class IconButton : Control
{
    private bool _hover;
    private bool _pressed;
    private readonly ToolTip _tip;

    public Theme Theme { get; set; } = Theme.Light;
    public string Icon { get; set; } = "";
    public string Tooltip { get; set; } = "";
    public Color Surface { get; set; } = Color.Empty;
    public Color HoverSurface { get; set; } = Color.Empty;

    public event Action Clicked;

    public IconButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        TabStop = false;
        _tip = new ToolTip { InitialDelay = 400, AutoPopDelay = 4000 };
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        if (!string.IsNullOrEmpty(Tooltip)) _tip.Show(Tooltip, this, 0, Height + Ui.Px(2), 3000);
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        _tip.Hide(this);
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_pressed && e.Button == MouseButtons.Left)
        {
            _pressed = false;
            Invalidate();
            if (ClientRectangle.Contains(e.Location)) Clicked?.Invoke();
        }
        base.OnMouseUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = ClientRectangle;
        var surface = Surface.IsEmpty ? Theme.ToolbarBack : Surface;
        var hover = HoverSurface.IsEmpty ? Theme.SurfaceContainerHigh : HoverSurface;
        g.Clear(surface);

        if (_hover || _pressed)
            ChromeDraw.FillRounded(g, rect, rect.Height / 2,
                _pressed ? Theme.SurfaceContainerHighest : hover);

        int px = Ui.Px(20);
        var glyph = Icons.Get(Icon, px, Theme.OnSurfaceVariant);
        g.DrawImage(glyph, (Width - px) / 2, (Height - px) / 2, px, px);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _tip.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}

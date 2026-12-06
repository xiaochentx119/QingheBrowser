using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Qinghe.Core;

namespace Qinghe.Shell;

internal sealed class SideItem
{
    public string Title;
    public string Url;
    public string Id;
    public string Kind;
}

/// <summary>
/// v5 owner-drawn list for the side panel. 48px rows, MD3 avatar containers, no bevels.
/// </summary>
internal sealed class SideList : Control
{
    private readonly List<SideItem> _items = new();
    private int _scroll;
    private int _hover = -1;
    private int _selected = -1;

    public Theme Theme { get; set; } = Theme.Light;
    public event Action<SideItem> Activated;
    public event Action<SideItem, Point> ContextMenuRequested;

    public SideList()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    private int RowHeight => Ui.Px(48);

    public void SetItems(IEnumerable<SideItem> items)
    {
        _items.Clear();
        if (items != null) _items.AddRange(items);
        _scroll = 0;
        _selected = -1;
        Invalidate();
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.SurfaceContainerLow);

        if (_items.Count == 0)
        {
            TextRenderer.DrawText(g, "这里还是空的", Theme.WithSize(9f),
                new Rectangle(Ui.Px(12), Ui.Px(20), Width - Ui.Px(24), Ui.Px(40)),
                Theme.OnSurfaceVariant,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak);
            return;
        }

        int rh = RowHeight;
        int first = Math.Max(0, _scroll / rh);
        int y = -(_scroll % rh);

        for (int i = first; i < _items.Count; i++)
        {
            var rect = new Rectangle(0, y, Width, rh);
            if (rect.Top > Height) break;
            if (rect.Bottom > 0) DrawRow(g, i, rect);
            y += rh;
        }

        DrawScrollbar(g);
    }

    private void DrawRow(Graphics g, int index, Rectangle rect)
    {
        var item = _items[index];
        bool hover = index == _hover;
        bool selected = index == _selected;

        if (hover || selected)
        {
            var pill = Rectangle.Inflate(rect, -Ui.Px(8), -Ui.Px(4));
            ChromeDraw.FillRounded(g, pill, Ui.Px(12),
                selected ? Theme.SecondaryContainer : Theme.SurfaceContainerHigh);
        }

        var fore = selected ? Theme.OnSecondaryContainer : Theme.OnSurface;
        var dim = selected ? Theme.OnSecondaryContainer : Theme.OnSurfaceVariant;

        int avatar = Ui.Px(28);
        var avatarRect = new Rectangle(rect.Left + Ui.Px(16), rect.Top + (rect.Height - avatar) / 2, avatar, avatar);
        var color = AvatarColor(UrlHelper.HostOf(item.Url) + item.Title);
        ChromeDraw.FillRounded(g, avatarRect, avatar / 2, color);
        TextRenderer.DrawText(g, FirstLetter(item.Title, item.Url), Theme.WithSize(8.5f), avatarRect,
            Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        int textLeft = avatarRect.Right + Ui.Px(12);
        int textWidth = Math.Max(0, Width - textLeft - Ui.Px(16));

        TextRenderer.DrawText(g, item.Title, Theme.WithSize(9f),
            new Rectangle(textLeft, rect.Top + Ui.Px(8), textWidth, Ui.Px(18)), fore,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var subtitle = item.Kind == "历史" ? item.Url : UrlHelper.Display(item.Url);
        TextRenderer.DrawText(g, subtitle, Theme.WithSize(8f),
            new Rectangle(textLeft, rect.Top + Ui.Px(24), textWidth, Ui.Px(16)), dim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private void DrawScrollbar(Graphics g)
    {
        int total = _items.Count * RowHeight;
        if (total <= Height) return;
        int barWidth = Ui.Px(4);
        int trackHeight = Height;
        int thumbHeight = Math.Max(Ui.Px(24), trackHeight * trackHeight / total);
        int maxScroll = Math.Max(1, total - trackHeight);
        int thumbTop = (trackHeight - thumbHeight) * _scroll / maxScroll;

        ChromeDraw.FillRounded(g,
            new Rectangle(Width - barWidth - Ui.Px(2), thumbTop, barWidth, thumbHeight),
            barWidth / 2, Theme.OutlineVariant);
    }

    private static string FirstLetter(string title, string url)
    {
        var source = string.IsNullOrWhiteSpace(title) ? UrlHelper.HostOf(url) : title.Trim();
        if (string.IsNullOrEmpty(source)) return "·";
        var ch = source[0];
        if (char.IsLetter(ch)) return char.ToUpperInvariant(ch).ToString();
        return "·";
    }

    private static Color AvatarColor(string seed)
    {
        // MD3 tonal avatar colours (secondary / tertiary family), no saturated primaries.
        var palette = new[]
        {
            Color.FromArgb(83, 95, 112), Color.FromArgb(107, 87, 120), Color.FromArgb(90, 110, 100),
            Color.FromArgb(120, 100, 90), Color.FromArgb(100, 105, 130), Color.FromArgb(115, 95, 105),
        };
        unchecked
        {
            int hash = 17;
            foreach (var ch in seed ?? "") hash = hash * 31 + ch;
            return palette[Math.Abs(hash) % palette.Length];
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int index = IndexAt(e.Location);
        if (index != _hover)
        {
            _hover = index;
            Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = -1;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        int index = IndexAt(e.Location);
        if (index < 0) return;
        if (e.Button == MouseButtons.Left)
        {
            _selected = index;
            Invalidate();
            Activated?.Invoke(_items[index]);
        }
        else if (e.Button == MouseButtons.Right)
        {
            _selected = index;
            Invalidate();
            ContextMenuRequested?.Invoke(_items[index], PointToScreen(e.Location));
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int total = _items.Count * RowHeight;
        if (total > Height)
        {
            _scroll = Math.Clamp(_scroll - Math.Sign(e.Delta) * RowHeight * 2, 0, total - Height + RowHeight);
            Invalidate();
        }
        base.OnMouseWheel(e);
    }

    private int IndexAt(Point p)
    {
        int rh = RowHeight;
        int index = (_scroll + p.Y) / rh;
        if (index < 0 || index >= _items.Count) return -1;
        return index;
    }
}

/// <summary>v5 side panel: favourites / history as a docked MD3 surface.</summary>
internal sealed class ExplorerBar : Panel
{
    public enum BarMode { Bookmarks, History }

    private const int WidthPx = 300;
    private const int HeaderHeight = 56;

    private readonly SideList _list;
    private readonly IconButton _closeButton;
    private readonly IconButton _modeBookmarks;
    private readonly IconButton _modeHistory;

    public Theme Theme { get; set; } = Theme.Light;
    public BarMode Mode { get; private set; } = BarMode.Bookmarks;

    public event Action<string> UrlActivated;
    public event Action<string, Point> ItemContextMenuRequested;
    public event Action<Point> EmptyContextMenuRequested;
    public event Action CloseRequested;
    public event Action<BarMode> ModeChanged;

    public ExplorerBar()
    {
        Width = Ui.Px(WidthPx);
        DoubleBuffered = true;

        _list = new SideList { Dock = DockStyle.Fill };
        _list.Activated += item => { if (item != null) UrlActivated?.Invoke(item.Url); };
        _list.ContextMenuRequested += (item, screen) =>
        {
            if (item != null) ItemContextMenuRequested?.Invoke(item.Url, screen);
            else EmptyContextMenuRequested?.Invoke(screen);
        };

        _closeButton = new IconButton { Icon = "close", Tooltip = "关闭" };
        _closeButton.Clicked += () => CloseRequested?.Invoke();

        _modeBookmarks = new IconButton { Icon = "star", Tooltip = "收藏夹" };
        _modeBookmarks.Clicked += () => SetMode(BarMode.Bookmarks);
        _modeHistory = new IconButton { Icon = "history", Tooltip = "历史记录" };
        _modeHistory.Clicked += () => SetMode(BarMode.History);

        Controls.Add(_list);
        Controls.Add(_closeButton);
        Controls.Add(_modeBookmarks);
        Controls.Add(_modeHistory);
        _list.BringToFront();
    }

    public void SetMode(BarMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        PerformLayout();
        Invalidate();
        ModeChanged?.Invoke(mode);
    }

    public void SetItems(IEnumerable<SideItem> items) => _list.SetItems(items);

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        _list.ApplyTheme(theme);
        _closeButton.Theme = theme;
        _modeBookmarks.Theme = theme;
        _modeHistory.Theme = theme;
        _closeButton.Surface = theme.SurfaceContainerLow;
        _closeButton.HoverSurface = theme.SurfaceContainerHigh;
        _modeBookmarks.Surface = theme.SurfaceContainerLow;
        _modeBookmarks.HoverSurface = theme.SurfaceContainerHigh;
        _modeHistory.Surface = theme.SurfaceContainerLow;
        _modeHistory.HoverSurface = theme.SurfaceContainerHigh;
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_list == null || _closeButton == null || _modeBookmarks == null || _modeHistory == null)
            return;

        int hit = Ui.Px(36);
        int header = Ui.Px(HeaderHeight);
        int y = (header - hit) / 2;

        _closeButton.Bounds = new Rectangle(Width - Ui.Px(8) - hit, y, hit, hit);
        _modeBookmarks.Bounds = new Rectangle(Ui.Px(8), y, hit, hit);
        _modeHistory.Bounds = new Rectangle(_modeBookmarks.Right, y, hit, hit);
        _list.Bounds = new Rectangle(0, header, Width, Math.Max(0, Height - header));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.SurfaceContainerLow);

        // Selected mode chip: a secondary-container pill behind the active icon.
        var active = Mode == BarMode.Bookmarks ? _modeBookmarks : _modeHistory;
        if (active != null && !active.Bounds.IsEmpty)
            ChromeDraw.FillRounded(e.Graphics, active.Bounds, active.Bounds.Height / 2, Theme.SecondaryContainer);
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Qinghe.Core;

namespace Qinghe.Shell;

/// <summary>
/// v5 find-in-page strip. 48px tall MD3 row with a filled pill field and three 36x36
/// icon buttons. Docked above the page, never overlapping it.
/// </summary>
internal sealed class FindBar : Control
{
    private const int RowHeight = 48;
    private const int FieldHeight = 40;
    private const int HitSize = 36;

    public TextBox Input { get; }
    public IconButton PrevButton { get; }
    public IconButton NextButton { get; }
    public IconButton CloseButton { get; }

    public Theme Theme { get; set; } = Theme.Light;
    public string CountText { get; set; } = "";

    public event Action<string, bool> FindRequested;   // text, backwards
    public event Action Dismissed;

    public FindBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Ui.Px(RowHeight);

        Input = new TextBox { BorderStyle = BorderStyle.None, AutoSize = false };
        Input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                FindRequested?.Invoke(Input.Text, (e.Modifiers & Keys.Shift) == Keys.Shift);
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                Dismissed?.Invoke();
            }
        };

        PrevButton = new IconButton { Icon = "chevron-down", Tooltip = "上一个 (Shift+Enter)" };
        PrevButton.Clicked += () => FindRequested?.Invoke(Input.Text, true);
        NextButton = new IconButton { Icon = "chevron-down", Tooltip = "下一个 (Enter)" };
        NextButton.Clicked += () => FindRequested?.Invoke(Input.Text, false);
        CloseButton = new IconButton { Icon = "close", Tooltip = "关闭 (Esc)" };
        CloseButton.Clicked += () => Dismissed?.Invoke();

        Controls.Add(Input);
        Controls.Add(PrevButton);
        Controls.Add(NextButton);
        Controls.Add(CloseButton);
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        Input.Font = theme.WithSize(9.5f);
        Input.BackColor = theme.FieldBack;
        Input.ForeColor = theme.FieldText;
        PrevButton.Theme = theme;
        NextButton.Theme = theme;
        CloseButton.Theme = theme;
        PerformLayout();
        Invalidate();
    }

    public void Activate(string initial)
    {
        if (!string.IsNullOrEmpty(initial))
        {
            Input.Text = initial;
            Input.SelectAll();
        }
        Visible = true;
        Input.Focus();
        Input.SelectAll();
    }

    private Rectangle _fieldRect;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Input == null || PrevButton == null || NextButton == null || CloseButton == null) return;

        int h = Height;
        int hit = Ui.Px(HitSize);
        int pad = Ui.Px(8);
        int fieldH = Ui.Px(FieldHeight);
        int fieldW = Ui.Px(280);

        int x = pad + Ui.Px(64);   // leave room for the "查找" label
        _fieldRect = new Rectangle(x, (h - fieldH) / 2, fieldW, fieldH);
        Input.Bounds = new Rectangle(_fieldRect.Left + Ui.Px(12),
            _fieldRect.Top + (_fieldRect.Height - Input.PreferredHeight) / 2,
            _fieldRect.Width - Ui.Px(24), Input.PreferredHeight);

        x = _fieldRect.Right + Ui.Px(4);
        PrevButton.Bounds = new Rectangle(x, (h - hit) / 2, hit, hit);
        NextButton.Bounds = new Rectangle(PrevButton.Right, (h - hit) / 2, hit, hit);
        CloseButton.Bounds = new Rectangle(Width - pad - hit, (h - hit) / 2, hit, hit);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.SurfaceContainerLow);

        TextRenderer.DrawText(g, "查找", Theme.WithSize(9f),
            new Rectangle(Ui.Px(12), 0, Ui.Px(56), Height), Theme.OnSurfaceVariant,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);

        if (!_fieldRect.IsEmpty)
            ChromeDraw.FillRounded(g, _fieldRect, Ui.Px(20), Theme.FieldBack);

        if (!string.IsNullOrEmpty(CountText))
        {
            var countRect = new Rectangle(NextButton.Right + Ui.Px(8), 0,
                Math.Max(0, CloseButton.Left - NextButton.Right - Ui.Px(16)), Height);
            TextRenderer.DrawText(g, CountText, Theme.WithSize(8.5f), countRect,
                Theme.OnSurfaceVariant,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>
/// v5 bookmark bar. 32px tall, MD3 chip buttons with an 8px radius, no rule lines above
/// or below. v5 only shows it on the home page (see MainForm.ApplyChromeVisibility).
/// </summary>
internal sealed class BookmarkBar : Control
{
    private const int RowHeight = 32;
    private const int ChipHeight = 24;
    private const int ChipRadius = 8;

    private readonly List<(BookmarkItem Item, Rectangle Rect)> _layout = new();
    private BookmarkItem _hover;

    public Theme Theme { get; set; } = Theme.Light;
    public IReadOnlyList<BookmarkItem> Items { get; set; } = Array.Empty<BookmarkItem>();

    public event Action<BookmarkItem> OpenRequested;
    public event Action<Point> ContextMenuRequested;

    public BookmarkBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = Ui.Px(RowHeight);
        Visible = false;
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        Invalidate();
    }

    public void Rebuild() => Invalidate();

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.ToolbarBack);

        _layout.Clear();
        int x = Ui.Px(8);
        int chipH = Ui.Px(ChipHeight);
        int y = (Height - chipH) / 2;
        var font = Theme.WithSize(8.5f);

        foreach (var item in Items ?? Array.Empty<BookmarkItem>())
        {
            if (item == null) continue;
            var title = string.IsNullOrWhiteSpace(item.Title) ? UrlHelper.Display(item.Url) : item.Title;
            var size = TextRenderer.MeasureText(title, font);
            int width = size.Width + Ui.Px(24);
            // Snap to the 4px grid so chips never differ by a stray pixel.
            int grid = Ui.Px(4);
            width = (int)Math.Ceiling(width / (double)grid) * grid;

            if (x + width > Width - Ui.Px(8))
            {
                // Overflow: draw a chevron that opens the full list.
                int moreSize = Ui.Px(ChipHeight);
                var moreRect = new Rectangle(Width - Ui.Px(8) - moreSize, y, moreSize, moreSize);
                var more = Icons.Get("chevron-down", Ui.Px(20), Theme.OnSurfaceVariant);
                g.DrawImage(more,
                    moreRect.X + (moreRect.Width - Ui.Px(20)) / 2,
                    moreRect.Y + (moreRect.Height - Ui.Px(20)) / 2,
                    Ui.Px(20), Ui.Px(20));
                break;
            }

            var rect = new Rectangle(x, y, width, chipH);
            _layout.Add((item, rect));
            if (ReferenceEquals(item, _hover))
                ChromeDraw.FillRounded(g, rect, Ui.Px(ChipRadius), Theme.SurfaceContainerHigh);

            TextRenderer.DrawText(g, title, font, rect, Theme.OnSurfaceVariant,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            x += width + Ui.Px(4);
        }

        if (_layout.Count == 0)
        {
            TextRenderer.DrawText(g, "把常用的网站拖到这里，或者按 Ctrl+D 收藏当前页面",
                Theme.WithSize(8.5f), new Rectangle(Ui.Px(12), 0, Width - Ui.Px(24), Height),
                Theme.OnSurfaceVariant,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        BookmarkItem found = null;
        foreach (var entry in _layout)
            if (entry.Rect.Contains(e.Location)) { found = entry.Item; break; }
        if (!ReferenceEquals(found, _hover))
        {
            _hover = found;
            Cursor = found != null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = null;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            foreach (var entry in _layout)
            {
                if (entry.Rect.Contains(e.Location))
                {
                    OpenRequested?.Invoke(entry.Item);
                    return;
                }
            }
        }
        else if (e.Button == MouseButtons.Right)
        {
            ContextMenuRequested?.Invoke(PointToScreen(e.Location));
        }
        base.OnMouseUp(e);
    }
}

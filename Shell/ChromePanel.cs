using System;
using System.Drawing;
using System.Windows.Forms;

namespace Qinghe.Shell;

/// <summary>
/// v5 chrome: one 40px band of tabs, one 48px navigation row, and an optional 32px
/// bookmark bar. Rows are separated by surface colour only — v4's rule lines (under the
/// tab band, under the toolbar, above and below the bookmark bar) are gone, which is what
/// the v5 guide's "多个多余横线" refers to.
///
/// Layout constants are design pixels at 96 DPI and every one is a multiple of 4.
/// </summary>
internal sealed class ChromePanel : Panel
{
    // ---- design constants (96 DPI px, multiples of 4) ---------------------
    private const int TitleHeight = 40;
    private const int ToolbarHeight = 48;
    private const int BookmarkHeight = 32;
    private const int AddressGap = 8;      // gap between the pill and the right-hand buttons

    public TitleBar Title { get; }
    public ToolBar Toolbar { get; }
    public ToolBar RightTools { get; }
    public AddressRow Address { get; }
    public BookmarkBar Bookmarks { get; }

    public Theme Theme { get; set; } = Theme.Light;

    public ChromePanel(Theme theme)
    {
        Theme = theme;
        DoubleBuffered = true;
        BackColor = theme.ToolbarBack;

        Title = new TitleBar(theme);
        Toolbar = new ToolBar { Theme = theme };
        RightTools = new ToolBar { Theme = theme };
        Address = new AddressRow { Theme = theme };
        Bookmarks = new BookmarkBar { Theme = theme };

        Controls.Add(Title);
        Controls.Add(Toolbar);
        Controls.Add(RightTools);
        Controls.Add(Address);
        Controls.Add(Bookmarks);

        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    public int TitleHeightPx => Ui.Px(TitleHeight);
    public int ToolbarHeightPx => Ui.Px(ToolbarHeight);
    public int BookmarkHeightPx => Ui.Px(BookmarkHeight);

    public int PreferredHeight
    {
        get
        {
            int h = Title.Visible ? TitleHeightPx : 0;
            h += ToolbarHeightPx;
            if (Bookmarks.Visible) h += BookmarkHeightPx;
            return h;
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (Title == null || Toolbar == null || Address == null || RightTools == null || Bookmarks == null)
            return;

        int w = ClientSize.Width;
        int y = 0;

        if (Title.Visible)
        {
            Title.Bounds = new Rectangle(0, y, w, TitleHeightPx);
            y += TitleHeightPx;
        }

        int h = ToolbarHeightPx;
        Toolbar.Bounds = new Rectangle(0, y, Toolbar.MeasuredWidth, h);

        int rightWidth = RightTools.MeasuredWidth;
        RightTools.Bounds = new Rectangle(Math.Max(0, w - rightWidth), y, rightWidth, h);

        // v4 clamped the address bar to 120px when the window got narrow, which made it
        // paint on top of the four right-hand icons. v5 hides the right-hand buttons
        // instead of letting the two overlap.
        int left = Toolbar.Right + Ui.Px(AddressGap);
        int right = RightTools.Left - Ui.Px(AddressGap);
        int available = right - left;

        if (available < Ui.Px(160))
        {
            RightTools.Visible = false;
            right = w - Ui.Px(AddressGap);
            available = right - left;
        }
        else if (!RightTools.Visible)
        {
            RightTools.Visible = true;
        }

        Address.Bounds = new Rectangle(left, y, Math.Max(Ui.Px(120), available), h);
        Address.BringToFront();

        if (Bookmarks.Visible)
            Bookmarks.Bounds = new Rectangle(0, y + h, w, BookmarkHeightPx);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.ToolbarBack);
    }

    public void ApplyTheme(Theme theme)
    {
        Theme = theme;
        BackColor = theme.ToolbarBack;
        Title.ApplyTheme(theme, Title.IsMaximized);
        Toolbar.ApplyTheme(theme);
        RightTools.ApplyTheme(theme);
        Address.ApplyTheme(theme);
        Bookmarks.ApplyTheme(theme);
        PerformLayout();
        Invalidate(true);
    }

    public void RefreshLayout()
    {
        Height = PreferredHeight;
        PerformLayout();
        Invalidate();
    }
}
